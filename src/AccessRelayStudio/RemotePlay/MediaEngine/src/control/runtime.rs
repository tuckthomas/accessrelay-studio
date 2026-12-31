//! One owner for physical samples, automation, deadline wakes and accepted reports.
//! All input and observation producers have bounded queues. The UI reads snapshots only.
use super::{
    Pad,
    bus::{self, Command, Envelope, History, Port, Snapshot},
    devices::{Configuration, Frame, Reader},
    elapsed_ms,
    feedback::{Feedback, Kind},
    input::{Manual, Movement, Navigation, Settings, SwitchAction},
    menu::Menu,
    ms_ticks,
    route::{Remote, Route, Usb},
    scheduler::{Arbiter, Config, Delay},
};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    platform::Timer,
    stream::{Feed, Window},
};
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering::*},
        mpsc::{Receiver, TryRecvError},
    },
    thread::{self, JoinHandle},
};
pub(crate) enum Destination {
    Observe,
    Local,
    Stream(Remote),
}
pub(crate) struct Setup {
    pub input: Configuration,
    pub manual: Settings,
    pub shot: Config,
    pub variation: super::variation::Motion,
    pub scripts: super::scripts::Scripts,
    pub navigation: Option<Navigation>,
    pub destination: Destination,
    pub feed: Option<Feed>,
    pub enabled: bool,
    pub adaptive: bool,
    pub saved: Option<(u32, f64)>,
    pub volume: f64,
    pub strength: f64,
}
static OWNED: AtomicBool = AtomicBool::new(false);
struct Ownership;
impl Drop for Ownership {
    fn drop(&mut self) {
        OWNED.store(false, Release);
    }
}

pub(crate) struct Runtime {
    pub port: Arc<Port>,
    worker: Option<JoinHandle<()>>,
}
impl Runtime {
    pub fn start(setup: Setup) -> Option<Self> {
        if !setup.shot.valid()
            || setup.shot.frequency != qpc_frequency()
            || !setup.manual.valid()
            || !setup
                .input
                .valid(matches!(&setup.destination, Destination::Local))
            || !(0.0..=1.0).contains(&setup.volume)
            || !(0.0..=0.5).contains(&setup.strength)
        {
            return None;
        }
        let (port, rx) = Port::create(setup.shot.generation)?;
        OWNED.compare_exchange(false, true, AcqRel, Acquire).ok()?;
        let owner = Ownership;
        let shared = port.clone();
        let worker = thread::Builder::new()
            .name("ar-control".into())
            .spawn(move || {
                let _lease = owner;
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    let mut c = Control::new(shared.clone(), setup)?;
                    c.run(rx)
                }));
                shared.finished.store(true, Release);
                let normal = matches!(result, Ok(Some(()))) && shared.stop.load(Acquire);
                shared.emit(
                    qpc_now(),
                    if normal { bus::LIFECYCLE } else { bus::FAILURE },
                    0,
                    shared.epoch.load(Acquire),
                    0,
                );
            })
            .ok()?;
        Some(Self {
            port,
            worker: Some(worker),
        })
    }
}
impl Drop for Runtime {
    fn drop(&mut self) {
        self.port.shutdown();
        if let Some(t) = self.worker.take() {
            let _ = t.join();
        }
    }
}
struct Metrics {
    times: Vec<i64>,
    next: i64,
    last: i64,
    visible: [i64; 22],
}
impl Metrics {
    fn sample(&mut self, frame: Frame, hz: i64, s: &mut Snapshot) {
        let raw = frame.raw;
        let now = raw.at;
        if self.last > 0 && now > self.last && self.times.len() < 512 {
            self.times.push(now - self.last);
        }
        self.last = now;
        if self.next == 0 {
            self.next = now + hz / 2;
        }
        if now >= self.next && !self.times.is_empty() {
            self.times.sort_unstable();
            let n = self.times.len();
            s.poll_mean_ms = self
                .times
                .iter()
                .map(|x| elapsed_ms(*x, 0, hz))
                .sum::<f64>()
                / n as f64;
            let percentile =
                |pct: usize| elapsed_ms(self.times[(n * pct).div_ceil(100) - 1], 0, hz);
            s.poll_p95_ms = percentile(95usize);
            s.poll_p99_ms = percentile(99);
            self.next = now + hz / 2;
            self.times.clear();
        }
        if raw.taps != 0 {
            s.paddle_pulses += 1;
            s.last_paddles = u32::from(raw.taps);
        }
        if raw.connected == 0 || raw.device_epoch != s.physical.device_epoch {
            self.visible.fill(0);
        }
        s.visible = 0;
        let mask = raw.pad.mask(raw.held | raw.taps);
        if raw.connected != 0 {
            for (i, t) in self.visible.iter_mut().enumerate() {
                if mask & (1 << i) != 0 {
                    *t = now + ms_ticks(120., hz);
                }
                if now < *t {
                    s.visible |= 1 << i;
                }
            }
        }
    }
}

struct Control {
    port: Arc<Port>,
    epoch: u64,
    origin: i64,
    hz: i64,
    route: Route,
    route_epoch: u64,
    feedback: Option<Feedback>,
    reader: Reader,
    arbiter: Arbiter,
    scripts: Option<super::scripts::Bridge>,
    motion: Movement,
    manual: Manual,
    capture: Option<Arc<super::practice::Slot>>,
    settings: Settings,
    navigation: Option<Navigation>,
    menu: Menu,
    in_menu: bool,
    editor: bool,
    ready: bool,
    neutral: bool,
    stalled: bool,
    nav_published: u64,
    timer: Timer,
    history: History,
    stream: Window,
    feed: Option<Feed>,
    saved: Option<(u32, f64)>,
    enabled: bool,
    adaptive: bool,
    delay: Delay,
    stream_at: i64,
    next_meter: i64,
    frame: Frame,
    deferred: Option<Frame>,
    composed: Pad,
    virtual_hold: bool,
    metrics: Metrics,
    status: Snapshot,
    receipt: Option<(u64, bool, bool)>,
}
impl Control {
    fn new(port: Arc<Port>, cfg: Setup) -> Option<Self> {
        let hz = qpc_frequency();
        let timer = Timer::new(hz)?;
        let arbiter = Arbiter::configured(cfg.shot, cfg.variation)?;
        let scripts = if cfg.scripts.empty() {
            None
        } else {
            Some(super::scripts::Bridge::start(
                cfg.scripts,
                port.clone(),
                arbiter.cfg.trigger,
            )?)
        };
        let app = cfg.input.app.clone();
        let reader = Reader::start(cfg.input, port.wake.clone())?;
        let route = match cfg.destination {
            Destination::Observe => Route::Observe,
            Destination::Stream(t) => Route::Remote(t),
            Destination::Local => Route::Usb(Usb::start(app, port.wake.clone())?),
        };
        let feedback = if route.live() {
            Feedback::new(cfg.volume, cfg.strength, reader.cues.clone())
        } else {
            None
        };
        let origin = qpc_now();
        let status = Snapshot {
            generation: port.generation,
            ..Default::default()
        };
        Some(Self {
            port,
            epoch: 1,
            origin,
            hz,
            route,
            route_epoch: 0,
            feedback,
            reader,
            arbiter,
            scripts,
            motion: Movement::default(),
            manual: Manual::default(),
            capture: None,
            settings: cfg.manual,
            navigation: cfg.navigation,
            menu: Menu::default(),
            in_menu: false,
            editor: false,
            ready: false,
            neutral: false,
            stalled: true,
            nav_published: 0,
            timer,
            history: History::default(),
            stream: Window::new(hz),
            feed: cfg.feed,
            saved: cfg.saved,
            enabled: cfg.enabled,
            adaptive: cfg.adaptive,
            delay: Delay::default(),
            stream_at: 0,
            next_meter: 0,
            frame: Frame::default(),
            deferred: None,
            composed: Pad::default(),
            virtual_hold: false,
            metrics: Metrics {
                times: Vec::with_capacity(512),
                next: 0,
                last: 0,
                visible: [0; 22],
            },
            status,
            receipt: None,
        })
    }
    fn time_ms(&self, at: i64) -> i64 {
        (i128::from(at.saturating_sub(self.origin)) * 1000 / i128::from(self.hz)) as i64
    }
    fn cancel(&mut self, now: i64, wireless: bool) {
        if let Some(s) = self.capture.take() {
            s.cancel();
        }
        if !wireless {
            self.arbiter.arm(false);
            self.motion.stop();
        }
        self.arbiter.reset();
        self.deferred = None;
        self.manual.reset();
        if let Some(scripts) = &mut self.scripts {
            scripts.cancel();
        }
        self.history.reset();
        self.virtual_hold = false;
        self.composed = Pad::default();
        self.neutral = false;
        if let Some(nav) = &mut self.navigation {
            nav.reset();
            self.nav_published = 0;
        }
        if let Some(feedback) = &mut self.feedback {
            feedback.cancel();
        }
        self.status.output = Pad::default();
        if self.route_epoch != 0 {
            let _ = self.route.send(self.route_epoch, Pad::default(), now);
        }
    }
    fn revoke(&mut self, now: i64) {
        self.port.revoke();
        self.epoch = self.port.epoch.load(Acquire);
        self.cancel(now, false);
    }
    fn update_delay(&mut self, now: i64) {
        if now < self.next_meter {
            return;
        }
        self.next_meter = now + self.hz / 10;
        if let Some(feed) = &self.feed {
            if let Ok(lock) = feed.try_lock()
                && let Some(reading) = *lock
                && reading.at > self.stream_at
            {
                self.stream_at = reading.at;
                self.stream.observe(reading);
            }
            let assessment = self.stream.assess(
                self.arbiter.started(),
                now,
                self.arbiter.cfg.uncertainty_ms,
                self.enabled,
                self.adaptive,
                self.saved,
            );
            self.delay = assessment.delay;
            self.delay.fps = assessment.fps;
            self.delay.can_adapt = assessment.can_adapt;
            self.delay.changing = assessment.changing;
        } else {
            self.delay.can_adapt = !self.enabled;
        }
    }
    fn handle(&mut self, msg: Envelope, now: i64) {
        if msg.epoch != self.epoch || now < msg.at {
            return;
        }
        let stale = now - msg.at > self.hz / 4;
        if self.capture.is_some()
            && matches!(
                msg.command,
                Command::Arm(true)
                    | Command::Scripts(true)
                    | Command::StartMotion(_)
                    | Command::Move(_)
                    | Command::Prediction(_)
            )
        {
            return;
        }
        match msg.command {
            Command::Manual(key) => {
                let slot = self
                    .port
                    .practice
                    .try_lock()
                    .ok()
                    .and_then(|w| w.upgrade())
                    .filter(|s| s.key == key);
                if let Some(s) = slot {
                    if stale
                        || self.capture.is_some()
                        || self.stalled
                        || self.navigation.is_some()
                        || self.editor
                        || self.in_menu
                        || self.frame.raw.connected == 0
                        || self.route_epoch == 0
                        || !self.neutral
                        || self.arbiter.armed()
                        || self.motion.configured()
                        || self.scripts.as_ref().is_some_and(|s| s.enabled)
                    {
                        s.cancel();
                    } else {
                        self.cancel(now, false);
                        if s.grant() {
                            self.capture = Some(s);
                        }
                    }
                }
            }
            Command::Arm(true)
                if !stale
                    && self.ready
                    && self.neutral
                    && self.route_epoch != 0
                    && !self.stalled
                    && (self.arbiter.cfg.kind != 0
                        || self.settings.sticky & self.arbiter.cfg.trigger == 0
                            && !self
                                .scripts
                                .as_ref()
                                .is_some_and(|s| s.enabled && s.conflict))
                    && !self.in_menu
                    && !self.editor
                    && self.navigation.is_none()
                    && self.frame.raw.connected != 0 =>
            {
                self.arbiter.arm(true);
                self.next_meter = 0;
            }
            Command::Arm(false) => self.cancel(now, false),
            Command::Gap { token, anchor } if !stale && token == self.arbiter.token() => {
                self.motion.gap();
                self.arbiter.pause_capture(now, token, anchor);
                if self.ready {
                    self.arbiter.resume_capture();
                }
            }
            Command::Suppress(value) => {
                if value != self.editor {
                    self.reader.suppress(value);
                    self.editor = value;
                    self.menu.reset();
                    self.cancel(now, false);
                }
            }
            Command::Menu(mode) if mode <= 2 => self.menu.mode = mode,
            Command::StartMotion(mode)
                if !stale
                    && self.port.policy_until.load(Acquire) > now
                    && self.neutral
                    && !self.stalled
                    && self.route_epoch != 0
                    && self.frame.raw.connected != 0
                    && !self.editor
                    && !self.in_menu
                    && self.navigation.is_none() =>
            {
                if let super::input::MotionMode::Offline { wireless_remote } = mode {
                    if !self.ready
                        || !self.arbiter.armed()
                        || self.arbiter.busy()
                        || wireless_remote && (!self.route.remote() || self.frame.raw.wireless == 0)
                        || self.settings.manual(
                            self.frame.raw.pad,
                            self.frame.raw.taps | self.frame.raw.held,
                        )
                    {
                        return;
                    }
                }
                if !self.motion.configured() && self.port.policy_roles.load(Acquire) != 0 {
                    self.motion.start(mode, now);
                }
            }
            Command::Move(intent) if !stale => {
                self.motion.publish(intent, now);
            }
            Command::StopMotion => {
                self.motion.stop();
                self.deferred = None;
                self.manual.reset();
                self.cancel(now, false);
            }
            Command::Prediction(p)
                if !stale && self.ready && self.arbiter.armed() && !self.stalled =>
            {
                let before = self.arbiter.output();
                let tracked = p.flags & super::scheduler::TRACKED != 0;
                let accepted = self.arbiter.submit(p, now, self.delay);
                self.port.recordings.decision(p.capture, accepted);
                if accepted
                    && tracked
                    && let Some(f) = self.feedback.as_mut()
                {
                    f.post(
                        Kind::Locked,
                        p.token,
                        self.frame.raw.device_epoch,
                        now,
                        self.hz,
                    );
                }
                if before != self.arbiter.output() {
                    self.submit(self.arbiter.output(), now, true);
                }
            }
            Command::Tune(id, t) => {
                let valid = !stale
                    && self.ready
                    && !self.stalled
                    && !self.editor
                    && !self.in_menu
                    && self.route_epoch != 0
                    && self.port.alive()
                    && self.port.epoch.load(Acquire) == msg.epoch
                    && self.port.fresh_until.load(Acquire) >= now
                    && self.arbiter.can_stage(t, now, self.delay);
                if self.port.decide(id, valid) {
                    self.arbiter.stage(t);
                }
            }
            Command::PreviewCue if !stale => {
                if let Some(f) = self.feedback.as_mut() {
                    f.post(
                        Kind::Test,
                        now as u64,
                        self.frame.raw.device_epoch,
                        now,
                        self.hz,
                    );
                }
            }
            Command::Scripts(enabled) if !stale => {
                if self.scripts.as_ref().is_some_and(|s| s.enabled != enabled) {
                    self.cancel(now, false);
                    if let Some(s) = &mut self.scripts {
                        s.enabled = enabled;
                    }
                }
            }
            Command::Profile(id) => {
                self.cancel(now, false);
                if let Some(f) = self.feedback.as_mut() {
                    f.post(Kind::Profile, id, self.frame.raw.device_epoch, now, self.hz);
                }
            }
            _ => {}
        }
    }
    fn sample(&mut self, mut f: Frame, now: i64) {
        if f.raw.at <= self.frame.raw.at || f.raw.at > now || now - f.raw.at > self.hz / 20 {
            return;
        }
        self.stalled = false;
        let ms = self.time_ms(f.raw.at);
        self.metrics.sample(f, self.hz, &mut self.status);
        if f.raw.device_epoch != self.frame.raw.device_epoch {
            let sleeping = self.motion.permits_sleep(
                self.route.remote(),
                self.arbiter.armed(),
                self.route_epoch != 0,
            ) && (f.raw.connected == 0 || f.raw.wireless != 0);
            self.cancel(now, sleeping);
            self.menu.reset();
            self.port.emit(
                f.raw.at,
                bus::DEVICE,
                f.connected,
                self.epoch,
                f.raw.device_epoch,
            );
        }
        self.status.physical = f.raw;
        self.status.connected = f.connected;
        let (capture, action) = self.menu.sample(&mut f, ms);
        if let Some(action) = action {
            self.port
                .emit(f.raw.at, bus::MENU, action as u32, self.epoch, 0);
        }
        if capture && !self.in_menu {
            self.cancel(now, false);
        }
        self.in_menu = capture;
        if !self.in_menu
            && !self.editor
            && let Some(nav) = &mut self.navigation
        {
            let mut s = f.raw;
            s.pad = f.navigation;
            s.connected = (f.connected & 1) as u8;
            nav.sample(s, ms);
            if let Some(e) = nav.events.back()
                && e.sequence > self.nav_published
            {
                self.port.emit(
                    f.raw.at,
                    bus::NAV,
                    u32::from(e.action == SwitchAction::Activate),
                    e.generation,
                    e.sequence,
                );
                self.nav_published = e.sequence;
            }
        }
        self.frame = f;
        let suppressed =
            self.editor || capture || self.navigation.is_some() || self.route_epoch == 0;
        let sleeping = f.raw.connected == 0
            && self.motion.permits_sleep(
                self.route.remote(),
                self.arbiter.armed(),
                self.route_epoch != 0,
            );
        if let Some(s) = &self.capture {
            if suppressed || f.raw.connected == 0 || !s.active() {
                self.cancel(now, false);
            } else {
                s.sample(f.raw);
                self.neutral = false;
                self.composed = f.raw.pad;
                self.history.sample(f, self.composed, self.hz);
                self.submit(f.raw.pad, now, false);
            }
            return;
        }
        let mut filtered = f.raw;
        let mut cfg = self.settings;
        if self.arbiter.armed() && self.arbiter.cfg.assigned() {
            self.arbiter.cfg.consume(&mut filtered.pad);
            cfg.reserved |= self.arbiter.cfg.trigger;
            let reserved = (cfg.reserved >> 18) as u8;
            filtered.held &= !reserved;
            filtered.taps &= !reserved;
        }
        let manual = self.manual.sample(filtered, &cfg, self.hz, suppressed);
        self.neutral = !suppressed && (manual.is_some() || sleeping);
        if !self.neutral {
            if let Some(scripts) = &mut self.scripts {
                scripts.cancel();
            }
            self.virtual_hold = false;
            self.motion.stop();
            self.arbiter.reset();
            self.composed = Pad::default();
            self.submit(Pad::default(), now, false);
            return;
        }
        let base = manual.unwrap_or_default();
        if let Some(scripts) = &mut self.scripts
            && scripts.enabled
            && !sleeping
        {
            let claim = self.arbiter.claims(f.raw);
            if let Some(pad) = scripts.direct(filtered, base, claim, self.virtual_hold, 0) {
                self.compose(
                    now,
                    super::scripts::Outcome {
                        pad,
                        ..Default::default()
                    },
                );
                return;
            }
            let mut tick = super::scripts::Tick {
                ms,
                input: filtered,
                manual: base,
                ..Default::default()
            };
            if let Ok(sig) = self.port.signals.try_lock()
                && sig.0 == self.epoch
                && sig.1 <= f.raw.at
                && sig.2 >= now
            {
                tick.signals = sig.3;
            }
            if !scripts.request(f.raw.at, tick, self.arbiter.claims(f.raw)) {
                self.revoke(now);
            }
            return;
        }
        self.compose(
            now,
            super::scripts::Outcome {
                pad: base,
                ..Default::default()
            },
        );
    }
    fn compose(&mut self, now: i64, result: super::scripts::Outcome) {
        let f = self.frame;
        if !self.neutral
            || self.in_menu
            || self.editor
            || self.route_epoch == 0
            || self.stalled
            || self.port.epoch.load(Acquire) != self.epoch
            || !self.port.alive()
        {
            self.cancel(now, false);
            return;
        }
        if result.review {
            self.port.reviews.store(self.epoch, Release);
        }
        if result.sound != [0; 16] {
            self.port.play_sound(self.epoch, f.raw.at, result.sound);
        }
        if result.completed != 0 {
            self.port.emit(now, 9, result.completed, self.epoch, 0);
        }
        if result.failed != 0 {
            self.port
                .emit(now, bus::FAILURE, 28, self.epoch, u64::from(result.failed));
        }
        self.virtual_hold = result.virtual_hold;
        let cfg = self.settings;
        let base = cfg.filter(result.pad);
        let composed = self.motion.apply(
            f.raw,
            base,
            &cfg,
            now,
            self.hz,
            self.neutral,
            result.control != 0 || result.virtual_hold,
            self.route.remote(),
            self.ready && self.route_epoch != 0,
            &self.arbiter,
            &self.port,
        );
        self.virtual_hold |= self.motion.virtual_hold();
        self.composed = composed;
        self.history.sample(f, composed, self.hz);
        let output = self.arbiter.sample(
            f.raw,
            composed,
            (self.ready || self.arbiter.armed()) && self.neutral,
            self.virtual_hold,
            now,
            self.delay,
        );
        self.submit(output, now, false);
    }
    fn submit(&mut self, pad: Pad, now: i64, deadline: bool) {
        if self.port.epoch.load(Acquire) != self.epoch || !self.port.alive() {
            self.cancel(now, false);
            return;
        }
        let at = if deadline { now } else { self.frame.raw.at };
        let before = qpc_now();
        let accepted = self.route.send(self.route_epoch, pad, at);
        let live = self.route_epoch != 0 && self.route.live();
        self.port.recordings.input(
            self.frame.raw,
            pad,
            live && accepted,
            deadline,
            before,
            live,
        );
        self.arbiter.submitted(pad, now, accepted);
        self.status.output = if accepted { pad } else { Pad::default() };
        if !accepted && self.route_epoch != 0 {
            self.revoke(now);
        }
    }
    fn publish(&mut self, now: i64) {
        let owner = self.motion.evidence();
        self.port.policy_owner.store(owner.id, Release);
        let proof = self.history.capture(
            self.frame,
            self.composed,
            &self.arbiter,
            self.delay,
            self.virtual_hold,
            owner,
            self.epoch,
        );
        let s = &mut self.status;
        s.at = now;
        s.epoch = self.epoch;
        s.sequence += 1;
        s.now_ms =
            (i128::from(now.saturating_sub(self.origin)) * 1000 / i128::from(self.hz)) as i64;
        s.status = u32::from(self.route_epoch != 0)
            | u32::from(self.route.live()) << 1
            | u32::from(self.arbiter.armed()) << 2
            | u32::from(self.neutral) << 3
            | u32::from(self.in_menu) << 4
            | u32::from(self.editor) << 5
            | u32::from(self.stalled) << 6
            | u32::from(self.ready) << 7
            | u32::from(self.navigation.is_some()) << 8
            | u32::from(self.capture.is_some()) << 9
            | u32::from(self.scripts.as_ref().is_some_and(|s| s.enabled)) << 10
            | u32::from(self.motion.configured()) << 11
            | u32::from(self.motion.virtual_hold()) << 12
            | u32::from(self.port.policy_until.load(Acquire) > now) << 13;
        s.route_epoch = self.route_epoch;
        s.menu = self.menu.mode;
        s.nav_epoch = self.navigation.as_ref().map_or(0, |n| n.generation);
        s.motion = self.motion.owner().unwrap_or_default();
        s.token = self.arbiter.token();
        s.started = self.arbiter.started();
        s.deadline = self.arbiter.deadline().unwrap_or_default();
        s.anchor = self.arbiter.anchor().unwrap_or_default();
        if let Some(r) = self.arbiter.receipt {
            let key = (r.token, r.accepted, r.cancelled);
            if self.receipt != Some(key) {
                s.receipt(r);
                self.receipt = Some(key);
                if r.accepted || r.cancelled {
                    self.port.recordings.receipt(self.epoch, r);
                    self.port.journal.receipt(self.epoch, r);
                }
                self.port
                    .emit(now, bus::RECEIPT, s.outcome, self.epoch, r.token);
                if let Some(f) = &mut self.feedback {
                    if r.accepted && !r.cancelled {
                        f.post(
                            Kind::Released,
                            r.token,
                            self.frame.raw.device_epoch,
                            now,
                            self.hz,
                        );
                    } else if r.cancelled {
                        f.cancel();
                    }
                }
            }
        }
        s.publish_lost = self.port.lost.load(Relaxed);
        s.commands_lost = self.port.overflow.load(Relaxed);
        s.events_lost = self.port.events_lost.load(Relaxed);
        s.accepted = self.arbiter.accepted;
        s.rejected = self.arbiter.rejected;
        s.missed = self.arbiter.missed;
        s.cancelled = self.arbiter.cancelled;
        (s.route_failures, s.max_handoff_us) = self.route.metrics();
        if let Some(f) = &self.feedback {
            (s.cue_count, s.cues_lost) = f.counters();
        }
        if let Some(bridge) = &self.scripts
            && let Ok(mut current) = self.port.scripts.try_lock()
        {
            *current = bridge.status;
        }
        self.port.recordings.trigger(proof);
        self.port.publish(*s, proof);
    }
    fn run(&mut self, rx: Receiver<Envelope>) -> Option<()> {
        self.port
            .emit(self.origin, bus::LIFECYCLE, 1, self.epoch, 0);
        while self.port.alive() {
            let now = qpc_now();
            let epoch = self.port.epoch.load(Acquire);
            if epoch != self.epoch {
                self.epoch = epoch;
                self.cancel(now, false);
            }
            if self.capture.as_ref().is_some_and(|s| !s.active()) {
                self.cancel(now, false);
            }
            let route = self.route.epoch(now, self.hz);
            if self.route_epoch != route {
                let was_attached = self.route_epoch != 0;
                self.route_epoch = route;
                if was_attached {
                    self.revoke(now);
                } else {
                    self.cancel(now, false);
                }
                self.port.emit(
                    now,
                    bus::ROUTE,
                    u32::from(self.route.remote()),
                    self.epoch,
                    route,
                );
            }
            self.reader
                .set_active(route != 0 && (self.route.live() || self.arbiter.armed()));
            let loss = self.reader.overflows.load(Acquire);
            if loss != self.status.input_lost {
                self.status.input_lost = loss;
                self.revoke(now);
                self.stalled = true;
                self.port.emit(now, bus::LOST, 1, self.epoch, loss);
            }
            let fresh = self.port.fresh_until.load(Acquire);
            let ready = fresh > now;
            if ready != self.ready {
                self.ready = ready;
                if ready {
                    self.arbiter.resume_capture();
                } else {
                    if self.motion.evidence().role == crate::motion_v1::PILOT {
                        self.motion.stop();
                    }
                    if fresh < 0 {
                        self.cancel(now, false);
                    } else {
                        self.arbiter.pause_capture(now, self.arbiter.token(), 0);
                    }
                }
            }
            self.update_delay(now);
            if let Some(bridge) = &mut self.scripts {
                match bridge.poll(now, self.hz, self.epoch) {
                    Ok(Some(outcome)) => self.compose(qpc_now(), outcome),
                    Ok(None) => {}
                    Err(()) => {
                        self.revoke(now);
                        self.port.emit(now, bus::FAILURE, 29, self.epoch, 0);
                    }
                }
            }
            for _ in 0..16 {
                match self
                    .deferred
                    .take()
                    .map_or_else(|| self.reader.rx.try_recv(), Ok)
                {
                    Ok(f) if f.loss == loss && self.reader.overflows.load(Acquire) == loss => {
                        if let Some(b) = &mut self.scripts
                            && b.pending.is_some()
                        {
                            if f.raw.connected == 0
                                || f.raw.device_epoch != self.frame.raw.device_epoch
                                || self.arbiter.claims(f.raw) && !self.virtual_hold
                            {
                                b.interrupt();
                            } else {
                                self.deferred = Some(f);
                                break;
                            }
                        }
                        self.sample(f, qpc_now())
                    }
                    Ok(_) => continue,
                    Err(TryRecvError::Empty) => break,
                    Err(TryRecvError::Disconnected) => return None,
                }
            }
            let timestamp = qpc_now();
            if !self.stalled
                && timestamp - self.frame.raw.at >= self.hz / 20
                && (self.frame.raw.connected != 0
                    || self.motion.owner().is_some()
                    || self.arbiter.armed())
            {
                self.revoke(timestamp);
                self.stalled = true;
                self.port.emit(timestamp, bus::LOST, 2, self.epoch, 0);
            }
            for _ in 0..16 {
                let Ok(msg) = rx.try_recv() else {
                    break;
                };
                self.handle(msg, qpc_now());
                if self.arbiter.deadline().is_some_and(|due| due <= qpc_now()) {
                    break;
                }
            }
            let at = qpc_now();
            if self.arbiter.deadline().is_some_and(|due| due <= at) && self.arbiter.advance(at) {
                self.submit(self.arbiter.output(), at, true);
            }
            self.publish(qpc_now());
            let mut until = at + self.hz / 10;
            if let Some(at) = self.scripts.as_ref().and_then(|s| s.pending) {
                until = until.min(at + self.hz / 50);
            }
            if self.ready {
                until = until.min(fresh);
            }
            if !self.stalled && (self.frame.raw.connected != 0 || self.arbiter.armed()) {
                until = until.min(self.frame.raw.at + self.hz / 20);
            }
            if let Some(deadline) = self.arbiter.deadline() {
                until = until.min(deadline);
            }
            if !self.timer.wait(&self.port.wake, qpc_now(), until) {
                return None;
            }
        }
        Some(())
    }
}
impl Drop for Control {
    fn drop(&mut self) {
        self.cancel(qpc_now(), false);
        self.reader.shutdown();
    }
}
