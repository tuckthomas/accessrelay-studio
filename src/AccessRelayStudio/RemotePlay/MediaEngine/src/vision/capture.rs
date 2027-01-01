//! Capture and analysis use separate threads. The source never calls an inference provider.
use super::frame::{Colors, Frame, Latest, Metadata, Pool};
use crate::{
    control::{bus::Port, elapsed_ms},
    d3d12::{qpc_frequency, qpc_now, readback::Readback},
    engine::{Error, state},
    video::{self, NativePicture},
};
use std::{
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering::*},
    },
    thread::{self, JoinHandle},
};

pub(crate) enum Target {
    Direct(Arc<Latest<NativePicture>>),
    Window { hwnd: isize, pid: u32 },
}
pub(crate) struct Capture {
    pub frames: Arc<Latest<Arc<Frame>>>,
    pub port: Arc<Port>,
    pub dropped: AtomicU64,
    pub seen: AtomicU64,
    pub readback_us: AtomicU64,
    pub changed: AtomicI64,
    pub source: AtomicU64,
    pub colors: Option<Colors>,
    pub gpu: bool,
    cpu: bool,
    model_until: AtomicI64,
    pub observer: bool,
    pub requested_until: AtomicI64,
    caption_waiting: AtomicBool,
    caption: Mutex<Weak<Latest<Arc<Frame>>>>,
}
impl Capture {
    pub fn new(port: Arc<Port>, colors: Option<Colors>, gpu: bool, cpu: bool) -> Option<Arc<Self>> {
        Self::create(port, colors, gpu, cpu, false)
    }
    pub fn observer(port: Arc<Port>) -> Option<Arc<Self>> {
        Self::create(port, None, true, false, true)
    }
    fn create(
        port: Arc<Port>,
        colors: Option<Colors>,
        gpu: bool,
        cpu: bool,
        observer: bool,
    ) -> Option<Arc<Self>> {
        Some(Arc::new(Self {
            observer,
            frames: Latest::new()?,
            port,
            dropped: AtomicU64::new(0),
            seen: AtomicU64::new(0),
            readback_us: AtomicU64::new(0),
            changed: AtomicI64::new(0),
            source: AtomicU64::new(0),
            colors,
            gpu,
            cpu,
            model_until: AtomicI64::new(0),
            requested_until: AtomicI64::new(0),
            caption_waiting: AtomicBool::new(false),
            caption: Mutex::new(Weak::new()),
        }))
    }
    pub fn spawn(self: &Arc<Self>, target: Target) -> Result<JoinHandle<()>, Error> {
        let cap = self.clone();
        thread::Builder::new()
            .name("ar-vision-capture".into())
            .spawn(move || {
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    let mut writer = Writer::new(&cap);
                    match target {
                        Target::Direct(pictures) => writer.direct(pictures),
                        Target::Window { hwnd, pid } => super::window::run(&mut writer, hwnd, pid),
                    }
                }));
                if !cap.observer && cap.running() && !matches!(result, Ok(Ok(()))) {
                    cap.port.emit(
                        qpc_now(),
                        crate::control::bus::FAILURE,
                        2,
                        cap.port.epoch.load(Acquire),
                        0,
                    );
                }
                cap.end();
            })
            .map_err(|_| state("Cannot start the native video reader"))
    }
    pub fn running(&self) -> bool {
        // A whole-game WGC observer belongs to its recording ticket. Changing
        // controller owners must leave the selected window capture running.
        (self.observer || self.port.alive()) && !self.frames.closed()
    }
    // The analysis thread renews this only for consumers that use full CPU
    // pixels. A stalled analysis loop cannot leave readback on indefinitely.
    pub(super) fn set_model_demand(&self, needed: bool, at: i64, hz: i64) {
        let until = if needed { at.saturating_add(hz) } else { 0 };
        self.model_until.store(until, Release);
    }
    pub(super) fn needs_pixels(&self, at: i64) -> bool {
        self.cpu
            || self.model_until.load(Acquire) >= at
            || self.requested_until.load(Acquire) >= at
            || (!self.observer && self.port.recordings.pixels())
    }
    // Captions request one immutable slot at a time. They never drain the
    // predictor's queue, retain an idle frame or require a CPU readback here.
    pub(crate) fn request_caption(&self, target: &Arc<Latest<Arc<Frame>>>) {
        if let Ok(mut slot) = self.caption.lock() {
            *slot = Arc::downgrade(target);
            self.caption_waiting.store(true, Release);
        }
    }
    fn offer_caption(&self, frame: &Arc<Frame>) {
        if self.caption_waiting.load(Acquire)
            && let Ok(slot) = self.caption.try_lock()
            && self.caption_waiting.swap(false, AcqRel)
            && let Some(target) = slot.upgrade()
        {
            target.offer(frame.clone());
        }
    }
    pub fn invalidate(&self) {
        self.model_until.store(0, Release);
        self.changed.store(0, Release);
        self.source.store(0, Release);
        if self.observer {
            return;
        }
        self.port.fresh_until.store(-1, Release);
        self.port.policy_until.store(0, Release);
        self.port.revoke();
    }
    pub fn end(&self) {
        self.frames.close();
        self.invalidate();
    }
}
pub(crate) struct Writer<'a> {
    pub capture: &'a Capture,
    pool: Pool,
    last: Option<(u64, usize, usize, u32)>,
    fingerprint: Option<u64>,
    epoch: u64,
    sequence: i64,
}
impl<'a> Writer<'a> {
    fn new(capture: &'a Capture) -> Self {
        Self {
            capture,
            pool: Pool::new(),
            last: None,
            fingerprint: None,
            epoch: 0,
            sequence: 0,
        }
    }
    pub fn reset(&mut self) {
        self.last = None;
        self.fingerprint = None;
        self.capture.invalidate();
    }
    pub fn publish(
        &mut self,
        mut meta: Metadata,
        write: impl FnOnce(&mut Frame, Metadata) -> Result<bool, Error>,
    ) -> Result<(), Error> {
        let c = self.capture;
        let identity = (meta.epoch, meta.width, meta.height, meta.backend);
        if self.last != Some(identity) {
            if self.last.is_some() {
                self.reset();
            }
            self.epoch = self.epoch.wrapping_add(1).max(1);
            self.last = Some(identity);
        }
        c.seen.fetch_add(1, Relaxed);
        self.sequence += 1;
        meta.sequence = self.sequence;
        meta.epoch = self.epoch;
        if !meta.valid() {
            return Err(state("Capture exceeds the native frame limit"));
        }
        let Some(slot) = self.pool.acquire() else {
            c.dropped.fetch_add(1, Relaxed);
            return Ok(());
        };
        let start = qpc_now();
        let dest = Arc::get_mut(slot).ok_or_else(|| state("Busy frame slot"))?;
        if !write(dest, meta)? {
            c.dropped.fetch_add(1, Relaxed);
            return Ok(());
        }
        if !c.running() {
            return Ok(());
        }
        if !c.gpu {
            let stamp = fingerprint(dest);
            if self.fingerprint != Some(stamp) {
                self.fingerprint = Some(stamp);
                c.changed.store(meta.capture, Release);
            }
        }
        c.source.store(self.epoch, Release);
        dest.readback_us = (elapsed_ms(qpc_now(), start, qpc_frequency()) * 1000.) as u64;
        c.readback_us.store(dest.readback_us, Relaxed);
        c.frames.offer(slot.clone());
        c.offer_caption(slot);
        Ok(())
    }
    fn direct(&mut self, pictures: Arc<Latest<NativePicture>>) -> Result<(), Error> {
        let mut copy = Readback::acquire()?;
        while self.capture.running() && !pictures.closed() {
            let Some(pic) = pictures.wait(50) else {
                continue;
            };
            if !video::fresh(&pic.surface.frame) {
                self.capture.dropped.fetch_add(1, Relaxed);
                continue;
            }
            let f = &pic.surface.frame;
            let meta = Metadata {
                epoch: pic.timing.epoch,
                sequence: 0,
                capture: f.decoded_qpc,
                compositor: None,
                pts: (f.pts_ns >= 0).then_some(f.pts_ns),
                timing: pic.timing,
                width: f.width as usize,
                height: f.height as usize,
                backend: pic.tier,
            };
            let colors = self.capture.colors;
            self.publish(meta, |dst, info| {
                copy.convert(&pic.surface, dst, info, colors)
            })?;
        }
        pictures.close();
        Ok(())
    }
}
fn fingerprint(frame: &Frame) -> u64 {
    let m = frame.meta;
    let mut value = 14695981039346656037u64;
    for y in (0..m.height).step_by((m.height / 36).max(1)) {
        let row = &frame.pixels[y * m.stride()..][..m.stride()];
        for x in (0..m.width).step_by((m.width / 64).max(1)) {
            for &b in &row[4 * x..4 * x + 3] {
                value = (value ^ u64::from(b)).wrapping_mul(1099511628211);
            }
        }
    }
    value
}

#[cfg(test)]
mod checks {
    use super::*;

    #[test]
    fn texture_only_capture_keeps_preview_and_model_requests_independent() {
        let (port, _commands) = Port::create(1).unwrap();
        let capture = Capture::new(port, None, true, false).unwrap();
        let caption = Latest::new().unwrap();
        capture.request_caption(&caption);
        assert!(!capture.needs_pixels(1));
        capture.set_model_demand(true, 2, 1000);
        assert!(capture.needs_pixels(3));
        capture.requested_until.store(10, Release);
        capture.set_model_demand(false, 4, 1000);
        assert!(capture.needs_pixels(10));
        assert!(!capture.needs_pixels(11));
        capture.set_model_demand(true, 15, 1000);
        assert!(capture.needs_pixels(1015));
        assert!(!capture.needs_pixels(1016));
        capture.set_model_demand(true, 1020, 1000);
        capture.invalidate();
        assert!(!capture.needs_pixels(1021));
    }

    #[test]
    fn mandatory_pixels_outlive_optional_analysis() {
        let (port, _commands) = Port::create(2).unwrap();
        for gpu in [false, true] {
            let capture = Capture::new(port.clone(), None, gpu, true).unwrap();
            capture.set_model_demand(false, 12, 1000);
            assert!(capture.needs_pixels(5000));
        }
        let observer = Capture::observer(port).unwrap();
        assert!(!observer.needs_pixels(5000));
    }
}
