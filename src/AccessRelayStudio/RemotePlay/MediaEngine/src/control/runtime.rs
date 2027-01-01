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
    metrics,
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
        Arc, Mutex,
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
    pub timing: bool,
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
    worker: Mutex<Option<JoinHandle<()>>>,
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
        let (port, rx) = Port::open(setup.shot.generation, setup.timing)?;
        port.scripts_enabled.store(setup.scripts.enabled, Release);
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
            worker: Mutex::new(Some(worker)),
        })
    }
    pub fn close(&self) {
        self.port.shutdown();
        let mut worker = self.worker.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(t) = worker.take() {
            let _ = t.join();
        }
    }
}
impl Drop for Runtime {
    fn drop(&mut self) {
        self.close();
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

// During wireless sleep the primary can disappear completely. A companion,
// a switch-only input or a wired replacement cannot inherit the pilot.
fn neutral_wireless_change(previous: Frame, next: Frame, settings: &Settings) -> bool {
    let neutral = |frame: Frame| {
        let raw = frame.raw;
        (raw.connected == 0 || raw.wireless != 0 && frame.connected & 3 == 1)
            && frame.navigation.buttons & 0x400 == 0
            && !settings.manual(raw.pad, raw.held | raw.taps)
    };
    neutral(previous) && neutral(next)
}

// Carry only the intersection of the two physical reports and the last
// accepted output. A new press or a replacement primary cannot enter here.
fn surviving_primary(previous: Frame, next: Frame, output: Pad, excluded: u32, hz: i64) -> u16 {
    if next.continuing_primary == 0
        || previous.connected & 3 != 3
        || (previous.connected ^ next.connected) != 2
        || next.raw.device_epoch != previous.raw.device_epoch.wrapping_add(1).max(1)
        || next.raw.at <= previous.raw.at
        || next.raw.at - previous.raw.at > hz / 20
        || next.loss != previous.loss
    {
        return 0;
    }
    next.continuing_primary
        & next.raw.pad.buttons
        & previous.navigation.buttons
        & previous.raw.pad.buttons
        & output.buttons
        & !(excluded as u16)
}

fn gated_primary(held: &mut u16, frame: Frame, suppressed: bool) -> Pad {
    if suppressed || frame.connected & 3 != 1 {
        *held = 0;
    }
    *held &= frame.navigation.buttons & frame.raw.pad.buttons;
    Pad { buttons: *held, ..Pad::default() }
}

enum Submission {
    Poll,
    Scheduled,
    Neutral,
}

struct Control {
    port: Arc<Port>,
    epoch: u64,
    origin: i64,
    hz: i64,
    route: Route,
    route_epoch: u64,
    guide_until: i64,
    trial: super::trial::Trial,
    feedback: Option<Feedback>,
    reader: Reader,
    arbiter: Arbiter,
    scripts: Option<super::scripts::Bridge>,
    motion: Movement,
    manual: Manual,
    held_primary: u16,
    capture: Option<Arc<super::practice::Slot>>,
    voice: Option<super::voice::Voice>,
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
    stream_source: u64,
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
        port.destination.begin(route.live());
        let feedback = Feedback::new(cfg.volume, cfg.strength, reader.cues.clone());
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
            guide_until: 0,
            trial: Default::default(),
            feedback,
            reader,
            arbiter,
            scripts,
            motion: Movement::default(),
            manual: Manual::default(),
            held_primary: 0,
            capture: None,
            voice: None,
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
            stream_source: 0,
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
    fn stop_voice(&mut self) {
        if let Some(voice) = self.voice.take() {
            if voice.external
                && let Some(scripts) = &mut self.scripts
            {
                scripts.interrupt();
                self.virtual_hold = false;
            }
            voice.cancel();
        }
    }
    fn reset_physical(&mut self) {
        self.held_primary = 0;
        self.guide_until = 0;
        self.trial.cancel();
        self.stop_voice();
        if let Some(s) = self.capture.take() {
            s.cancel();
        }
        self.deferred = None;
        self.manual.reset();
        if let Some(scripts) = &mut self.scripts {
            scripts.cancel();
        }
        if let Some(nav) = &mut self.navigation {
            nav.reset();
            self.nav_published = 0;
        }
        if let Some(feedback) = &mut self.feedback {
            feedback.cancel();
        }
    }
    fn clear_controls(&mut self) {
        self.reset_physical();
        self.arbiter.arm(false);
        self.motion.stop();
        self.arbiter.reset();
        self.history.reset();
        self.virtual_hold = false;
        self.composed = Pad::default();
        self.neutral = false;
        self.status.output = Pad::default();
    }
    fn cancel(&mut self, now: i64) {
        self.clear_controls();
        if self.route_epoch != 0 {
            self.send_selected(Pad::default(), now, Submission::Neutral);
        }
    }
    fn device_changed(&mut self, next: Frame, now: i64) {
        let held = if next.continuing_primary != 0
            && self.neutral
            && self.route_epoch != 0
            && self.route.live()
            && now - self.frame.raw.at <= self.hz / 20
            && !self.in_menu
            && self.navigation.is_none()
            && !self.editor
            && !self.trial.active()
            && self.capture.is_none()
            && self.voice.is_none()
            && !self.motion.configured()
            && !self.arbiter.armed()
            && !self.virtual_hold
            && !self.scripts.as_ref().is_some_and(|s| s.status.latest.control != 0)
            && !self.port.destination.pending()
            && !self.port.muted.load(Acquire)
            && !self.port.suppressed.load(Acquire)
        {
            let scripted = self
                .scripts
                .as_ref()
                .filter(|s| s.enabled)
                .map_or(0, |s| s.bound);
            surviving_primary(
                self.frame,
                next,
                self.status.output,
                self.settings.sticky | self.settings.reserved | scripted,
                self.hz,
            )
        } else {
            0
        };
        let expected = self.epoch.wrapping_add(1);
        self.port.revoke();
        self.epoch = self.port.epoch.load(Acquire);
        if held == 0 || self.epoch != expected {
            self.cancel(now);
            return;
        }
        // Retire all automation and require a fresh neutral sample. The gated
        // report below drops the companion without a false primary release.
        self.clear_controls();
        self.held_primary = held;
    }
    fn pilot_can_sleep(&self, now: i64) -> bool {
        self.motion.permits_sleep(
            self.route.remote(),
            self.arbiter.armed(),
            self.ready && self.route_epoch != 0,
        ) && self.port.alive()
            && self.port.epoch.load(Acquire) == self.epoch
            && !self.port.destination.pending()
            && !self.port.muted.load(Acquire)
            && !self.port.suppressed.load(Acquire)
            && self.port.fresh_until.load(Acquire) > now
            && self.port.policy_until.load(Acquire) > now
    }
    fn revoke(&mut self, now: i64) {
        self.port.revoke();
        self.epoch = self.port.epoch.load(Acquire);
        self.cancel(now);
    }
    fn clear_stream(&mut self, source: u64) {
        self.stream_source = source;
        self.stream.restart();
        self.delay = Delay::default();
        self.delay.can_adapt = !self.enabled;
        self.stream_at = 0;
        self.next_meter = 0;
        self.status.stream = Default::default();
        self.status.stream.flags = ((source & 1) as u32) << 3;
    }
    fn update_delay(&mut self, now: i64) {
        // Check ownership on every tick, including the 100 ms between polls.
        let source = self.port.overlay.version();
        let controller = self.port.epoch.load(Acquire);
        if source != self.stream_source {
            self.clear_stream(source);
        }
        if !self.port.overlay.current(source, controller) {
            if self.stream_at != 0 || self.next_meter != 0 {
                self.clear_stream(source);
            }
            return;
        }
        if now < self.next_meter {
            return;
        }
        let Some((reading, failure)) = self.port.overlay.snapshot(
            source,
            controller,
            self.feed.as_ref(),
            now,
            self.hz,
        ) else {
            // An empty direct feed marks a decoder reset. A source switch or
            // busy OCR writer must never stall the controller either.
            self.clear_stream(source);
            self.next_meter = now + self.hz / 10;
            return;
        };
        self.next_meter = now + self.hz / 10;
        if let Some(reading) = reading
            && reading.at > self.stream_at
            && self.stream.observe(reading)
        {
            self.stream_at = reading.at;
        }
        let assessment = self.stream.assess(
            self.arbiter.started(),
            now,
            self.arbiter.cfg.uncertainty_ms,
            self.enabled,
            self.adaptive,
            self.saved,
        );
        if !self.port.overlay.current(source, self.port.epoch.load(Acquire)) {
            self.clear_stream(source);
            return;
        }
        self.status.stream = self.stream.describe(assessment, source & 1 != 0, failure);
        self.delay = assessment.delay;
        self.delay.fps = assessment.fps;
        self.delay.can_adapt = assessment.can_adapt;
        self.delay.changing = assessment.changing;
    }
    fn handle(&mut self, msg: Envelope, now: i64) {
        if msg.epoch != self.epoch || msg.epoch != self.port.epoch.load(Acquire) || now < msg.at {
            return;
        }
        let stale = now - msg.at > self.hz / 4
            || self.port.destination.pending()
            || self.port.muted.load(Acquire)
            || self.port.suppressed.load(Acquire);
        if self.capture.is_some()
            && matches!(
                msg.command,
                Command::Arm(true)
                    | Command::StartMotion(_)
                    | Command::Move(_)
                    | Command::Prediction(_)
            )
        {
            return;
        }
        if self.voice.is_some()
            && matches!(
                msg.command,
                Command::Arm(true)
                    | Command::StartMotion(_)
                    | Command::Move(_)
                    | Command::Prediction(_)
            )
        {
            return;
        }
        if self.trial.active()
            && matches!(
                msg.command,
                Command::Arm(true)
                    | Command::Prediction(_)
                    | Command::StartMotion(_)
                    | Command::Guide
            )
        {
            return;
        }
        match msg.command {
            Command::Trial(value) => {
                let available = !stale
                    && !self.trial.active()
                    && self.neutral
                    && !self.stalled
                    && self.navigation.is_none()
                    && !self.editor
                    && !self.in_menu
                    && self.voice.is_none()
                    && self.capture.is_none()
                    && self.guide_until == 0
                    && self.route_epoch != 0
                    && self.route.live()
                    && self
                        .scripts
                        .as_ref()
                        .is_none_or(|s| s.status.latest.control == 0 && s.pending.is_none())
                    && super::trial::Trial::neutral(self.frame.raw, self.settings);
                let bound = self
                    .scripts
                    .as_ref()
                    .filter(|s| s.enabled)
                    .map_or(0, |s| s.bound);
                if available || self.trial.active() {
                    self.cancel(now);
                }
                self.trial.begin(value, now, self.hz, available, bound);
            }
            Command::Voice(key) => {
                let slot = self
                    .port
                    .voice
                    .try_lock()
                    .ok()
                    .and_then(|w| w.upgrade())
                    .filter(|s| s.key == key);
                if let Some(slot) = slot {
                    let bound = self
                        .scripts
                        .as_ref()
                        .filter(|s| s.enabled)
                        .map_or(0, |s| s.bound);
                    if stale
                        || self.capture.is_some()
                        || self.voice.is_some()
                        || self.trial.active()
                        || self.stalled
                        || self.navigation.is_some()
                        || self.editor
                        || self.in_menu
                        || self.frame.raw.connected == 0
                        || self.route_epoch == 0
                        || !self.route.live()
                        || !self.neutral
                        || slot.sequences & !bound != 0
                    {
                        slot.cancel();
                    } else {
                        self.arbiter.arm(false);
                        self.arbiter.reset();
                        self.motion.stop();
                        self.voice = super::voice::Voice::grant(slot, self.hz);
                    }
                }
            }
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
                        || self.voice.is_some()
                        || self.trial.active()
                        || self.stalled
                        || self.navigation.is_some()
                        || self.editor
                        || self.in_menu
                        || self.frame.raw.connected == 0
                        || self.route_epoch == 0
                        || !self.neutral
                        || self.arbiter.armed()
                        || self.motion.configured()
                        || (s.kind == super::practice::TRAINING
                            && self.scripts.as_ref().is_some_and(|s| s.enabled))
                    {
                        s.cancel();
                    } else {
                        self.cancel(now);
                        if s.grant() {
                            self.capture = Some(s);
                        }
                    }
                }
            }
            Command::Arm(true)
                if !stale
                    && self.ready
                    && self.route.live()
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
            Command::Arm(false) => self.cancel(now),
            Command::Gap { token, anchor } if !stale && token == self.arbiter.token() => {
                self.motion.gap();
                self.arbiter.pause_capture(now, token, anchor);
                if self.ready {
                    self.arbiter.resume_capture();
                }
            }
            Command::Menu(mode) if mode <= 2 => self.menu.mode = mode,
            Command::Guide
                if !stale
                    && self.route.remote()
                    && self.route_epoch != 0
                    && !self.stalled
                    && !self.editor
                    && !self.in_menu
                    && self.navigation.is_none()
                    && self.capture.is_none()
                    && self.voice.is_none()
                    && self.guide_until == 0 =>
            {
                self.cancel(now);
                self.guide_until = now + self.hz / 10;
                self.submit(Pad::default(), now, true);
            }
            Command::StartMotion(mode)
                if !stale
                    && self.route.live()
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
                self.cancel(now);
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
                    && t.capture>self.port.preference_at.load(Acquire)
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
            Command::Profile(id) => {
                self.cancel(now);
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
            // Only a live offline pilot may survive the selected adapter sleeping
            // or waking neutral. Keep its virtual trigger and scheduled shot intact.
            // Check the actual controls before any menu or trigger consumption.
            if self.pilot_can_sleep(now) && neutral_wireless_change(self.frame, f, &self.settings) {
                self.reset_physical();
                self.virtual_hold = self.motion.virtual_hold();
            } else if self.frame.raw.at != 0 {
                self.device_changed(f, now);
            } else {
                self.cancel(now);
            }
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
            self.cancel(now);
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
        let suppressed = self.editor
            || capture
            || self.navigation.is_some()
            || self.route_epoch == 0
            || self.port.muted.load(Acquire)
            || self.port.suppressed.load(Acquire);
        let sleeping = f.raw.connected == 0 && self.pilot_can_sleep(now);
        if let Some(s) = &self.capture {
            if suppressed || f.raw.connected == 0 || !s.active() {
                self.cancel(now);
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
        let Some(trial_trigger) = self.trial.sample(&mut filtered, cfg, now, self.hz) else {
            self.cancel(now);
            return;
        };
        if let Some(pad) = self.trial.preparation() {
            if suppressed {
                self.cancel(now);
                return;
            }
            self.submit(pad, now, false);
            return;
        }
        let manual = self.manual.sample(filtered, &cfg, self.hz, suppressed);
        self.neutral = !suppressed && (manual.is_some() || sleeping);
        if !self.neutral {
            self.stop_voice();
            if let Some(scripts) = &mut self.scripts {
                scripts.cancel();
            }
            self.virtual_hold = false;
            self.motion.stop();
            self.arbiter.reset();
            self.composed = gated_primary(&mut self.held_primary, f, suppressed);
            self.submit(self.composed, now, false);
            return;
        }
        self.held_primary = 0;
        if f.raw.connected == 0 || self.voice.as_ref().is_some_and(|v| !v.active()) {
            self.stop_voice();
        }
        let external = trial_trigger | self.voice.as_mut().map_or(0, |v| v.sample(now));
        let base = manual.unwrap_or_default();
        if let Some(scripts) = &mut self.scripts
            && scripts.enabled
            && !sleeping
        {
            let claim = self.arbiter.claims(f.raw);
            if let Some(pad) = scripts.direct(filtered, base, claim, self.virtual_hold, external) {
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
                external,
                flags: if self.trial.active() {
                    super::scripts::CALIBRATING
                } else {
                    0
                },
                ..Default::default()
            };
            if let Ok(sig) = self.port.signals.try_lock() {
                tick.signals = sig.sample(self.epoch, f.raw.at, now);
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
            || self.port.muted.load(Acquire)
            || self.port.suppressed.load(Acquire)
            || self
                .scripts
                .as_ref()
                .is_some_and(|s| s.enabled != self.port.scripts_enabled.load(Acquire))
            || self.port.destination.pending()
            || self.route_epoch == 0
            || self.stalled
            || self.port.epoch.load(Acquire) != self.epoch
            || !self.port.alive()
        {
            self.cancel(now);
            return;
        }
        if let Some(voice) = &mut self.voice {
            if !voice.active() && result.external {
                self.stop_voice();
                return;
            }
            voice.external = result.external;
        }
        if !self.trial.observe(&result, now) {
            self.cancel(now);
            return;
        }
        if result.review {
            self.port.reviews.store(self.epoch, Release);
        }
        if !result.sounds.ids().is_empty() {
            self.port.play_sounds(self.epoch, f.raw.at, &result.sounds);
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
        let mut pad = result.pad;
        if let Some(voice) = &self.voice {
            voice.press(&mut pad, now);
        }
        let base = cfg.filter(pad);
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
        if self.port.epoch.load(Acquire) != self.epoch
            || !self.port.alive()
            || self.port.destination.pending()
        {
            self.cancel(now);
            return;
        }
        let pad = if self.port.muted.load(Acquire) || self.port.suppressed.load(Acquire) {
            Pad::default()
        } else if self.guide_until > now {
            Pad {
                buttons: 0x0400,
                ..Default::default()
            }
        } else {
            pad
        };
        let source = if deadline {
            Submission::Scheduled
        } else {
            Submission::Poll
        };
        let accepted = self.send_selected(pad, now, source);
        self.arbiter.submitted(pad, now, accepted);
        self.status.output = if accepted { pad } else { Pad::default() };
        if !accepted && self.route_epoch != 0 {
            self.revoke(now);
        }
    }
    fn send_selected(&mut self, pad: Pad, now: i64, source: Submission) -> bool {
        let deadline = !matches!(source, Submission::Poll);
        let record = !matches!(source, Submission::Neutral);
        let at = if deadline { now } else { self.frame.raw.at };
        let steps = self.port.steps.as_deref();
        // Ordinary reports already timestamp the recording tap. A safety
        // neutral bypasses that tap and needs no clock reads without timing.
        let before = if record || steps.is_some() {
            qpc_now()
        } else {
            0
        };
        let accepted = self.route.send(self.route_epoch, pad, at);
        let timed = steps.map(|s| (s, qpc_now()));
        let live = self.route_epoch != 0 && self.route.live() && !self.port.muted.load(Acquire);
        if record {
            self.port.recordings.input(
                self.frame.raw,
                pad,
                live && accepted,
                deadline,
                before,
                live,
            );
        }
        if let Some((steps, completed)) = timed {
            steps.offer(
                self.epoch,
                at,
                now,
                before,
                completed,
                metrics::flags(deadline, live, accepted) | if record { 0 } else { metrics::NEUTRAL },
            );
        }
        accepted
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
            | u32::from(self.route.live() && !self.port.muted.load(Acquire)) << 1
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
            | u32::from(self.port.policy_until.load(Acquire) > now) << 13
            | u32::from(self.arbiter.cancelled_hold()) << 14
            | u32::from(self.arbiter.held_since() != 0) << 15;
        s.route_epoch = self.route_epoch;
        s.trial_key = self.trial.key;
        s.trial_phase = self.trial.phase;
        s.trial_started = self.trial.started;
        s.trial_ended = self.trial.ended;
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
            let editor = self.port.suppressed.load(Acquire);
            let scripts = self.port.scripts_enabled.load(Acquire);
            if epoch != self.epoch
                || self.editor != editor
                || self.scripts.as_ref().is_some_and(|s| s.enabled != scripts)
            {
                self.epoch = epoch;
                if self.editor != editor {
                    self.editor = editor;
                    self.reader.suppress(editor);
                    self.menu.reset();
                }
                if let Some(bridge) = &mut self.scripts {
                    bridge.enabled = scripts;
                }
                self.cancel(now);
            }
            if self.voice.as_ref().is_some_and(|v| !v.active()) {
                self.stop_voice();
            }
            if self.capture.as_ref().is_some_and(|s| !s.active()) {
                self.cancel(now);
            }
            if self.port.destination.pending() {
                self.cancel(now);
                if !self.port.destination.swap(&mut self.route) {
                    continue;
                }
                self.route_epoch = 0;
                self.revoke(now);
            }
            if self.guide_until != 0 && self.guide_until <= now {
                self.guide_until = 0;
                self.submit(Pad::default(), now, true);
                self.neutral = false;
            }
            let route = self.route.epoch(now, self.hz);
            if self.route_epoch != route {
                let was_attached = self.route_epoch != 0;
                self.route_epoch = route;
                if was_attached {
                    self.revoke(now);
                } else {
                    self.cancel(now);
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
                        self.cancel(now);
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
            if let Some(pad) = self.trial.advance(at, self.hz) {
                self.submit(pad, at, true);
            }
            if self.arbiter.deadline().is_some_and(|due| due <= at) && self.arbiter.advance(at) {
                self.submit(self.arbiter.output(), at, true);
            }
            self.publish(qpc_now());
            let mut until = at + self.hz / 10;
            if let Some(due) = self.trial.deadline() {
                until = until.min(due);
            }
            if self.guide_until != 0 {
                until = until.min(self.guide_until);
            }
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
        self.cancel(qpc_now());
        self.reader.shutdown();
    }
}

#[cfg(test)]
mod copilot_cases {
    use super::*;
    use crate::control::input::Sample;

    #[test]
    fn surviving_primary_is_a_shrinking_set_until_total_release() {
        let primary = Pad { buttons: 0x1000, ..Default::default() };
        let merged = Pad { buttons: 0x3000, rx: 21000, ..Default::default() };
        let previous = Frame {
            connected: 3,
            navigation: primary,
            raw: Sample {
                at: 10,
                device_epoch: 1,
                pad: merged,
                connected: 1,
                ..Default::default()
            },
            ..Default::default()
        };
        // A new primary B press coincides with the companion dropping B.
        // Only the continuing A hold may pass through the release gate.
        let current = Pad { buttons: 0x3000, ..Default::default() };
        let next = Frame {
            connected: 1,
            continuing_primary: current.buttons,
            navigation: current,
            raw: Sample { at: 14, device_epoch: 2, pad: current, ..previous.raw },
            ..Default::default()
        };
        let mut held = surviving_primary(previous, next, merged, 0, 1000);
        let mut gate = Manual::default();
        let cfg = Settings::default();
        assert!(gate.sample(next.raw, &cfg, 1000, false).is_none());
        assert_eq!(gated_primary(&mut held, next, false), primary);
        let mut released = next;
        released.navigation.buttons = 0x2000;
        released.raw.pad = released.navigation;
        released.raw.at = 18;
        assert!(gate.sample(released.raw, &cfg, 1000, false).is_none());
        assert!(gated_primary(&mut held, released, false).neutral());
        assert!(gated_primary(&mut held, next, false).neutral());
        let neutral = Sample { at: 22, pad: Pad::default(), ..next.raw };
        assert_eq!(gate.sample(neutral, &cfg, 1000, false), Some(Pad::default()));
        let fresh = Sample { at: 26, pad: primary, ..neutral };
        assert_eq!(gate.sample(fresh, &cfg, 1000, false), Some(primary));

        assert_eq!(surviving_primary(previous, next, Pad::default(), 0, 1000), 0);
        assert_eq!(surviving_primary(previous, next, merged, 0x1000, 1000), 0);
        for invalid in [
            Frame { continuing_primary: 0, ..next },
            Frame { connected: 5, ..next },
            Frame { loss: 1, ..next },
            Frame { raw: Sample { device_epoch: 3, ..next.raw }, ..next },
            Frame { raw: Sample { at: 61, ..next.raw }, ..next },
        ] {
            assert_eq!(surviving_primary(previous, invalid, merged, 0, 1000), 0);
        }
        for (frame, suppressed) in [(next, true), (previous, false), (Frame::default(), false)] {
            let mut hold = primary.buttons;
            assert!(gated_primary(&mut hold, frame, suppressed).neutral());
            assert_eq!(hold, 0);
        }
    }
}

#[cfg(test)]
mod wireless_cases {
    use super::*;
    use crate::control::input::{MotionMode, Sample};

    #[test]
    fn only_the_active_wireless_pilot_keeps_ownership_on_a_neutral_wake() {
        let cfg = Settings::default();
        let asleep = Frame::default();
        let awake = Frame {
            raw: Sample {
                connected: 1,
                wireless: 1,
                ..Default::default()
            },
            connected: 1,
            ..Default::default()
        };
        let mut pilot = Movement::default();
        pilot.start(MotionMode::Offline { wireless_remote: true }, 10);
        assert!(pilot.permits_sleep(true, true, true));
        assert!(!pilot.permits_sleep(false, true, true));
        assert!(!pilot.permits_sleep(true, false, true));
        assert!(!pilot.permits_sleep(true, true, false));
        assert!(neutral_wireless_change(awake, asleep, &cfg));
        assert!(neutral_wireless_change(asleep, awake, &cfg));

        let mut other = awake;
        other.raw.wireless = 0;
        assert!(!neutral_wireless_change(asleep, other, &cfg));
        other.connected = 4;
        assert!(!neutral_wireless_change(asleep, other, &cfg));
        other = awake;
        other.connected |= 2;
        assert!(!neutral_wireless_change(asleep, other, &cfg));
        pilot.stop();
        assert!(!pilot.permits_sleep(true, true, true));
    }

    #[test]
    fn physical_takeover_is_checked_before_trigger_and_menu_consumption() {
        let settings = Settings {
            reserved: 0x1000,
            ..Default::default()
        };
        let mut frame = Frame::default();
        frame.connected = 1;
        frame.raw.connected = 1;
        frame.raw.wireless = 1;
        for pad in [
            Pad { buttons: 0x1000, ..Default::default() },
            Pad { lt: 26, ..Default::default() },
            Pad { ry: -5001, ..Default::default() },
        ] {
            frame.raw.pad = pad;
            assert!(!neutral_wireless_change(Frame::default(), frame, &settings));
        }
        frame.raw.pad = Pad::default();
        frame.raw.taps = 1;
        assert!(!neutral_wireless_change(Frame::default(), frame, &settings));
        frame.raw.taps = 0;
        frame.navigation.buttons = 0x400;
        assert!(!neutral_wireless_change(Frame::default(), frame, &settings));
    }
}
