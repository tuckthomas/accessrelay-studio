//! One predictor per source. No session struct contains provider-owned pointers.
//! Freeze the control epoch before inference, and check it again before submitting.
use super::{
    capture::{Capture, Target},
    frame::{Colors, Frame, Metadata},
    model::{Analysis, Display, Models, Stop, workers::object_metrics::ObjectMetrics},
    provider::{Observation, Provider},
};
use crate::{
    abi::*,
    control::{
        bus::{Command, Evidence, FAILURE, Port},
        elapsed_ms, ms_ticks, scheduler,
    },
    d3d12::{qpc_frequency, qpc_now},
    engine::{Error, engine, invalid, state},
    live_v3::*,
};
use std::{
    ffi::c_void,
    sync::{
        Arc, Mutex, TryLockError,
        atomic::{AtomicBool, AtomicU64, Ordering::*},
    },
    thread::{self, JoinHandle},
};

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Source {
    pub hwnd: isize,
    pub pid: u32,
    pub flags: u32,
    pub max_age_ms: f64,
    pub colors: Colors,
    pub reserved: u32,
    pub statistics: Region,
    pub lease: u64,
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Status {
    pub epoch: u64,
    pub sequence: i64,
    pub capture: i64,
    pub completed: i64,
    pub pts: i64,
    pub compositor: i64,
    pub width: u32,
    pub height: u32,
    pub backend: u32,
    pub flags: u32,
    pub token: i64,
    pub region: Region,
    pub progress: f64,
    pub confidence: f64,
    pub time_ms: f64,
    pub uncertainty_ms: f64,
    pub observed: u64,
    pub decisions: u64,
    pub gaps: u64,
    pub expired: u64,
    pub dropped: u64,
    pub readback_us: u64,
    pub calls_us: u64,
    pub max_call_us: u64,
    pub pose_count: u64,
    pub object_count: u64,
    pub pose_us: u64,
    pub object_us: u64,
    pub history_gaps: u64,
    pub worker_failures: u32,
    pub modes: u32,
    pub failed: i32,
    pub ready: u32,
    pub received: u64,
    pub capture_drops: u64,
    pub superseded: u64,
}
#[derive(Default)]
pub(crate) struct Manager {
    staged: Providers,
    active: Option<Session>,
}
#[derive(Default)]
struct Providers {
    models: Models,
    guides: Option<super::guides::Binding>,
    predictor: Option<Provider>,
    tracker: Option<Provider>,
    scene: Option<Provider>,
    policy: Option<Provider>,
}
impl Manager {
    pub(super) fn install_guides(
        &mut self,
        binding: Option<super::guides::Binding>,
    ) -> Option<super::guides::Binding> {
        if let Some(session) = self.active.as_ref() {
            session.state.display.guides.install(binding)
        } else {
            std::mem::replace(&mut self.staged.guides, binding)
        }
    }
    pub(super) fn metrics(&self) -> Option<Arc<super::metrics::Metrics>> {
        self.active.as_ref().map(|s| s.state.metrics.clone())
    }
    pub(crate) fn preview(
        &self,
    ) -> Option<(Arc<super::preview::Mailbox>, Arc<Capture>, Arc<Display>)> {
        let s = &self.active.as_ref()?.state;
        s.capture
            .running()
            .then(|| (s.preview.clone(), s.capture.clone(), s.display.clone()))
    }
    pub(crate) fn caption_busy(&self) -> bool {
        self.active
            .as_ref()
            .is_some_and(|s| s.state.display.caption_busy())
    }
    pub(crate) fn grading(&self) -> bool {
        self.active
            .as_ref()
            .is_some_and(|s| s.state.grading && s.state.capture.running())
    }
    pub(crate) fn recording(&self, hwnd: isize, pid: u32) -> Option<Arc<Capture>> {
        let s = &self.active.as_ref()?.state;
        (s.source == (hwnd, pid) && s.capture.running()).then(|| s.capture.clone())
    }
}
struct State {
    source: (isize, u32),
    grading: bool,
    lease: u64,
    preview: Arc<super::preview::Mailbox>,
    metrics: Arc<super::metrics::Metrics>,
    overlay: Option<super::overlay::Observer>,
    display: Arc<Display>,
    stops: Vec<Arc<Stop>>,
    capture: Arc<Capture>,
    latest: Mutex<Status>,
    failed: AtomicBool,
    missed: AtomicU64,
}
struct Session {
    state: Arc<State>,
    capture: Option<JoinHandle<()>>,
    analysis: Option<JoinHandle<()>>,
}
impl Drop for Session {
    fn drop(&mut self) {
        self.state.capture.end();
        self.state.display.selection.stop();
        for stop in &self.state.stops {
            stop.terminate();
        }
        if let Some(t) = self.analysis.take() {
            let _ = t.join();
        }
        if let Some(t) = self.capture.take() {
            let _ = t.join();
        }
    }
}
impl Session {
    fn start(
        port: Arc<Port>,
        target: Target,
        opts: Source,
        mut providers: Providers,
    ) -> Result<Self, Error> {
        let colors = (opts.flags & 1 != 0).then_some(opts.colors);
        if opts.lease == 0
            || opts.reserved != 0
            || opts.flags & !127 != 0
            || opts.flags & 32 != 0 && opts.flags & 64 != 0
            || opts.flags & 16 != 0
                && (opts.hwnd == 0
                    || !opts.statistics.valid()
                    || opts.statistics.left >= 1.
                    || opts.statistics.top >= 1.)
            || colors.is_some_and(|c| !c.valid())
            || !(1.0..=1000.).contains(&opts.max_age_ms)
        {
            return Err(invalid("vision source configuration"));
        }
        let gpu = providers.models.gpu();
        if gpu && (opts.flags & 2 == 0 || opts.hwnd == 0 || colors.is_some())
            || !gpu && opts.flags & 2 != 0 && providers.models.temporal.is_some()
        {
            return Err(invalid("GPU preprocessing source or model"));
        }
        let deferred = opts.flags & 32 != 0;
        // Only unconditional CPU paths own a permanent readback. Deferred
        // loading alone does not request pixels. Active pose/object, preview
        // and recording consumers advertise their demand independently.
        let cpu = !gpu || providers.tracker.is_some() || providers.models.has_ocr();
        let capture =
            Capture::new(port, colors, gpu, cpu).ok_or_else(|| state("Frame event unavailable"))?;
        if gpu
            && providers.models.auxiliary_pixels()
            && opts.flags & 64 != 0
            && (opts.flags & 4 != 0 || providers.models.policies.signal())
        {
            capture.set_model_demand(true, qpc_now(), qpc_frequency());
        }
        let shared = Arc::new(State {
            source: (opts.hwnd, opts.pid),
            grading: providers.policy.is_some(),
            lease: opts.lease,
            preview: Default::default(),
            metrics: Default::default(),
            overlay: (opts.hwnd != 0).then(|| {
                super::overlay::Observer::new(
                    capture.clone(),
                    opts.statistics,
                    opts.flags & 16 != 0,
                )
            }),
            display: Display::new(
                &mut providers.models,
                providers.tracker.is_some(),
                deferred,
                opts.flags & 64 != 0,
            ),
            stops: providers.models.stops(),
            capture,
            latest: Mutex::new(Status::default()),
            failed: AtomicBool::new(false),
            missed: AtomicU64::new(0),
        });
        if providers.guides.is_some() {
            drop(shared.display.guides.install(providers.guides.take()));
        }
        let mut session = Self {
            state: shared.clone(),
            capture: None,
            analysis: None,
        };
        shared.capture.port.journal.begin_capture()?;
        session.capture = Some(shared.capture.spawn(target)?);
        session.analysis = Some(
            thread::Builder::new()
                .name("ar-vision".into())
                .stack_size(4 << 20)
                .spawn(move || {
                    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                        process(&shared, opts, providers)
                    }));
                    if shared.capture.running() && !matches!(result, Ok(Ok(()))) {
                        shared.failed.store(true, Release);
                        let port = &shared.capture.port;
                        port.emit(qpc_now(), FAILURE, 3, port.epoch.load(Acquire), 0);
                    }
                    shared.capture.end();
                })
                .map_err(|_| state("Cannot start native analysis"))?,
        );
        Ok(session)
    }
}
fn request(
    op: u32,
    generation: u64,
    sequence: i64,
    capture: i64,
    m: Metadata,
    input: &Evidence,
    hz: i64,
) -> Request {
    let mut c = input.context;
    c.minimum_lead_ms += elapsed_ms(qpc_now(), capture, hz).max(0.);
    if c.token == 0 {
        c.uncertainty_ms = 0.;
    }
    if let Some(pts) = m.pts {
        c.flags |= HAS_PTS;
        c.pts_ns = pts;
    }
    Request {
        op,
        generation: generation as i64,
        sequence,
        capture,
        width: m.width as u32,
        height: m.height as u32,
        source_width: m.width as u32,
        source_height: m.height as u32,
        stride: m.stride() as u32,
        context: c,
        ..Default::default()
    }
}
fn prediction(reply: &Reply, completed: i64, sequence: i64) -> Option<scheduler::Prediction> {
    let f = reply.flags;
    let e = reply.estimate;
    if f & (FORECAST | INVALIDATE | CONTINUE | WITHDRAW | BACKUP) == 0 || reply.token <= 0 {
        return None;
    }
    let mut flags = 0;
    if f & ACQUIRED != 0 && f & INVALIDATE == 0 {
        flags |= scheduler::TRACKED;
    }
    if f & INVALIDATE != 0 {
        flags |= scheduler::FAILURE;
    }
    if f & CONTINUE != 0 && f & INVALIDATE == 0 {
        flags |= scheduler::CONTINUE;
    }
    if f & WITHDRAW != 0 {
        flags |= scheduler::WITHDRAW;
    }
    if f & BACKUP != 0 {
        flags |= scheduler::BACKUP;
    }
    Some(scheduler::Prediction {
        generation: reply.generation as u64,
        token: reply.token as u64,
        sequence: sequence as u64,
        capture: reply.capture,
        completed,
        backup: if f & BACKUP != 0 { e.backup } else { 0 },
        context_load: e.context_load,
        release_ms: if f & FORECAST != 0 { e.time_ms } else { 0. },
        confidence: e.confidence,
        uncertainty_ms: e.uncertainty_ms,
        duration_ms: if f & STROKE != 0 { e.stroke_ms } else { 0. },
        flags,
        reserved: 0,
    })
}
struct Cursor {
    epoch: u64,
    owner: u64,
    sequence: i64,
    last: i64,
    limit: i64,
    paused: bool,
    hz: i64,
    age: i64,
}
impl Cursor {
    fn control(
        &mut self,
        provider: &mut Provider,
        op: u32,
        input: &Evidence,
        port: &Port,
        when: i64,
    ) -> Result<Reply, i32> {
        self.sequence += 1;
        let r = request(
            op,
            port.generation,
            self.sequence,
            when,
            Metadata::default(),
            input,
            self.hz,
        );
        let mut obs = Observation::new(r);
        obs.history = &input.history;
        Ok(provider.observe(&obs)?.reply)
    }
    fn reset(
        &mut self,
        providers: &mut Providers,
        input: &Evidence,
        port: &Port,
        when: i64,
    ) -> Result<(), i32> {
        for p in [
            &mut providers.predictor,
            &mut providers.tracker,
            &mut providers.scene,
        ]
        .into_iter()
        .flatten()
        {
            self.control(p, RESET, input, port, when)?;
        }
        self.last = 0;
        self.paused = false;
        self.limit = self.age;
        Ok(())
    }
    fn gap(
        &mut self,
        providers: &mut Providers,
        input: &Evidence,
        port: &Port,
        at: i64,
        status: &mut Status,
    ) -> Result<(), i32> {
        if self.paused || self.last == 0 {
            return Ok(());
        }
        self.paused = true;
        status.gaps += 1;
        status.ready = 0;
        port.fresh_until.store(0, Release);
        port.policy_until.store(0, Release);
        port.wake.signal();
        if let Some(p) = &mut providers.predictor {
            let reply = self.control(p, GAP, input, port, at)?;
            let anchor = if reply.flags & BACKUP != 0 {
                reply.estimate.backup
            } else {
                0
            };
            port.send(
                input.epoch,
                qpc_now(),
                Command::Gap {
                    token: reply.token as u64,
                    anchor,
                },
            );
        } else {
            port.revoke();
        }
        Ok(())
    }
}
fn publish(shared: &State, status: &mut Status) {
    let capture = &shared.capture;
    let d = &shared.display;
    status.pose_count = d.pose_count.load(Relaxed);
    status.object_count = d.object_count.load(Relaxed);
    status.pose_us = d.pose_us.load(Relaxed);
    status.object_us = d.object_us.load(Relaxed);
    status.history_gaps = d.gaps.load(Relaxed);
    status.worker_failures = d.failed.load(Acquire) | u32::from(d.selection.failed()) * 2;
    status.modes = d.selection.modes(status.modes);
    status.received = capture.seen.load(Relaxed);
    status.capture_drops = capture.dropped.load(Relaxed);
    status.superseded = capture.frames.lost.load(Relaxed);
    status.dropped = status.capture_drops + status.superseded + shared.missed.load(Relaxed);
    status.readback_us = capture.readback_us.load(Relaxed);
    if let Ok(mut lock) = shared.latest.try_lock() {
        *lock = *status;
    }
}
fn fresh(c: &Capture, m: Metadata, now: i64, age: i64, hz: i64, before: bool) -> bool {
    let changed = c.changed.load(Acquire);
    c.running()
        && m.epoch == c.source.load(Acquire)
        && (before && c.gpu || changed > 0 && now.saturating_sub(changed) < hz / 2)
        && m.capture <= now
        && now - m.capture <= age
        && m.compositor.is_none_or(|t| now.saturating_sub(t) <= age)
}
fn observe(
    provider: &mut Provider,
    frame: &Frame,
    mut req: Request,
    input: &Evidence,
    analysis: &mut Analysis,
) -> Result<Reply, i32> {
    let pose = analysis.take_pose(input.epoch, frame.meta, &mut req);
    let mut obs = Observation::new(req);
    if let Some(p) = &pose {
        obs.people = &p.people;
    }
    obs.pixels = &frame.pixels;
    obs.mask = &frame.mask;
    obs.history = &input.history;
    Ok(provider.observe(&obs)?.reply)
}
fn process(shared: &State, opts: Source, mut providers: Providers) -> Result<(), i32> {
    let cap = &shared.capture;
    let port = &cap.port;
    let hz = qpc_frequency();
    let age = ms_ticks(opts.max_age_ms, hz);
    let mut cursor = Cursor {
        epoch: 0,
        owner: 0,
        sequence: 0,
        last: 0,
        limit: age,
        paused: false,
        hz,
        age,
    };
    let mut input = Evidence::default();
    let mut status = Status::default();
    status.modes = providers.models.modes()
        | u32::from(providers.predictor.is_some())
        | u32::from(providers.tracker.is_some()) * 2;
    let mut analysis = Analysis::start(
        cap.clone(),
        shared.display.clone(),
        &mut providers.models,
        providers.scene.take(),
        providers.policy.take(),
        providers.tracker.is_some(),
        opts.flags & 4 != 0,
    )?;
    let mut floor = 0;
    while cap.running() {
        let budget = if cursor.paused || cursor.last == 0 {
            50
        } else {
            ((cursor.last + cursor.limit - qpc_now()).saturating_mul(1000) / hz).clamp(1, 50) as u32
        };
        let frame = cap.frames.wait(budget);
        let now = qpc_now();
        if !cap.running() {
            break;
        }
        if let Ok(lock) = port.evidence.lock() {
            input.update(&lock);
        } else {
            return Err(FAULT);
        }
        if input.epoch != port.epoch.load(Acquire) {
            continue;
        }
        let Some(frame) = frame else {
            if cursor.last > 0 && !cursor.paused && now - cursor.last > cursor.limit {
                cursor.gap(&mut providers, &input, port, now, &mut status)?;
                analysis.reset();
                if let Some(t) = &mut providers.models.temporal {
                    t.reset();
                }
                floor = now;
                publish(shared, &mut status);
            }
            continue;
        };
        let m = frame.meta;
        if m.capture < floor || m.capture <= cursor.last {
            if input.epoch == cursor.owner && m.capture <= cursor.last {
                analysis.object_out_of_order(m);
            }
            status.expired += 1;
            continue;
        }
        if cursor.epoch != m.epoch || cursor.owner != input.epoch {
            cursor.reset(&mut providers, &input, port, m.capture)?;
            analysis.reset();
            if let Some(t) = &mut providers.models.temporal {
                t.reset();
            }
            cursor.epoch = m.epoch;
            cursor.owner = input.epoch;
        }
        let is_fresh = fresh(cap, m, now, age, hz, true);
        if !is_fresh || cursor.last > 0 && m.capture - cursor.last > cursor.limit {
            if !cursor.paused {
                cursor.gap(&mut providers, &input, port, m.capture, &mut status)?;
                analysis.reset();
                if let Some(t) = &mut providers.models.temporal {
                    t.reset();
                }
            }
        }
        if !is_fresh {
            status.expired += 1;
            publish(shared, &mut status);
            continue;
        }
        cursor.paused = false;
        cursor.last = m.capture;
        cursor.sequence += 1;
        let req = request(
            PREDICT,
            port.generation,
            cursor.sequence,
            m.capture,
            m,
            &input,
            hz,
        );
        let start = qpc_now();
        let mut sample = super::metrics::Sample {
            epoch: m.epoch,
            sequence: m.sequence,
            capture: m.capture,
            started: start,
            compositor: m.compositor.unwrap_or(0),
            prepared: -1,
            inference: -1,
            readback: frame.readback_us,
            decoder_input: m.timing.input_qpc,
            decoder_output: m.timing.output_qpc,
            submitted: m.timing.submitted_qpc,
            shown_decode: m.timing.shown_decode_qpc,
            shown: m.timing.shown_qpc,
            ..Default::default()
        };
        let tracked = if let Some(p) = &mut providers.tracker {
            Some(analysis.track(p, &frame, req, cap)?)
        } else {
            None
        };
        let reply = if let Some(p) = &mut providers.predictor {
            let result = observe(p, &frame, req, &input, &mut analysis)?;
            sample.inference = qpc_now() - start;
            result
        } else if let Some(model) = &mut providers.models.temporal {
            if let Some(t) = tracked.filter(|t| t.flags & ACQUIRED == 0) {
                model.reset();
                t
            } else {
                model
                    .observe(
                        &frame,
                        &req,
                        tracked.map(|t| t.region),
                        hz,
                        cap,
                        &mut sample,
                    )
                    .map_err(|_| FAULT)?
            }
        } else {
            tracked.unwrap_or_else(|| Reply::for_request(&req))
        };
        let completed = qpc_now();
        let micros = (elapsed_ms(completed, start, hz) * 1000.) as u64;
        status.observed += 1;
        status.calls_us += micros;
        status.max_call_us = status.max_call_us.max(micros);
        let estimate = reply.estimate;
        cursor.limit = if (0.0..=1000.).contains(&estimate.max_gap_ms) && estimate.max_gap_ms > 0. {
            ms_ticks(estimate.max_gap_ms, hz).min(age)
        } else {
            age
        };
        status.epoch = m.epoch;
        status.sequence = m.sequence;
        status.capture = m.capture;
        status.completed = completed;
        status.pts = m.pts.unwrap_or(-1);
        status.compositor = m.compositor.unwrap_or(0);
        status.width = m.width as u32;
        status.height = m.height as u32;
        status.backend = m.backend;
        sample.completed = completed;
        sample.token = reply.token;
        sample.flags = reply.flags;
        sample.confidence = reply.estimate.confidence;
        sample.disposition = u32::from(port.recordings.training());
        status.token = reply.token;
        status.flags = reply.flags;
        status.region = reply.region;
        status.progress = estimate.progress;
        status.confidence = estimate.confidence;
        status.time_ms = estimate.time_ms;
        status.uncertainty_ms = estimate.uncertainty_ms;
        if input.epoch != port.epoch.load(Acquire) || !fresh(cap, m, completed, age, hz, false) {
            status.expired += 1;
            status.ready = 0;
            shared.metrics.offer(sample);
            port.recordings.frame(
                cap,
                &shared.display,
                &frame,
                &input,
                &reply,
                tracked.as_ref(),
                &analysis.court,
                completed,
                micros,
                false,
                false,
                false,
            );
            publish(shared, &mut status);
            continue;
        }
        let ready = !port.recordings.training()
            && reply.flags & CAN_ARM != 0
            && tracked.is_none_or(|t| t.flags & ACQUIRED != 0)
            && opts.flags & 8 == 0
            && (opts.flags & 2 == 0 || cap.gpu)
            && completed < m.capture + cursor.limit;
        status.ready = u32::from(ready);
        let until = if ready {
            (m.capture + cursor.limit).min(cap.changed.load(Acquire) + hz / 2)
        } else {
            0
        };
        port.fresh_until.store(until, Release);
        let policy = port.policy_roles.load(Acquire) as u32;
        let motion_ok = policy != 0
            && !port.recordings.training()
            && shared.display.failed.load(Acquire) & (1 | 32 | 64) == 0
            && (policy & crate::motion_v1::PILOT == 0 || ready);
        port.policy_until.store(
            if motion_ok {
                (m.capture + cursor.limit).min(cap.changed.load(Acquire) + hz / 2)
            } else {
                0
            },
            Release,
        );
        let (mut submitted, mut queued) = (false, false);
        if ready
            && input.context.flags & ARMED != 0
            && let Some(p) = prediction(&reply, completed, m.sequence)
        {
            status.decisions += 1;
            submitted = true;
            queued = port.send(input.epoch, completed, Command::Prediction(p));
        }
        port.wake.signal();
        sample.disposition |= 2 | (u32::from(submitted) << 2) | (u32::from(queued) << 3);
        shared.metrics.offer(sample);
        port.recordings.frame(
            cap,
            &shared.display,
            &frame,
            &input,
            &reply,
            tracked.as_ref(),
            &analysis.court,
            completed,
            micros,
            true,
            submitted,
            queued,
        );
        analysis.schedule(cap, &frame, &input, &reply);
        if input.context.token == 0
            && !shared.display.caption_busy()
            && let Some(overlay) = &shared.overlay
        {
            overlay.offer(&frame);
        }
        if shared.preview.requested() {
            shared.preview.offer(
                &frame,
                input.epoch,
                &reply,
                tracked.as_ref(),
                &analysis,
                providers.predictor.is_some() || providers.models.temporal.is_some(),
            );
        }
        shared.missed.store(analysis.drops(), Relaxed);
        publish(shared, &mut status);
    }
    Ok(())
}
fn analysis_target(id: u64, generation: u64, lease: u64) -> Result<Arc<State>, Error> {
    let e = engine(id)?;
    let manager = e
        .vision
        .lock()
        .map_err(|_| state("Vision owner unavailable"))?;
    let s = manager
        .active
        .as_ref()
        .ok_or_else(|| state("No active capture"))?;
    if e.port().generation != generation
        || !e.port().alive()
        || s.state.lease != lease
        || !s.state.capture.running()
        || !s.state.display.selection.supported
    {
        return Err(state("Analysis owner changed"));
    }
    Ok(s.state.clone())
}

/// Only optional models may enter a running session. Validate the lease on both
/// sides of inference session creation. Never load weights under the engine lock.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_load_auxiliary_v1(
    id: u64,
    generation: u64,
    lease: u64,
    data: *const u8,
    length: usize,
) -> i32 {
    ffi_guard(|| {
        if data.is_null() || !(1..=131072).contains(&length) {
            return Err(invalid("Auxiliary model configuration"));
        }
        let current = analysis_target(id, generation, lease)?;
        let models = Models::additional(unsafe { std::slice::from_raw_parts(data, length) })?;
        let after = analysis_target(id, generation, lease)?;
        if !Arc::ptr_eq(&current, &after) {
            return Err(state("Capture changed while loading"));
        }
        current.display.selection.install(models)
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_analysis_v1(
    id: u64,
    generation: u64,
    lease: u64,
    enabled: u32,
    modes: *const u8,
    length: usize,
) -> i32 {
    ffi_guard(|| {
        if modes.is_null() || !(2..=34).contains(&length) || enabled > 1 {
            return Err(invalid("Analysis choices"));
        }
        let session = analysis_target(id, generation, lease)?;
        session.display.selection.configure(enabled != 0, unsafe {
            std::slice::from_raw_parts(modes, length)
        })
    })
}

/// Latest preference update, scoped to the exact capture. The grading worker
/// applies it between operations. The old timing policy is fenced immediately.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_preferences_v1(
    id: u64,
    generation: u64,
    lease: u64,
    data: *const u8,
    length: usize,
    at: *mut i64,
) -> i32 {
    ffi_guard(|| {
        if data.is_null()
            || !(1..=MAX_PREFERENCES).contains(&length)
            || at.is_null()
            || !at.is_aligned()
        {
            return Err(invalid("feedback preferences"));
        }
        let bytes = unsafe { std::slice::from_raw_parts(data, length) }.to_vec();
        let e = engine(id)?;
        let manager = e
            .vision
            .lock()
            .map_err(|_| state("Vision owner unavailable"))?;
        let session = manager
            .active
            .as_ref()
            .ok_or_else(|| state("No active capture"))?;
        let s = &session.state;
        if e.port().generation != generation
            || !s.grading
            || s.lease != lease
            || !s.capture.running()
        {
            return Err(state("Feedback owner changed"));
        }
        let mut pending = s
            .display
            .preferences
            .lock()
            .map_err(|_| state("Feedback reader unavailable"))?;
        let changed = qpc_now();
        e.port().preference_at.store(changed, Release);
        *pending = Some((changed, bytes));
        unsafe {
            at.write(changed);
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_stage_policy_v1(
    id: u64,
    generation: u64,
    payload: *const u8,
    length: usize,
) -> i32 {
    ffi_guard(|| {
        if payload.is_null() || !(1..=16_777_216).contains(&length) {
            return Err(invalid("policy staging request"));
        }
        let e = engine(id)?;
        let mut m = e
            .vision
            .lock()
            .map_err(|_| state("Vision owner unavailable"))?;
        if e.port().generation != generation || !e.port().alive() || m.active.is_some() {
            return Err(state("Policy staging session expired or active"));
        }
        m.staged
            .models
            .policies
            .stage(unsafe { std::slice::from_raw_parts(payload, length) })
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_stage_model_v1(
    id: u64,
    generation: u64,
    payload: *const u8,
    length: usize,
) -> i32 {
    ffi_guard(|| {
        if payload.is_null() || !(1..=131072).contains(&length) {
            return Err(invalid("model staging request"));
        }
        let e = engine(id)?;
        let mut m = e
            .vision
            .lock()
            .map_err(|_| state("Vision owner unavailable"))?;
        if e.port().generation != generation || !e.port().alive() || m.active.is_some() {
            return Err(state("Model staging session expired or active"));
        }
        m.staged
            .models
            .stage(unsafe { std::slice::from_raw_parts(payload, length) })
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_bind_vision_v1(
    id: u64,
    generation: u64,
    kind: u32,
    resolve: Option<Resolve>,
    root: *mut c_void,
    config: *const u8,
    length: usize,
) -> i32 {
    ffi_guard(|| {
        let e = engine(id)?;
        if e.port().generation != generation || !e.port().alive() {
            return Err(state("Vision session expired"));
        }
        if config.is_null() || root.is_null() || !(1..=4_194_304).contains(&length) {
            return Err(invalid("vision configuration"));
        }
        let resolve = resolve.ok_or_else(|| invalid("vision provider"))?;
        let mut manager = e
            .vision
            .lock()
            .map_err(|_| state("Vision owner unavailable"))?;
        if manager.active.is_some() {
            return Err(state("Stop the active capture before changing providers"));
        }
        let target = match kind {
            PREDICT => &mut manager.staged.predictor,
            TRACK => &mut manager.staged.tracker,
            SCENE => &mut manager.staged.scene,
            POLICY => &mut manager.staged.policy,
            _ => return Err(invalid("provider role")),
        };
        if target.is_some() {
            return Err(state("Duplicate native vision service"));
        }
        let bytes = unsafe { std::slice::from_raw_parts(config, length) };
        let provider = unsafe { Provider::open(resolve, root, bytes, generation as i64, kind) }
            .map_err(|code| {
                (
                    AR_ERR_ABI_MISMATCH,
                    format!("Native vision service {kind} refused setup ({code})"),
                )
            })?;
        *target = Some(provider);
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_start_vision_v1(
    id: u64,
    generation: u64,
    options: *const Source,
    bytes: usize,
    status_size: usize,
) -> i32 {
    ffi_guard(|| {
        if options.is_null()
            || !options.is_aligned()
            || bytes != size_of::<Source>()
            || status_size != size_of::<Status>()
        {
            return Err(invalid("capture ABI"));
        }
        let opts = unsafe { options.read() };
        let e = engine(id)?;
        if e.port().generation != generation || !e.port().alive() {
            return Err(state("Vision session expired"));
        }
        let mut manager = e
            .vision
            .lock()
            .map_err(|_| state("Vision owner unavailable"))?;
        let staged = &manager.staged;
        staged
            .models
            .validate(staged.tracker.is_some(), opts.flags & 32 != 0)?;
        let predictors =
            u8::from(staged.predictor.is_some()) + u8::from(staged.models.temporal.is_some());
        if manager.active.is_some()
            || staged.policy.is_some()
                && (staged.tracker.is_some() || predictors != 1 || !staged.models.has_ocr())
            || staged.models.policies.pilot() && (predictors != 1 || opts.flags & 8 != 0)
            || staged.models.policies.signal() && staged.scene.is_none()
            || predictors > 1
            || predictors == 0 && staged.tracker.is_none() && opts.flags & 8 == 0
            || staged.tracker.is_some() && staged.predictor.is_some()
        {
            return Err(state(
                "Choose one prediction mode or explicit observation mode while stopped",
            ));
        }
        let target = if opts.hwnd == 0 && opts.pid == 0 {
            Target::Direct(
                e.source
                    .as_ref()
                    .and_then(|s| s.subscribe())
                    .ok_or_else(|| state("No available native video track"))?,
            )
        } else {
            if !super::window::valid(opts.hwnd, opts.pid) {
                return Err(invalid("capture window"));
            }
            Target::Window {
                hwnd: opts.hwnd,
                pid: opts.pid,
            }
        };
        let providers = std::mem::take(&mut manager.staged);
        manager.active = Some(Session::start(e.port().clone(), target, opts, providers)?);
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_vision_status_v1(
    id: u64,
    out: *mut Status,
    bytes: usize,
) -> i32 {
    ffi_guard(|| {
        if out.is_null() || !out.is_aligned() || bytes != size_of::<Status>() {
            return Err(invalid("vision status layout"));
        }
        let e = engine(id)?;
        let manager = e
            .vision
            .lock()
            .map_err(|_| state("Vision owner unavailable"))?;
        let s = &manager
            .active
            .as_ref()
            .ok_or_else(|| state("No active capture"))?
            .state;
        let mut snapshot = *s
            .latest
            .lock()
            .map_err(|_| state("Vision status unavailable"))?;
        if !s.capture.running() || s.failed.load(Acquire) {
            snapshot.failed = 1;
            snapshot.ready = 0;
        }
        if s.capture.port.fresh_until.load(Acquire) <= qpc_now() {
            snapshot.ready = 0;
        }
        unsafe {
            out.write(snapshot);
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_object_metrics_v1(
    id: u64,
    out: *mut ObjectMetrics,
    bytes: usize,
) -> i32 {
    ffi_guard(|| {
        if out.is_null() || !out.is_aligned() || bytes != size_of::<ObjectMetrics>() {
            return Err(invalid("object metrics layout"));
        }
        let counters = {
            let e = engine(id)?;
            let manager = e.vision.try_lock().map_err(|error| match error {
                TryLockError::WouldBlock => (AR_ERR_NOT_READY, "Vision owner busy".into()),
                TryLockError::Poisoned(_) => state("Vision owner unavailable"),
            })?;
            let s = &manager
                .active
                .as_ref()
                .ok_or_else(|| state("No active capture"))?
                .state;
            if !s.capture.running() || s.failed.load(Acquire) {
                return Err(state("Capture unavailable"));
            }
            s.display.selection.metrics()?
        };
        // No owner or route lock is held during percentile calculation.
        // The caller can discard a concurrent replacement by its metrics ID.
        let snapshot =
            counters.map_or_else(ObjectMetrics::default, |m| m.snapshot(qpc_frequency()));
        unsafe {
            out.write(snapshot);
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub extern "C" fn ar_engine_stop_vision_v1(id: u64) -> i32 {
    ffi_guard(|| {
        let e = engine(id)?;
        let mut manager = e
            .vision
            .lock()
            .map_err(|_| state("Vision owner unavailable"))?;
        manager.active.take();
        manager.staged = Providers::default();
        Ok(())
    })
}

#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn vision_layout_errors_are_rejected_before_owner_lookup() {
        let mut buffer = [0u64; 128];
        let aligned = buffer.as_mut_ptr().cast::<u8>();
        let misaligned = aligned.wrapping_add(1);
        unsafe {
            assert_eq!(
                ar_engine_object_metrics_v1(0, aligned.cast(), 168),
                AR_ERR_INVALID_ARG
            );
            assert_eq!(
                ar_engine_object_metrics_v1(0, misaligned.cast(), size_of::<ObjectMetrics>()),
                AR_ERR_INVALID_ARG
            );
            assert_eq!(
                ar_engine_vision_status_v1(0, misaligned.cast(), size_of::<Status>()),
                AR_ERR_INVALID_ARG
            );
            assert_eq!(
                ar_engine_start_vision_v1(
                    0,
                    0,
                    misaligned.cast(),
                    size_of::<Source>(),
                    size_of::<Status>()
                ),
                AR_ERR_INVALID_ARG
            );
        }
        assert_eq!(buffer, [0u64; 128]);
    }
    #[test]
    fn policy_status_retains_capture_time_and_the_opaque_record() {
        let mut d = crate::motion_v1::Decision {
            capture: 103,
            owner: 9,
            ..Default::default()
        };
        d.display.bytes[..3].copy_from_slice(&[0, 255, 42]);
        d.display.count = 3;
        let mut s = PolicyStatus::default();
        s.update(&d);
        assert_eq!(size_of::<PolicyStatus>(), 808);
        assert_eq!((s.at, s.owner, s.display.count), (103, 9, 3));
        assert_eq!(&s.display.bytes[..3], &[0, 255, 42]);
    }
    #[test]
    fn no_decision_without_a_token() {
        let mut r = Reply {
            generation: 3,
            sequence: 1,
            capture: 100,
            flags: FORECAST | ACQUIRED,
            ..Default::default()
        };
        assert!(prediction(&r, 105, 1).is_none());
        r.token = 2;
        assert_eq!(prediction(&r, 105, 4).unwrap().sequence, 4);
        r.flags = INVALIDATE | ACQUIRED;
        assert_eq!(prediction(&r, 105, 5).unwrap().flags, scheduler::FAILURE);
        r.flags = ACQUIRED;
        assert!(prediction(&r, 105, 6).is_none());
    }
}

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct PolicyStatus {
    epoch: u64,
    owner: u64,
    sequence: i64,
    at: i64,
    flags: u32,
    roles: u32,
    x: f64,
    y: f64,
    target: Point,
    progress: [u32; 4],
    message: Text<512>,
    goal: Text<128>,
    display: crate::motion_v1::DisplayRecord,
}
impl PolicyStatus {
    fn update(&mut self, d: &crate::motion_v1::Decision) {
        self.epoch = d.epoch;
        self.owner = d.owner;
        self.sequence = d.sequence;
        self.at = d.capture;
        self.flags = d.flags;
        self.x = d.x;
        self.y = d.y;
        self.target = d.target;
        self.progress = d.progress;
        self.message = d.message;
        self.goal = d.goal;
        self.display = d.display;
    }
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_policy_status_v1(
    id: u64,
    out: *mut PolicyStatus,
    bytes: usize,
) -> i32 {
    ffi_guard(|| {
        if out.is_null() || bytes != size_of::<PolicyStatus>() {
            return Err(invalid("policy status layout"));
        }
        let e = engine(id)?;
        let port = e.port();
        let latest = port
            .policy_result
            .lock()
            .map_err(|_| state("Policy status unavailable"))?;
        let mut status = PolicyStatus {
            roles: port.policy_roles.load(Acquire) as u32,
            ..Default::default()
        };
        if let Some(d) = latest.as_ref().filter(|d| {
            d.epoch == port.epoch.load(Acquire) && d.generation as u64 == port.generation
        }) {
            status.update(d);
        }
        unsafe {
            out.write(status);
        }
        Ok(())
    })
}
