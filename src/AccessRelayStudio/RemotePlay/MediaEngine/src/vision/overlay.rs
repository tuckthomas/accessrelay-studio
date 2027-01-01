//! Read a player's visible stream statistics on a separate, optional WGC lane.
//! Only a validated crop is retained for OCR. No strings enter the control loop.
use super::{
    capture::Capture,
    frame::{Frame, Latest},
    pixels::Reader,
};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    live_v3::Region,
    platform::Apartment,
    stream::Reading,
};
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering::*},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use windows::{
    Globalization::Language,
    Graphics::Imaging::{BitmapAlphaMode, BitmapPixelFormat, SoftwareBitmap},
    Media::Ocr::OcrEngine,
    Security::Cryptography::CryptographicBuffer,
    core::HSTRING,
};

pub(super) struct Observer {
    cap: Arc<Capture>,
    queue: Option<Arc<Latest<Arc<Frame>>>>,
    waiting: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
}
impl Observer {
    pub fn new(cap: Arc<Capture>, region: Region, enabled: bool) -> Self {
        let waiting = Arc::new(AtomicBool::new(false));
        cap.port.overlay.begin();
        let mut out = Self {
            cap: cap.clone(),
            queue: None,
            waiting: waiting.clone(),
            thread: None,
        };
        if !enabled {
            return out;
        }
        let Some(queue) = Latest::new() else {
            cap.port.overlay.failure.store(1, Release);
            return out;
        };
        out.queue = Some(queue.clone());
        out.thread = thread::Builder::new()
            .name("ar-window-stats".into())
            .spawn(move || {
                let Some(_apt) = Apartment::mta() else {
                    cap.port.overlay.failure.store(1, Release);
                    return;
                };
                let Ok(engine) = Language::CreateLanguage(&HSTRING::from("en-US"))
                    .and_then(|l| OcrEngine::TryCreateFromLanguage(&l))
                    .or_else(|_| OcrEngine::TryCreateFromUserProfileLanguages())
                else {
                    cap.port.overlay.failure.store(1, Release);
                    return;
                };
                let crop = [region.left, region.top, region.width, region.height];
                let mut pixels = Reader::default();
                let hz = qpc_frequency();
                let mut next = qpc_now();
                while cap.running() && !queue.closed() {
                    if qpc_now() >= next {
                        waiting.store(true, Release);
                    }
                    let Some(src): Option<Arc<Frame>> = queue.wait(100) else {
                        continue;
                    };
                    let meta = src.meta;
                    next = qpc_now() + hz * 3 / 4;
                    let expired = || {
                        !cap.running()
                            || queue.closed()
                            || meta.epoch != cap.source.load(Acquire)
                            || qpc_now() - meta.capture > hz
                            || cap.port.latest.try_lock().is_ok_and(|s| s.token != 0)
                    };
                    if expired() || !pixels.frame(&src, crop).unwrap_or(false) {
                        continue;
                    }
                    drop(src);
                    let result = read(&engine, &pixels.crop, expired);
                    if expired() {
                        continue;
                    }
                    match result {
                        Ok(Some(text)) => {
                            if let Some(reading) = parse(&text, meta.epoch, meta.capture) {
                                if let Ok(mut feed) = cap.port.overlay.feed.lock() {
                                    *feed = Some(reading);
                                    cap.port.overlay.failure.store(0, Release);
                                }
                            } else {
                                cap.port.overlay.failure.store(2, Release);
                            }
                        }
                        Ok(None) => {}
                        Err(_) => cap.port.overlay.failure.store(3, Release),
                    }
                }
            })
            .ok();
        if out.thread.is_none() {
            out.cap.port.overlay.failure.store(1, Release);
        }
        out
    }
    pub fn offer(&self, frame: &Arc<Frame>) {
        if self.waiting.load(Acquire)
            && let Some(q) = &self.queue
            && self.waiting.swap(false, AcqRel)
        {
            q.offer(frame.clone());
        }
    }
}
impl Drop for Observer {
    fn drop(&mut self) {
        if let Some(queue) = &self.queue {
            queue.close();
        }
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
        self.cap.port.overlay.end();
    }
}

fn read(
    engine: &OcrEngine,
    image: &Frame,
    expired: impl Fn() -> bool,
) -> windows::core::Result<Option<String>> {
    let m = image.meta;
    let max = OcrEngine::MaxImageDimension()? as usize;
    if m.width > max || m.height > max {
        return Ok(Some(String::new()));
    }
    let buffer = CryptographicBuffer::CreateFromByteArray(&image.pixels)?;
    let bitmap = SoftwareBitmap::CreateCopyWithAlphaFromBuffer(
        &buffer,
        BitmapPixelFormat::Bgra8,
        m.width as i32,
        m.height as i32,
        BitmapAlphaMode::Ignore,
    )?;
    let request = engine.RecognizeAsync(&bitmap)?;
    let start = Instant::now();
    while request.Status()?.0 == 0 {
        if expired() || start.elapsed() >= Duration::from_millis(550) {
            let _ = request.Cancel();
            return Ok(None);
        }
        thread::park_timeout(Duration::from_millis(15));
    }
    let result = request.GetResults()?;
    let _ = bitmap.Close();
    let lines = result.Lines()?;
    if lines.Size()? > 128 {
        return Ok(None);
    }
    let mut text = String::new();
    for i in 0..lines.Size()? {
        let line = lines.GetAt(i)?.Text()?.to_string_lossy();
        if text.len() + line.len() >= 8192 {
            return Ok(None);
        }
        text.push_str(&line);
        text.push('\n');
    }
    Ok(Some(text))
}

fn number(s: &str) -> Option<f64> {
    let (digits, frac) = s
        .split_once(['.', ','])
        .map_or((s, None), |(a, b)| (a, Some(b)));
    if !(1..=4).contains(&digits.len())
        || !digits.as_bytes().iter().all(u8::is_ascii_digit)
        || frac.is_some_and(|f| {
            !(1..=3).contains(&f.len()) || !f.as_bytes().iter().all(u8::is_ascii_digit)
        })
    {
        return None;
    }
    s.replace(',', ".").parse().ok()
}
fn parse(text: &str, epoch: u64, at: i64) -> Option<Reading> {
    if text.len() > 8192 || at < 1 || epoch == 0 {
        return None;
    }
    let mut found = [None; 5];
    let mut conflict = [false; 5];
    // Labelled forms take precedence over suffix forms. Lines remain independent.
    for suffix in [false, true] {
        let prior = found;
        for row in text.lines() {
            let line = row
                .to_ascii_lowercase()
                .replace("decode time", "decode")
                .replace("packets lost", "loss")
                .replace("packet loss", "loss")
                .replace([':', '='], " ");
            let mut tokens = Vec::new();
            for word in line.split_ascii_whitespace() {
                if let Some(n) = word.strip_suffix('%').filter(|n| !n.is_empty()) {
                    tokens.push(n);
                    tokens.push("%");
                } else if let Some(n) = word.strip_suffix("ms").filter(|n| !n.is_empty()) {
                    tokens.push(n);
                    tokens.push("ms");
                } else {
                    tokens.push(word);
                }
            }
            for (i, label) in tokens.iter().copied().enumerate() {
                let index = match label {
                    "ping" | "latency" | "rtt" => 0,
                    "jitter" => 1,
                    "decode" => 2,
                    "fps" => 3,
                    "loss" => 4,
                    _ => continue,
                };
                if suffix && prior[index].is_some() {
                    continue;
                }
                let unit = if index == 4 { "%" } else { "ms" };
                let (value, has_unit) = if suffix {
                    let prev = i.checked_sub(1).and_then(|v| tokens.get(v)).copied();
                    if prev == Some(unit) {
                        (i.checked_sub(2).and_then(|v| tokens.get(v)).copied(), true)
                    } else {
                        (prev, false)
                    }
                } else {
                    (
                        tokens.get(i + 1).copied(),
                        tokens.get(i + 2).copied() == Some(unit),
                    )
                };
                if index == 4 && !has_unit {
                    continue;
                }
                let Some(n) = value.and_then(number) else {
                    continue;
                };
                if found[index].is_some_and(|v| v != n) {
                    conflict[index] = true;
                }
                found[index] = Some(n);
            }
        }
    }
    if conflict[..4].contains(&true) {
        return None;
    }
    let [Some(ping), Some(jitter), Some(decode), Some(fps), mut loss] = found else {
        return None;
    };
    if conflict[4] {
        loss = None;
    }
    if ping > 2000.
        || jitter > 1000.
        || decode > 1000.
        || !(1.0..=240.).contains(&fps)
        || loss.is_some_and(|v| v > 100.)
    {
        return None;
    }
    Some(Reading {
        epoch,
        at,
        rtt: Some((3, ping)),
        jitter: Some(jitter),
        decode: Some(decode),
        fps: Some(fps),
        loss,
        overlay: true,
        ..Default::default()
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn incomplete_or_ambiguous_stats_never_become_zero() {
        let text = "PING: 20ms Jitter 0 ms\nDecode time: 3,5 ms\n60 FPS\nPacket loss 0%";
        let reading = parse(text, 1, 400).unwrap();
        assert_eq!(reading.decode, Some(3.5));
        assert_eq!(reading.jitter, Some(0.));
        assert_eq!(reading.loss, Some(0.));
        assert!(parse(&format!("{text}\nRTT 30"), 1, 400).is_none());
        assert!(parse("PING 20 jitter 0 decode 3", 1, 400).is_none());
        assert!(parse("ping 20 jitter 0 decode 3 fps 241", 1, 400).is_none());
        assert_eq!(
            parse("ping 20 jitter 0 decode 3 fps 60", 1, 400)
                .unwrap()
                .loss,
            None
        );
    }
}
