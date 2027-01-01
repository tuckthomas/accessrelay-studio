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
    Media::Ocr::{OcrEngine, OcrResult},
    Security::Cryptography::CryptographicBuffer,
    core::HSTRING,
};

pub(super) struct Observer {
    cap: Arc<Capture>,
    owner: u64,
    queue: Option<Arc<Latest<(Arc<Frame>, u64)>>>,
    waiting: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
}
impl Observer {
    pub fn new(cap: Arc<Capture>, region: Region, enabled: bool) -> Self {
        let waiting = Arc::new(AtomicBool::new(false));
        let owner = cap.port.overlay.begin(qpc_now());
        let mut out = Self {
            cap: cap.clone(),
            owner,
            queue: None,
            waiting: waiting.clone(),
            thread: None,
        };
        if !enabled {
            return out;
        }
        let Some(queue) = Latest::new() else {
            cap.port.overlay.unavailable(owner);
            return out;
        };
        out.queue = Some(queue.clone());
        out.thread = thread::Builder::new()
            .name("ar-window-stats".into())
            .spawn(move || {
                let Some(_apt) = Apartment::mta() else {
                    cap.port.overlay.unavailable(owner);
                    return;
                };
                let Ok(engine) = Language::CreateLanguage(&HSTRING::from("en-US"))
                    .and_then(|l| OcrEngine::TryCreateFromLanguage(&l))
                    .or_else(|_| OcrEngine::TryCreateFromUserProfileLanguages())
                else {
                    cap.port.overlay.unavailable(owner);
                    return;
                };
                let crop = [region.left, region.top, region.width, region.height];
                let mut pixels = Reader::default();
                let hz = qpc_frequency();
                let mut next = qpc_now();
                let mut previous = 0;
                while cap.running() && !queue.closed() {
                    if qpc_now() >= next {
                        waiting.store(true, Release);
                    }
                    let Some((src, controller)) = queue.wait(100) else {
                        continue;
                    };
                    let meta = src.meta;
                    next = qpc_now() + hz * 3 / 4;
                    let expired = || {
                        let now = qpc_now();
                        !cap.running()
                            || queue.closed()
                            || controller != cap.port.epoch.load(Acquire)
                            || meta.epoch != cap.source.load(Acquire)
                            || meta.capture <= 0
                            || meta.capture > now
                            || now - meta.capture > hz
                            || !cap.port.latest.try_lock().is_ok_and(|s| s.token == 0)
                    };
                    if meta.capture <= previous || expired() {
                        continue;
                    }
                    previous = meta.capture;
                    let copied = pixels.frame(&src, crop).unwrap_or(false);
                    drop(src);
                    if expired() {
                        continue;
                    }
                    let result = if copied {
                        match read(&engine, &pixels.crop, &expired) {
                            Ok(Some(text)) => parse(&text, meta.epoch, meta.capture).ok_or(2),
                            Ok(None) | Err(_) => Err(3),
                        }
                    } else {
                        // A failed readback leaves old pixels in the reusable crop.
                        Err(3)
                    };
                    cap.port.overlay.publish(
                        owner,
                        controller,
                        meta.epoch,
                        meta.capture,
                        result,
                        expired,
                    );
                }
            })
            .ok();
        if out.thread.is_none() {
            out.cap.port.overlay.unavailable(owner);
        }
        out
    }
    pub fn offer(&self, frame: &Arc<Frame>) {
        if self.waiting.load(Acquire)
            && let Some(q) = &self.queue
            && self.waiting.swap(false, AcqRel)
        {
            let controller = self.cap.port.epoch.load(Acquire);
            if !q.offer((frame.clone(), controller)) {
                self.waiting.store(true, Release);
            }
        }
    }
}
impl Drop for Observer {
    fn drop(&mut self) {
        self.cap.port.overlay.end(self.owner, qpc_now());
        if let Some(queue) = &self.queue {
            queue.close();
        }
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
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
    let recognize = || -> windows::core::Result<Option<OcrResult>> {
        let request = engine.RecognizeAsync(&bitmap)?;
        let start = Instant::now();
        while request.Status()?.0 == 0 {
            if expired() || start.elapsed() >= Duration::from_millis(550) {
                let _ = request.Cancel();
                return Ok(None);
            }
            thread::park_timeout(Duration::from_millis(15));
        }
        request.GetResults().map(Some)
    };
    let result = recognize();
    let _ = bitmap.Close();
    let Some(result) = result? else {
        return Ok(None);
    };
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
    if s.contains(',') {
        s.replace(',', ".").parse().ok()
    } else {
        s.parse().ok()
    }
}

const PING: usize = 0;
const JITTER: usize = 1;
const DECODE: usize = 2;
const FPS: usize = 3;
const LOSS: usize = 4;

#[derive(Clone, Copy, PartialEq)]
enum Token {
    Label(usize),
    Value(f64),
    Milliseconds,
    Percent,
    Assign,
    Invalid,
}

fn word(c: char) -> bool {
    c.is_alphabetic() || c == '_'
}

// Read whole words and whole numbers. In particular, never salvage the first
// four digits of an OCR error, or turn a fraction of a percent into latency.
fn tokenize(mut row: &str, tokens: &mut Vec<Token>) {
    use Token::*;
    tokens.clear();
    while !row.is_empty() {
        row = row.trim_start();
        let Some(c) = row.chars().next() else {
            break;
        };
        let token = if word(c) {
            let (name, rest) = row.split_at(row.find(|ch| !word(ch)).unwrap_or(row.len()));
            row = rest;
            let mut take = |second: &str| {
                if let Some(tail) = rest.trim_start().strip_prefix(second)
                    && !tail.starts_with(word)
                {
                    row = tail;
                    return true;
                }
                false
            };
            match name {
                "ping" | "latency" | "rtt" => Label(PING),
                "jitter" => Label(JITTER),
                "decode" => {
                    take("time");
                    Label(DECODE)
                }
                "fps" => Label(FPS),
                "packet" if take("loss") => Label(LOSS),
                "packets" if take("lost") => Label(LOSS),
                "loss" => Label(LOSS),
                "ms" => Milliseconds,
                _ => Invalid,
            }
        } else if c.is_ascii_digit() || matches!(c, '.' | ',') {
            let end = row.find(|v: char| !v.is_ascii_digit() && !matches!(v, '.' | ','));
            let (raw, rest) = row.split_at(end.unwrap_or(row.len()));
            row = rest;
            number(raw).map_or(Invalid, Value)
        } else {
            row = &row[c.len_utf8()..];
            match c {
                ':' | '=' => Assign,
                '%' => Percent,
                _ => Invalid,
            }
        };
        // Ignore a leading heading ("Network stats: 60 FPS"), but keep
        // signs, malformed values and words glued to numbers as invalid.
        if tokens.is_empty() && token == Invalid && word(c)
            && (row.starts_with(char::is_whitespace) || row.starts_with(':'))
        {
            row = row.strip_prefix(':').unwrap_or(row);
            continue;
        }
        tokens.push(token);
    }
}

#[derive(Clone, Copy, Default)]
struct Field {
    value: Option<f64>,
    conflict: bool,
}
impl Field {
    fn add(&mut self, value: f64) {
        self.conflict |= self.value.is_some_and(|old| old != value);
        self.value = Some(value);
    }
    fn selected(self, suffix: Self) -> Option<f64> {
        let field = if self.value.is_some() { self } else { suffix };
        field.value.filter(|_| !field.conflict)
    }
}

fn value(tokens: &[Token]) -> Option<(f64, Option<Token>, &[Token])> {
    let [Token::Value(n), tail @ ..] = tokens else {
        return None;
    };
    match tail {
        [unit @ (Token::Milliseconds | Token::Percent), rest @ ..] => Some((*n, Some(*unit), rest)),
        _ => Some((*n, None, tail)),
    }
}

fn accepts(label: usize, unit: Option<Token>) -> bool {
    match label {
        LOSS => unit == Some(Token::Percent),
        FPS => unit.is_none(),
        _ => unit.is_none() || unit == Some(Token::Milliseconds),
    }
}

// Consume a number once, so "12 ms Ping 1 ms Jitter" and mixed rows like
// "Decode 2 ms 60 FPS" do not bind one field's value to its neighbour.
fn collect(mut tokens: &[Token], prefix: &mut [Field; 5], suffix: &mut [Field; 5]) {
    use Token::*;
    let mut clean = true;
    while let [first, rest @ ..] = tokens {
        let (label, n, unit, tail, target) = match *first {
            Label(label) => {
                let rest = rest.strip_prefix(&[Assign]).unwrap_or(rest);
                let Some((n, unit, tail)) = value(rest) else {
                    tokens = rest;
                    clean = false;
                    continue;
                };
                (label, n, unit, tail, &mut prefix[label])
            }
            Value(_) if clean => {
                let Some((n, unit, [Label(label), tail @ ..])) = value(tokens) else {
                    tokens = rest;
                    clean = false;
                    continue;
                };
                if matches!(tail.first(), Some(Assign)) {
                    // An explicit "FPS: 60" wins over an unrelated preceding number.
                    tokens = rest;
                    clean = false;
                    continue;
                }
                (*label, n, unit, tail, &mut suffix[*label])
            }
            _ => {
                tokens = rest;
                clean = false;
                continue;
            }
        };
        clean = match tail {
            [] | [Label(_), ..] => true,
            [Value(_), ..] => matches!(value(tail), Some((_, _, [Label(_), ..]))),
            _ => false,
        };
        if clean && accepts(label, unit) {
            target.add(n);
        }
        tokens = tail;
    }
}

fn parse(text: &str, epoch: u64, at: i64) -> Option<Reading> {
    if text.len() > 8192 || at < 1 || epoch == 0 || text.lines().count() > 128 {
        return None;
    }
    let mut prefix = [Field::default(); 5];
    let mut suffix = [Field::default(); 5];
    let mut tokens = Vec::new();
    let folded = text.to_ascii_lowercase();
    for row in folded.split(['\n', '\r', '|', ';', '•', '·']) {
        // A comma between digits belongs to the number. Treat a comma after
        // a unit or before a new labelled field as a column separator.
        let mut start = 0;
        for (at, _) in row.match_indices(',') {
            let before = row[start..at].trim_end();
            let after = row[at + 1..].trim_start();
            if !(before.ends_with(word) || before.ends_with('%')
                || after.starts_with(word) && !after.starts_with("ms"))
            {
                continue;
            }
            tokenize(before, &mut tokens);
            collect(&tokens, &mut prefix, &mut suffix);
            start = at + 1;
        }
        tokenize(&row[start..], &mut tokens);
        collect(&tokens, &mut prefix, &mut suffix);
    }
    let found: [Option<f64>; 5] = std::array::from_fn(|i| prefix[i].selected(suffix[i]));
    let [Some(ping), Some(jitter), Some(decode), Some(fps), loss] = found else {
        return None;
    };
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

    #[test]
    fn labelled_suffix_and_mixed_rows_agree() {
        for text in [
            "FPS: 60 | Ping: 12.5 ms | Jitter: 1,2 ms | Decode: 2.5 ms | Packet loss: 0%",
            "60 FPS | 12.5 ms Ping | 1.2 ms Jitter | 2,5 ms Decode | 0 % Packets Lost",
            "60FPS 12,5ms RTT 1.2ms JITTER 2.5ms DECODE TIME 0% LOSS",
            "Network stats: 60FPS | 12.5ms Ping | Jitter 1.2 | Decode 2.5 | Loss 0%",
            "FPS: 60, Ping: 12,5 ms, Jitter: 1.2 ms, Decode: 2.5 ms, Packet loss: 0%",
            "Latency=12,50ms\tJitter1.2\tDecode\tTime:2.500ms 60FPS\nPackets\tLost=0%",
            "12.5 ms Ping | Ping: 12.5 | RTT 12,5 | Jitter 1.2 | Decode 2.5 | FPS60 | loss 0%",
            "20ms Ping\nLatency:12.5ms\nJitter:1.2\nDecode:2.5\nFPS:60\nLoss:0%",
        ] {
            let r = parse(text, 3, 400).unwrap_or_else(|| panic!("rejected {text}"));
            assert_eq!((r.epoch, r.at, r.overlay), (3, 400, true));
            assert_eq!(r.rtt, Some((3, 12.5)));
            assert_eq!(r.jitter, Some(1.2));
            assert_eq!(r.decode, Some(2.5));
            assert_eq!(r.fps, Some(60.));
            assert_eq!(r.loss, Some(0.));
        }
    }

    #[test]
    fn reject_wrong_units_signs_partial_numbers_and_label_substrings() {
        for bad in [
            "ping20s", "ping 20 seconds", "ping 3 %", "ping: +5", "ping: -5ms",
            "ping 2e3", "ping .5 ms", "ping 2.", "ping 1..2", "ping 00005",
            "ping 1.1234ms", "ping 2000.001", "ping:12msx", "ping:20 ms %",
            "ping:20/30", "ping: 20 5", "not_ping 12", "spinning 12", "ping\n12ms",
            "5% Ping", "12ms Pinging", "-5 ms ping", "x12ms ping", "12.3456 ms RTT",
        ] {
            let text = format!("60 FPS | Jitter 0 ms | Decode 1 ms | {bad}");
            assert!(parse(&text, 1, 400).is_none(), "accepted {bad}");
        }
        for bad in ["0 FPS", "FPS 241", "FPS 60 ms", "60ms FPS", "FPS 60%", "FPS 60Hz"] {
            assert!(parse(&format!("Ping 1 | Jitter 0 | Decode 1 | {bad}"), 1, 400).is_none());
        }
        assert!(parse("FPS 60 Ping 20 Ping 80 Jitter 1 Decode 2", 1, 400).is_none());
        assert!(parse("60 FPS | 3 ms Ping | 8 ms RTT | 1 ms Jitter | 2 ms Decode", 1, 400).is_none());
        assert!(parse("Ping 20 Jitter 1 Decode FPS 60", 1, 400).is_none());
        assert!(parse("Ping 20 Jitter 1 Decode 60 FPS", 1, 400).is_none());
    }

    #[test]
    fn optional_loss_is_a_percentage_and_limits_are_inclusive() {
        let text = "ping 2000ms | jitter 1000ms | decode 1000ms | fps 240";
        for suffix in ["", "loss 4", "packets lost: 1 ms", "loss 1% | packet loss 2%"] {
            assert_eq!(parse(&format!("{text} | {suffix}"), 1, 1).unwrap().loss, None);
        }
        for (suffix, loss) in [("0.125% loss", 0.125), ("packet loss: 100%", 100.)] {
            assert_eq!(parse(&format!("{text} | {suffix}"), 1, 1).unwrap().loss, Some(loss));
        }
        assert!(parse(&format!("{text} | loss 100.001%"), 1, 1).is_none());
        assert!(parse(text, 0, 1).is_none());
        assert!(parse(text, 1, 0).is_none());
        assert!(parse(&format!("{}{text}", "\n".repeat(128)), 1, 1).is_none());
        assert!(parse(&format!("{}{text}", " ".repeat(8192)), 1, 1).is_none());
    }
}
