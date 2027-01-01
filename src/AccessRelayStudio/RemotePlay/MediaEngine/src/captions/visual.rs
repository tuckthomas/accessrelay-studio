use super::{Lane, Run, indicator, lock, qpc_now, ticks};
use crate::{
    engine::{Engine, Error, engine, state},
    platform::Apartment,
    vision::{
        capture::Capture,
        frame::{Frame, Latest},
        pixels::Reader,
        window::CaptionWindow,
    },
};
use serde::Deserialize;
use std::{
    sync::{Arc, Weak, atomic::Ordering::*},
    thread,
    time::{Duration, Instant},
};
use windows::{
    Globalization::Language,
    Graphics::Imaging::{BitmapAlphaMode, BitmapPixelFormat, SoftwareBitmap},
    Media::Ocr::OcrEngine,
    Security::Cryptography::CryptographicBuffer,
    core::HSTRING,
};

#[derive(Clone, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Source {
    engine: u64,
    generation: u64,
    window: isize,
    pid: u32,
    direct: bool,
    provider: u64,
    region: [f64; 4],
    fallback: [f64; 4],
    roster: Vec<String>,
}

impl Source {
    pub fn valid(&self) -> bool {
        let crop = |[x, y, w, h]: [f64; 4]| {
            x >= 0.0
                && y >= 0.0
                && x < 1.0
                && y < 1.0
                && w > 0.0
                && h > 0.0
                && x + w <= 1.0
                && y + h <= 1.0
        };
        (self.engine == 0) == (self.generation == 0)
            && (self.window == 0) == (self.pid == 0)
            && (self.pid == 0 || self.direct == (self.pid == std::process::id()))
            && crop(self.region)
            && crop(self.fallback)
            && self.roster.len() <= 64
            && self.roster.iter().all(|s| s.len() <= 256)
    }
    pub fn same_identity(&self, other: &Self) -> bool {
        self.engine == other.engine
            && self.generation == other.generation
            && self.window == other.window
            && self.pid == other.pid
            && self.direct == other.direct
            && self.provider == other.provider
            && self.region == other.region
    }
    fn route(&self, owner: &Engine) -> Option<Option<Arc<Capture>>> {
        let port = owner.port();
        if !port.alive()
            || port.generation != self.generation
            || port.latest.try_lock().ok()?.token != 0
        {
            return None;
        }
        let vision = owner.vision.try_lock().ok()?;
        if vision.caption_busy() {
            return None;
        }
        if self.direct {
            Some(vision.recording(0, 0))
        } else if self.window != 0 {
            Some(vision.recording(self.window, self.pid))
        } else {
            Some(None)
        }
    }
}

fn language() -> Option<OcrEngine> {
    Language::CreateLanguage(&HSTRING::from("en-US"))
        .and_then(|lang| OcrEngine::TryCreateFromLanguage(&lang))
        .or_else(|_| OcrEngine::TryCreateFromUserProfileLanguages())
        .ok()
}

fn names(
    engine: &OcrEngine,
    crop: &Frame,
    pixels: &mut Vec<u8>,
    busy: &impl Fn() -> bool,
) -> windows::core::Result<Option<Vec<String>>> {
    let mut found = Vec::new();
    for row in indicator::rows(crop, busy) {
        if busy() {
            return Ok(None);
        }
        let (w, h) = indicator::label(crop, &row, pixels);
        let buffer = CryptographicBuffer::CreateFromByteArray(pixels)?;
        let bitmap = SoftwareBitmap::CreateCopyWithAlphaFromBuffer(
            &buffer,
            BitmapPixelFormat::Bgra8,
            w,
            h,
            BitmapAlphaMode::Ignore,
        )?;
        let request = engine.RecognizeAsync(&bitmap)?;
        let start = Instant::now();
        // The zero AsyncStatus value is Started. A missed deadline or active
        // shot cancels this row and invalidates the whole observation.
        while request.Status()?.0 == 0 {
            if busy() || start.elapsed() >= Duration::from_millis(350) {
                let _ = request.Cancel();
                return Ok(None);
            }
            thread::park_timeout(Duration::from_millis(15));
        }
        let result = request.GetResults()?;
        let _ = bitmap.Close();
        let lines = result.Lines()?;
        if lines.Size()? == 1 {
            found.push(lines.GetAt(0)?.Text()?.to_string_lossy());
        }
    }
    Ok(Some(found))
}

#[derive(Default)]
struct Watch {
    source: Option<Source>,
    shared: Weak<Capture>,
    shared_epoch: u64,
    fallback: Option<CaptionWindow>,
    reader: Reader,
    ocr: Option<OcrEngine>,
    pixels: Vec<u8>,
}

impl Watch {
    fn clear(&mut self, run: &Run) {
        self.fallback = None;
        self.shared = Weak::new();
        self.shared_epoch = 0;
        self.reader = Reader::default();
        lock(&run.visual).timeline = Default::default();
    }
    fn read(&mut self, run: &Run) -> Result<u64, Error> {
        let started = qpc_now();
        let epoch = run.epoch.load(Acquire);
        let revision = run.visual_revision.load(Acquire);
        let Some(source) = lock(&run.visual).source.clone() else {
            return Ok(500);
        };
        if self
            .source
            .as_ref()
            .is_none_or(|s| !s.same_identity(&source))
        {
            self.clear(run);
        }
        self.source = Some(source.clone());
        let owner = if source.engine == 0 {
            None
        } else {
            let Ok(e) = engine(source.engine) else {
                self.clear(run);
                run.status(Lane::Visual, "Waiting for video");
                return Ok(250);
            };
            Some(e)
        };
        let shared = if let Some(owner) = &owner {
            let Some(route) = source.route(owner) else {
                run.status(Lane::Visual, "Speaker reading paused");
                return Ok(75);
            };
            route
        } else {
            None
        };
        let current = || run.current(epoch) && run.visual_revision.load(Acquire) == revision;
        let busy = || {
            !current()
                || owner
                    .as_ref()
                    .is_some_and(|owner| match (source.route(owner), &shared) {
                        (Some(Some(active)), Some(was)) => !Arc::ptr_eq(&active, was),
                        (Some(None), None) => false,
                        _ => true,
                    })
        };
        let captured = if let Some(cap) = &shared {
            if self.shared.as_ptr() != Arc::as_ptr(cap) {
                self.clear(run);
                self.shared = Arc::downgrade(cap);
            }
            let slot = Latest::new().ok_or_else(|| state("Cannot request a speaker frame."))?;
            cap.request_caption(&slot);
            let mut frame = None;
            for _ in 0..6 {
                if busy() {
                    return Ok(75);
                }
                if let Some(value) = slot.wait(15) {
                    frame = Some(value);
                    break;
                }
            }
            if let Some(frame) = frame {
                let m = frame.meta;
                let fresh =
                    m.epoch == cap.source.load(Acquire) && qpc_now() - m.capture <= ticks(500);
                if self.shared_epoch != m.epoch {
                    lock(&run.visual).timeline = Default::default();
                    self.shared_epoch = m.epoch;
                }
                fresh && !busy() && self.reader.frame(&frame, source.region)?
            } else {
                false
            }
        } else {
            if self.shared_epoch != 0 || self.shared.strong_count() != 0 {
                self.clear(run);
            }
            if !CaptionWindow::available(source.window, source.pid, source.direct) {
                if self.fallback.is_some() {
                    self.clear(run);
                }
                run.status(Lane::Visual, "Waiting for video");
                return Ok(250);
            }
            if self.fallback.as_ref().is_none_or(|w| !w.current()) {
                self.clear(run);
                self.fallback = Some(CaptionWindow::open(
                    source.window,
                    source.pid,
                    source.direct,
                )?);
            }
            let Some(window) = &mut self.fallback else {
                return Ok(250);
            };
            window.read(|meta, device, ctx, texture| {
                self.reader
                    .texture(meta, source.fallback, device, ctx, texture, true)
            })?
        };
        if !captured {
            run.status(Lane::Visual, "Waiting for video");
            return Ok(250);
        }
        let stamp = self.reader.crop.meta.capture;
        let latest = || {
            busy()
                || shared
                    .as_ref()
                    .is_some_and(|c| c.source.load(Acquire) != self.shared_epoch)
                || self.fallback.as_ref().is_some_and(|w| !w.current())
        };
        if latest() {
            return Ok(75);
        }
        if self.ocr.is_none() {
            self.ocr = language();
        }
        let Some(ocr) = &self.ocr else {
            run.status(
                Lane::Visual,
                "Install Windows OCR language support to read speaker names",
            );
            return Ok(5000);
        };
        let Some(readings) = names(ocr, &self.reader.crop, &mut self.pixels, &latest)
            .map_err(|_| state("Cannot read speaker indicators."))?
        else {
            return Ok(75);
        };
        if latest() {
            return Ok(75);
        }
        {
            let mut visual = lock(&run.visual);
            if !current() {
                return Ok(75);
            }
            visual.timeline.observe(stamp, &readings, &source.roster);
        }
        run.status(Lane::Visual, "Reading speaker indicators");
        let cadence = if qpc_now() - run.last_speech.load(Acquire) > ticks(3000) {
            400
        } else {
            250
        };
        let elapsed = (qpc_now() - started) * 1000 / super::qpc_frequency();
        Ok((cadence - elapsed).clamp(25, cadence) as u64)
    }
}

pub(super) fn worker(run: &Run) {
    let Some(_apartment) = Apartment::mta() else {
        run.status(
            Lane::Visual,
            "Speaker indicators unavailable. Continuing with audio.",
        );
        return;
    };
    let mut state = Watch::default();
    while !run.stopped() {
        let revision = run.visual_revision.load(Acquire);
        let wait = state.read(run).unwrap_or_else(|_| {
            state.clear(run);
            state.ocr = None;
            run.status(
                Lane::Visual,
                "Speaker indicators unavailable. Continuing with audio.",
            );
            1500
        });
        let until = Instant::now() + Duration::from_millis(wait);
        while !run.stopped() && revision == run.visual_revision.load(Acquire) {
            let delay = until.saturating_duration_since(Instant::now());
            if delay.is_zero() {
                break;
            }
            thread::park_timeout(delay.min(Duration::from_millis(30)));
        }
    }
}
