//! Optional guide overlay. Only the display worker receives the manual
//! observer handle. No policy, input bus or progress record enters that worker.
use super::{
    frame::{Frame, Latest, Metadata},
    pixels::Reader,
};
use crate::{
    abi::ffi_guard,
    d3d12::{qpc_frequency, qpc_now},
    engine::{Error, engine, invalid, state},
    live_v3::Span,
    motion_v1::{
        Close, GUIDE_VERSION, GuideApi, GuideDrawing, GuideInput, GuideMeasure, GuideOpen,
        ResolveGuides,
    },
    platform::Library,
};
use serde::Deserialize;
use std::{
    collections::VecDeque,
    ffi::c_void,
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering::*},
    },
    thread::{self, JoinHandle},
};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Setup {
    id: String,
    path: PathBuf,
    layers: Vec<String>,
    mask: u32,
}
impl Setup {
    fn matches(&self, api: &GuideApi) -> bool {
        (1..=8).contains(&self.layers.len())
            && self.mask != 0
            && self.mask >> self.layers.len() == 0
            && !self.id.is_empty()
            && self.id.len() <= 96
            && self
                .id
                .bytes()
                .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-')
            && api.version == GUIDE_VERSION
            && api.input_size as usize == size_of::<GuideInput>()
            && api.output_size as usize == size_of::<GuideDrawing>()
            && api.identity.read().ok() == Some(self.id.as_str())
            && api.layer_count as usize == self.layers.len()
            && self.layers.iter().enumerate().all(|(i, name)| {
                !name.is_empty()
                    && !self.layers[..i].contains(name)
                    && api.layers[i].read().ok() == Some(name.as_str())
            })
    }
}
struct Package {
    _library: Library,
    open: GuideOpen,
    measure: GuideMeasure,
    close: Close,
}
impl Package {
    fn load(s: &Setup) -> Result<Self, Error> {
        let library = Library::bundled(&s.path)
            .ok_or_else(|| state("Cannot open the installed display package"))?;
        let resolve: ResolveGuides = unsafe { library.proc(c"ar_guides_v1") }
            .ok_or_else(|| invalid("display package entry point"))?;
        let mut api = GuideApi::default();
        if unsafe { resolve(GUIDE_VERSION, size_of::<GuideApi>(), &mut api) } != 0
            || !s.matches(&api)
        {
            return Err(invalid("display provider identity, ABI or layer order"));
        }
        let (Some(open), Some(measure), Some(close)) = (api.open, api.measure, api.close) else {
            return Err(invalid("incomplete display provider"));
        };
        Ok(Self {
            _library: library,
            open,
            measure,
            close,
        })
    }
}
struct Instance<'a> {
    provider: &'a Package,
    handle: *mut c_void,
}
impl Drop for Instance<'_> {
    fn drop(&mut self) {
        unsafe { (self.provider.close)(self.handle) };
    }
}
impl<'a> Instance<'a> {
    fn open(provider: &'a Package) -> Option<Self> {
        let mut handle = std::ptr::null_mut();
        if unsafe { (provider.open)(&mut handle) } != 0 || handle.is_null() {
            return None;
        }
        Some(Self { provider, handle })
    }
    fn read(&mut self, input: &GuideInput) -> Option<GuideDrawing> {
        let mut drawing = GuideDrawing::default();
        if unsafe { (self.provider.measure)(self.handle, input, &mut drawing) } != 0
            || !drawing.valid()
        {
            return None;
        }
        Some(drawing)
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
struct Scope {
    pilot: u64,
    epoch: u64,
    revision: u64,
    source: u64,
    width: usize,
    height: usize,
    since: i64,
}
impl Scope {
    fn new(epoch: u64, revision: u64, m: Metadata, since: i64, pilot: u64) -> Self {
        Self {
            pilot,
            epoch,
            revision,
            source: m.epoch,
            width: m.width,
            height: m.height,
            since,
        }
    }
}
struct Observation {
    scope: Scope,
    frame: Arc<Frame>,
}
struct Snapshot {
    scope: Scope,
    capture: i64,
    drawing: GuideDrawing,
}
impl Snapshot {
    fn current(&self, scope: Scope, capture: i64, now: i64, hz: i64) -> bool {
        self.scope == scope
            && self.capture >= scope.since
            && self.capture <= capture
            && capture <= now
            && now - self.capture
                <= if scope.pilot == 0 {
                    hz / 4
                } else {
                    hz * 3 / 10
                }
    }
}

// The pending preview can be a few frames behind the latest measurement.
// Keep only bounded drawing data here. Never show a newer measurement on
// an older picture, or carry one across pilot and manual play.
struct Drawings(VecDeque<Snapshot>);
impl Drawings {
    fn new() -> Self {
        Self(VecDeque::with_capacity(8))
    }
    fn push(&mut self, item: Snapshot, hz: i64) {
        if self
            .0
            .back()
            .is_some_and(|v| v.scope == item.scope && item.capture - v.capture < hz / 40)
        {
            return;
        }
        if self.0.len() == 8 {
            self.0.pop_front();
        }
        self.0.push_back(item);
    }
    fn read(&self, scope: Scope, m: Metadata, now: i64, hz: i64) -> Option<(i64, GuideDrawing)> {
        self.0
            .iter()
            .rev()
            .find(|v| v.current(scope, m.capture, now, hz))
            .map(|v| (v.capture, v.drawing))
    }
}

struct Idle {
    queue: Arc<Latest<Observation>>,
    occupied: AtomicBool,
    history: Mutex<Drawings>,
}
impl Idle {
    fn run(&self, package: Package, mask: u32) {
        let hz = qpc_frequency();
        let mut observer = None;
        let mut prior = None;
        let mut last = 0;
        let mut reader = Reader::default();
        while !self.queue.closed() {
            let Some(job) = self.queue.wait(u32::MAX) else {
                continue;
            };
            let m = job.frame.meta;
            let scope = job.scope;
            let pixels = if !job.frame.pixels.is_empty() {
                &job.frame.pixels
            } else if reader.frame(&job.frame, [0., 0., 1., 1.]).unwrap_or(false) {
                &reader.crop.pixels
            } else {
                self.occupied.store(false, Release);
                continue;
            };
            let now = qpc_now();
            if !self.queue.closed()
                && m.capture <= now
                && now - m.capture <= hz / 4
                && pixels.len() == m.stride() * m.height
            {
                if prior != Some(scope) || m.capture <= last || m.capture - last > hz * 3 / 10 {
                    observer = Instance::open(&package);
                    prior = Some(scope);
                }
                last = m.capture;
                let Some(provider) = &mut observer else { break };
                let input = GuideInput {
                    width: m.width as u32,
                    height: m.height as u32,
                    stride: m.stride() as u32,
                    pixels: Span::of(pixels),
                    frequency: hz,
                    capture: m.capture,
                    now,
                    mask,
                };
                let Some(drawing) = provider.read(&input) else {
                    break;
                };
                // An occlusion can hold a prior measurement for up to 250 ms.
                // Keep the original capture time so a miss never extends it.
                if drawing.count != 0
                    && qpc_now() - m.capture <= hz / 4
                    && let Ok(mut history) = self.history.try_lock()
                {
                    history.push(
                        Snapshot {
                            scope,
                            capture: m.capture,
                            drawing,
                        },
                        hz,
                    );
                }
            }
            drop(job);
            self.occupied.store(false, Release);
        }
        self.queue.close();
    }
}

pub(super) struct Binding {
    plugin: String,
    mask: u32,
    since: i64,
    last: i64,
    pilot: u64,
    idle: Arc<Idle>,
    worker: Option<JoinHandle<()>>,
}
impl Binding {
    fn open(config: &[u8]) -> Result<Self, Error> {
        let s: Setup = serde_json::from_slice(config).map_err(|_| invalid("guide settings"))?;
        let package = Package::load(&s)?;
        let idle = Arc::new(Idle {
            queue: Latest::new().ok_or_else(|| state("Cannot create the display mailbox"))?,
            occupied: AtomicBool::new(false),
            history: Mutex::new(Drawings::new()),
        });
        let thread_idle = idle.clone();
        let mask = s.mask;
        let worker = thread::Builder::new()
            .name("ar-display-guides".into())
            .spawn(move || thread_idle.run(package, mask))
            .map_err(|_| state("Cannot start the display worker"))?;
        Ok(Self {
            plugin: s.id,
            mask,
            since: qpc_now(),
            last: 0,
            pilot: 0,
            idle,
            worker: Some(worker),
        })
    }
}
impl Drop for Binding {
    fn drop(&mut self) {
        self.idle.queue.close();
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
    }
}

#[derive(Default)]
pub(crate) struct Overlay {
    enabled: AtomicBool,
    binding: Mutex<Option<Binding>>,
}
impl Overlay {
    pub(super) fn install(&self, binding: Option<Binding>) -> Option<Binding> {
        let mut current = self.binding.lock().unwrap_or_else(|p| p.into_inner());
        let old = std::mem::replace(&mut *current, binding);
        self.enabled.store(current.is_some(), Release);
        old
    }
    pub(crate) fn enabled(&self) -> bool {
        self.enabled.load(Acquire)
    }
    pub(crate) fn pilot_mask(&self, id: &str) -> u32 {
        if !self.enabled() {
            return 0;
        }
        self.binding
            .try_lock()
            .ok()
            .and_then(|slot| slot.as_ref().filter(|b| b.plugin == id).map(|b| b.mask))
            .unwrap_or(0)
    }
    pub(crate) fn offer(
        &self,
        frame: &Arc<Frame>,
        epoch: u64,
        revision: u64,
        pilot: u64,
        busy: bool,
        hz: i64,
    ) {
        let Ok(mut slot) = self.binding.try_lock() else {
            return;
        };
        let Some(b) = slot.as_mut() else { return };
        let m = frame.meta;
        if b.pilot != pilot {
            b.pilot = pilot;
            b.since = b.since.max(m.capture);
            b.last = 0;
        }
        if pilot != 0
            || busy
            || m.capture < b.since
            || (b.last != 0 && m.capture - b.last < hz * 80 / 1000)
            || b.idle.queue.closed()
            || b.idle.occupied.swap(true, AcqRel)
        {
            return;
        }
        let job = Observation {
            scope: Scope::new(epoch, revision, m, b.since, 0),
            frame: frame.clone(),
        };
        if b.idle.queue.offer(job) {
            b.last = m.capture;
        } else {
            b.idle.occupied.store(false, Release);
        }
    }
    pub(crate) fn pilot_drawing(
        &self,
        epoch: u64,
        revision: u64,
        m: Metadata,
        pilot: u64,
        drawing: &GuideDrawing,
        hz: i64,
    ) {
        let Ok(slot) = self.binding.try_lock() else {
            return;
        };
        let Some(b) = slot.as_ref() else { return };
        if pilot == 0 || b.pilot != pilot || m.capture < b.since {
            return;
        }
        if let Ok(mut history) = b.idle.history.try_lock() {
            history.push(
                Snapshot {
                    scope: Scope::new(epoch, revision, m, b.since, pilot),
                    capture: m.capture,
                    drawing: *drawing,
                },
                hz,
            );
        }
    }
    pub(crate) fn presentation(
        &self,
        epoch: u64,
        revision: u64,
        m: Metadata,
        now: i64,
        hz: i64,
        active_owner: u64,
    ) -> Option<(i64, GuideDrawing)> {
        if !self.enabled() {
            return None;
        }
        let slot = self.binding.try_lock().ok()?;
        let b = slot.as_ref()?;
        if b.pilot != 0 && b.pilot != active_owner {
            return None;
        }
        let scope = Scope::new(epoch, revision, m, b.since, b.pilot);
        b.idle.history.try_lock().ok()?.read(scope, m, now, hz)
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_guides_v1(
    id: u64,
    generation: u64,
    payload: *const u8,
    length: usize,
) -> i32 {
    ffi_guard(|| {
        let e = engine(id)?;
        if e.port().generation != generation || !e.port().alive() {
            return Err(state("Display owner expired"));
        }
        if length > 65536 || (length > 0 && payload.is_null()) {
            return Err(invalid("guide request"));
        }
        // Verify and load outside the capture lock. The caller holds a checked
        // file lease and serializes changes with start and stop.
        let next = if length == 0 {
            None
        } else {
            Some(Binding::open(unsafe {
                std::slice::from_raw_parts(payload, length)
            })?)
        };
        let mut manager = e
            .vision
            .lock()
            .map_err(|_| state("Vision owner unavailable"))?;
        if !e.port().alive() {
            return Err(state("Display owner expired"));
        }
        let prior = manager.install_guides(next);
        drop(manager);
        drop(prior);
        Ok(())
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::motion_v1::{GUIDE_FILL, GuidePath};

    #[test]
    fn requires_the_registered_layer_order_and_real_mask() {
        let mut setup = Setup {
            id: "example".into(),
            path: PathBuf::new(),
            layers: vec!["first".into(), "second".into()],
            mask: 2,
        };
        let mut api = GuideApi {
            version: GUIDE_VERSION,
            input_size: size_of::<GuideInput>() as u32,
            output_size: size_of::<GuideDrawing>() as u32,
            layer_count: 2,
            ..Default::default()
        };
        api.identity.put("example").unwrap();
        api.layers[0].put("first").unwrap();
        api.layers[1].put("second").unwrap();
        assert!(setup.matches(&api));
        setup.mask = 0;
        assert!(!setup.matches(&api));
        setup.mask = 4;
        assert!(!setup.matches(&api));
        setup.mask = 1;
        setup.layers.swap(0, 1);
        assert!(!setup.matches(&api));
        setup.layers.swap(0, 1);
        setup.id = "another".into();
        assert!(!setup.matches(&api));
    }

    #[test]
    fn reject_bad_lengths_nonfinite_points_and_ink() {
        let mut draw = GuideDrawing {
            count: 1,
            ..Default::default()
        };
        draw.paths[0] = GuidePath {
            end: 2,
            style: GUIDE_FILL,
        };
        assert!(!draw.valid());
        draw.paths[0].end = 3;
        draw.points[0].x = -0.5;
        assert!(draw.valid());
        draw.points[1].y = f32::NAN;
        assert!(!draw.valid());
        draw.points[1].y = 0.;
        draw.paths[0].style = 3;
        assert!(!draw.valid());
        draw.paths[0].style = 0;
        draw.paths[0].end = 129;
        assert!(!draw.valid());
        draw.count = 17;
        assert!(!draw.valid());
    }

    #[test]
    fn preview_keeps_the_newest_eligible_capture_only() {
        let m = Metadata {
            capture: 1500,
            epoch: 6,
            width: 640,
            height: 360,
            ..Default::default()
        };
        let scope = Scope::new(2, 3, m, 1000, 0);
        let mut history = Drawings::new();
        for i in 0..=7 {
            history.push(
                Snapshot {
                    scope,
                    capture: 1000 + i * 80,
                    drawing: Default::default(),
                },
                1000,
            );
        }
        let visible = |s, now| history.read(s, m, now, 1000).map(|v| v.0);
        assert_eq!(visible(scope, 1590), Some(1480));
        assert_eq!(visible(scope, 1731), None);
        for other in [
            Scope { source: 7, ..scope },
            Scope {
                revision: 4,
                ..scope
            },
            Scope { epoch: 3, ..scope },
            Scope {
                width: 1280,
                ..scope
            },
            Scope {
                since: 1200,
                ..scope
            },
            Scope { pilot: 9, ..scope },
        ] {
            assert_eq!(visible(other, 1590), None);
        }
    }

    #[test]
    fn manual_overlay_has_no_backlog_and_yields_to_the_pilot() {
        let overlay = Overlay::default();
        let idle = Arc::new(Idle {
            queue: Latest::new().unwrap(),
            occupied: AtomicBool::new(false),
            history: Mutex::new(Drawings::new()),
        });
        let frame = |capture| {
            Arc::new(Frame {
                meta: Metadata {
                    capture,
                    width: 640,
                    height: 360,
                    epoch: 2,
                    ..Default::default()
                },
                ..Default::default()
            })
        };
        assert!(!overlay.enabled());
        drop(overlay.install(Some(Binding {
            plugin: "sample".into(),
            mask: 3,
            since: 1,
            last: 0,
            pilot: 0,
            idle: idle.clone(),
            worker: None,
        })));
        assert_eq!(overlay.pilot_mask("sample"), 3);
        assert_eq!(overlay.pilot_mask("different"), 0);
        overlay.offer(&frame(1000), 1, 1, 0, true, 1000);
        assert!(idle.queue.take().is_none());
        overlay.offer(&frame(1001), 1, 1, 0, false, 1000);
        overlay.offer(&frame(1101), 1, 1, 0, false, 1000);
        assert_eq!(idle.queue.take().unwrap().frame.meta.capture, 1001);
        idle.occupied.store(false, Release);
        overlay.offer(&frame(1200), 1, 1, 9, false, 1000);
        assert!(idle.queue.take().is_none());
        let mut draw = GuideDrawing {
            count: 1,
            ..Default::default()
        };
        draw.paths[0].end = 2;
        overlay.pilot_drawing(1, 1, frame(1200).meta, 9, &draw, 1000);
        assert!(
            overlay
                .presentation(1, 1, frame(1200).meta, 1250, 1000, 9)
                .is_some()
        );
        assert!(
            overlay
                .presentation(1, 1, frame(1200).meta, 1250, 1000, 10)
                .is_none()
        );
        overlay.offer(&frame(1300), 1, 1, 0, false, 1000);
        assert!(idle.queue.take().is_some());
        assert!(
            overlay
                .presentation(1, 1, frame(1300).meta, 1310, 1000, 0)
                .is_none()
        );
        drop(overlay.install(None));
        assert!(!overlay.enabled() && idle.queue.closed());
    }
}
