//! Owned, bounded snapshots for Studio and a separate input view for native observers.
//! A busy consumer cannot hold up the controller worker.
use super::{
    Pad,
    devices::Frame,
    input::{Intent, MotionMode, Sample},
    scheduler::{Arbiter, Delay, Prediction, Receipt, Tune},
};
use crate::{
    live_v3::{self as live, Context, MAX_POLLS, Poll},
    platform::Handle,
};
use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering::*},
        mpsc::{self, Receiver, SyncSender},
    },
};

#[derive(Clone, Copy)]
pub(crate) enum Command {
    Arm(bool),
    Menu(u32),
    Guide,
    Trial(u64),
    StopMotion,
    StartMotion(MotionMode),
    Move(Intent),
    Prediction(Prediction),
    Tune(u64, Tune),
    Manual(u64),
    Voice(u64),
    PreviewCue,
    Profile(u64),
    Gap { token: u64, anchor: i64 },
}
#[derive(Clone, Copy)]
pub(crate) struct Envelope {
    pub epoch: u64,
    pub at: i64,
    pub command: Command,
}
#[repr(C)]
#[derive(Default, Clone, Copy)]
pub(crate) struct Snapshot {
    pub generation: u64,
    pub epoch: u64,
    pub sequence: u64,
    pub at: i64,
    pub physical: Sample,
    pub output: Pad,
    pub status: u32,
    pub connected: u32,
    pub menu: u32,
    pub route_epoch: u64,
    pub motion: u64,
    pub token: u64,
    pub started: i64,
    pub deadline: i64,
    pub anchor: i64,
    pub scheduled: i64,
    pub actual: i64,
    pub receipt: u64,
    pub outcome: u32,
    pub reserved: u32,
    pub input_lost: u64,
    pub publish_lost: u64,
    pub commands_lost: u64,
    pub events_lost: u64,
    pub accepted: u64,
    pub rejected: u64,
    pub cancelled: u64,
    pub missed: u64,
    pub route_failures: u64,
    pub max_handoff_us: u64,
    pub cue_count: u64,
    pub cues_lost: u64,
    pub poll_mean_ms: f64,
    pub poll_p95_ms: f64,
    pub poll_p99_ms: f64,
    pub nav_epoch: u64,
    pub now_ms: i64,
    pub paddle_pulses: u64,
    pub last_paddles: u32,
    pub visible: u32,
    pub receipt_press: i64,
    pub receipt_start: i64,
    pub actual_start: i64,
    pub completed: i64,
    pub target: i64,
    pub duration_ms: f64,
    pub fraction: f64,
    pub correction_ms: f64,
    pub tempo_ms: f64,
    pub recovery_ms: f64,
    pub adjustment_ms: f64,
    pub end_ms: f64,
    pub drift: f64,
    pub jitter: f64,
    pub tempo_jitter: f64,
    pub context: f64,
    pub curve: u32,
    pub more: u32,
    pub releases: u64,
    pub trial_key: u32,
    pub trial_phase: u32,
    pub trial_started: i64,
    pub trial_ended: i64,
    pub stream: crate::stream::Summary,
}
impl Snapshot {
    pub fn receipt(&mut self, r: Receipt) {
        self.scheduled = r.scheduled;
        self.actual = r.actual;
        self.receipt = r.token;
        self.receipt_press = r.press;
        self.receipt_start = r.start;
        self.actual_start = r.actual_start;
        self.completed = r.completed;
        self.target = r.target;
        self.duration_ms = r.duration_ms;
        self.fraction = r.fraction;
        self.correction_ms = r.correction_ms;
        self.tempo_ms = r.tempo_ms;
        self.recovery_ms = r.recovery_ms;
        self.adjustment_ms = r.adjustment_ms;
        self.end_ms = r.end_ms;
        self.drift = r.applied.drift;
        self.jitter = r.applied.timing;
        self.tempo_jitter = r.applied.tempo;
        self.context = r.applied.load;
        self.curve = r.curve;
        self.more =
            u32::from(r.gap) | (u32::from(r.applied.outlier) << 1) | (u32::from(r.changing) << 2);
        if r.accepted && !r.cancelled {
            self.releases = self.releases.saturating_add(1);
        }
        self.outcome = u32::from(r.accepted)
            | u32::from(r.cancelled) << 1
            | u32::from(r.backup) << 2
            | u32::from(r.eligible) << 3;
    }
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub(crate) struct Event {
    pub sequence: u64,
    pub at: i64,
    pub kind: u32,
    pub value: u32,
    pub epoch: u64,
    pub id: u64,
}
pub const NAV: u32 = 1;
pub const MENU: u32 = 2;
pub const RECEIPT: u32 = 3;
pub const DEVICE: u32 = 4;
pub const ROUTE: u32 = 5;
pub const LOST: u32 = 6;
pub const FAILURE: u32 = 7;
pub const LIFECYCLE: u32 = 8;
pub struct Evidence {
    pub context: Context,
    pub history: Vec<Poll>,
    pub movement: crate::motion_v1::Owner,
    pub receipt: Option<Receipt>,
    pub timing: f64,
    pub tempo: f64,
    pub epoch: u64,
}
impl Default for Evidence {
    fn default() -> Self {
        Self {
            context: Context::default(),
            history: Vec::with_capacity(MAX_POLLS),
            movement: Default::default(),
            receipt: None,
            timing: 0.,
            tempo: 0.,
            epoch: 0,
        }
    }
}
impl Evidence {
    pub fn update(&mut self, other: &Self) {
        self.context = other.context;
        self.movement = other.movement;
        self.receipt = other.receipt;
        self.timing = other.timing;
        self.tempo = other.tempo;
        self.epoch = other.epoch;
        self.history.clone_from(&other.history);
    }
}
pub struct History {
    recent: VecDeque<Poll>,
    frozen: Evidence,
}
impl Default for History {
    fn default() -> Self {
        Self {
            recent: VecDeque::with_capacity(MAX_POLLS),
            frozen: Evidence::default(),
        }
    }
}
impl History {
    pub fn reset(&mut self) {
        self.recent.clear();
        self.frozen.history.clear();
        self.frozen.context = Context::default();
    }
    pub fn sample(&mut self, f: Frame, composed: Pad, hz: i64) {
        let at = f.raw.at;
        while self.recent.front().is_some_and(|p| p.at < at - hz / 2)
            || self.recent.len() >= MAX_POLLS
        {
            self.recent.pop_front();
        }
        if f.raw.connected != 0 && self.recent.back().is_none_or(|p| p.at < at) {
            self.recent.push_back(Poll {
                at,
                x: composed.lx,
                y: composed.ly,
                lt: composed.lt,
                rt: composed.rt,
                reserved: 0,
            });
        }
    }
    pub fn capture(
        &mut self,
        frame: Frame,
        composed: Pad,
        arbiter: &Arbiter,
        delay: Delay,
        virtual_hold: bool,
        motion: crate::motion_v1::Owner,
        epoch: u64,
    ) -> &Evidence {
        let h = &mut self.frozen;
        let s = frame.raw;
        let p = s.pad;
        let previous = h.context;
        let press = match arbiter.started() {
            0 => arbiter.held_since(),
            v => v,
        };
        let mut c = Context {
            input: s.at,
            buttons: p.buttons,
            lt: p.lt,
            rt: p.rt,
            lx: p.lx,
            ly: p.ly,
            rx: p.rx,
            ry: p.ry,
            paddles: u32::from(s.held),
            token: arbiter.token() as i64,
            started: arbiter.started(),
            held_since: arbiter.held_since(),
            anchor: arbiter.stroke_anchor(),
            trigger_at: press,
            assigned: if arbiter.cfg.assigned() {
                arbiter.cfg.trigger
            } else {
                0
            },
            minimum_lead_ms: arbiter.lead(),
            adjustment_ms: arbiter.adjustment(),
            uncertainty_ms: delay.extra_uncertainty_ms,
            flags: live::HAS_LEAD
                | u32::from(s.connected != 0) * live::CONNECTED
                | u32::from(arbiter.armed()) * live::ARMED
                | u32::from(virtual_hold) * live::VIRTUAL,
            ..Default::default()
        };
        if press != previous.trigger_at {
            h.history.clear();
            if press > 0 {
                h.history
                    .extend(self.recent.iter().filter(|x| x.at <= press).copied());
                c.trigger_raw_lx = p.lx;
                c.trigger_raw_ly = p.ly;
                c.trigger_lx = composed.lx;
                c.trigger_ly = composed.ly;
            }
        } else {
            c.trigger_lx = previous.trigger_lx;
            c.trigger_ly = previous.trigger_ly;
            c.trigger_raw_lx = previous.trigger_raw_lx;
            c.trigger_raw_ly = previous.trigger_raw_ly;
        }
        h.context = c;
        h.movement = motion;
        h.receipt = arbiter.receipt;
        h.timing = arbiter.cfg.correction_ms;
        h.tempo = arbiter.cfg.tempo_ms;
        h.epoch = epoch;
        h
    }
}

// A single pose can yield signals from providers with different observation
// times. Expire each slot independently before copying into the script ABI.
#[derive(Default)]
pub(crate) struct SignalFrame {
    epoch: u64,
    populated: u32,
    slots: [(i64, i64, f64); 32],
}
impl SignalFrame {
    pub fn new(epoch: u64) -> Self {
        Self {
            epoch,
            ..Default::default()
        }
    }
    pub fn set(&mut self, slot: usize, at: i64, until: i64, value: f64) {
        if let Some(entry) = self.slots.get_mut(slot)
            && at > 0
            && until >= at
            && value.is_finite()
        {
            *entry = (at, until, value);
            self.populated |= 1 << slot;
        }
    }
    pub fn sample(&self, epoch: u64, input_at: i64, now: i64) -> super::scripts::Inputs {
        let mut out = super::scripts::Inputs::default();
        if epoch == self.epoch && epoch != 0 {
            let mut slots = self.populated;
            while slots != 0 {
                let i = slots.trailing_zeros() as usize;
                slots &= slots - 1;
                let (at, until, value) = self.slots[i];
                if at <= input_at && at <= now && now <= until {
                    out.values[i] = value;
                }
            }
        }
        out
    }
}

pub(crate) struct Port {
    pub generation: u64,
    pub wake: Arc<Handle>,
    pub destination: super::route::Exchange,
    pub muted: AtomicBool,
    pub suppressed: AtomicBool,
    pub scripts_enabled: AtomicBool,
    pub stop: AtomicBool,
    pub finished: AtomicBool,
    pub epoch: AtomicU64,
    pub fresh_until: AtomicI64,
    pub policy_until: AtomicI64,
    pub preference_at: AtomicI64,
    pub overlay: crate::stream::Overlay,
    pub policy_roles: AtomicU64,
    pub policy_owner: AtomicU64,
    pub actions: Mutex<Option<super::scripts::actions::Actions>>,
    pub policy_result: Mutex<Option<crate::motion_v1::Decision>>,
    pub overflow: AtomicU64,
    pub lost: AtomicU64,
    pub events_lost: AtomicU64,
    sequence: AtomicU64,
    pub reviews: AtomicU64,
    pub journal: crate::journal::Journal,
    pub practice: Mutex<std::sync::Weak<super::practice::Slot>>,
    pub recordings: crate::recording::Taps,
    pub(super) steps: Option<Box<super::metrics::Steps>>,
    pub scripts: Mutex<super::scripts::Telemetry>,
    pub signals: Mutex<SignalFrame>,
    pub voice: Mutex<std::sync::Weak<super::voice::Slot>>,
    ticket: AtomicU64,
    decision: AtomicU64,
    ack: Handle,
    tx: SyncSender<Envelope>,
    pub latest: Mutex<Snapshot>,
    pub events: Mutex<VecDeque<Event>>,
    pub evidence: Mutex<Evidence>,
}
impl Port {
    #[cfg(test)]
    pub fn create(generation: u64) -> Option<(Arc<Self>, Receiver<Envelope>)> {
        Self::open(generation, false)
    }
    pub(super) fn open(generation: u64, timing: bool) -> Option<(Arc<Self>, Receiver<Envelope>)> {
        let (tx, rx) = mpsc::sync_channel(64);
        Some((
            Arc::new(Self {
                generation,
                wake: Arc::new(Handle::event(false)?),
                destination: super::route::Exchange::new()?,
                muted: AtomicBool::new(false),
                suppressed: AtomicBool::new(false),
                scripts_enabled: AtomicBool::new(false),
                stop: AtomicBool::new(false),
                finished: AtomicBool::new(false),
                epoch: AtomicU64::new(1),
                fresh_until: AtomicI64::new(0),
                policy_until: AtomicI64::new(0),
                preference_at: AtomicI64::new(0),
                overlay: Default::default(),
                policy_roles: AtomicU64::new(0),
                policy_owner: AtomicU64::new(0),
                actions: Default::default(),
                policy_result: Default::default(),
                overflow: AtomicU64::new(0),
                lost: AtomicU64::new(0),
                events_lost: AtomicU64::new(0),
                sequence: AtomicU64::new(0),
                reviews: AtomicU64::new(0),
                journal: Default::default(),
                practice: Default::default(),
                recordings: Default::default(),
                steps: timing.then(Box::default),
                scripts: Default::default(),
                signals: Default::default(),
                voice: Default::default(),
                ticket: AtomicU64::new(1),
                decision: AtomicU64::new(0),
                ack: Handle::event(false)?,
                tx,
                latest: Mutex::new(Snapshot {
                    generation,
                    ..Default::default()
                }),
                events: Mutex::new(VecDeque::with_capacity(128)),
                evidence: Mutex::new(Evidence::default()),
            }),
            rx,
        ))
    }
    pub fn alive(&self) -> bool {
        !self.stop.load(Acquire) && !self.finished.load(Acquire)
    }
    pub fn revoke(&self) {
        self.epoch.fetch_add(1, AcqRel);
        self.wake.signal();
    }
    // Safety state is level-triggered. A full queue or another epoch change
    // during a route exchange must never lose Stop All or editor suppression.
    pub fn set_scripts(&self, enabled: bool) {
        self.scripts_enabled.store(enabled, Release);
        self.revoke();
    }
    pub fn shutdown(&self) {
        self.stop.store(true, Release);
        self.revoke();
    }
    pub fn send(&self, epoch: u64, at: i64, command: Command) -> bool {
        if !self.alive() || self.epoch.load(Acquire) != epoch {
            return false;
        }
        let ok = self.tx.try_send(Envelope { epoch, at, command }).is_ok();
        if !ok {
            self.overflow.fetch_add(1, Relaxed);
            self.revoke();
        }
        self.wake.signal();
        ok
    }
    /// The OCR worker owns a single outstanding request. A timed-out request is
    /// withdrawn by ticket before the controller can claim it. Only the worker waits.
    pub fn tune(&self, epoch: u64, at: i64, value: Tune) -> bool {
        let id = self.ticket.fetch_add(1, Relaxed) << 2;
        if id == 0
            || self
                .decision
                .compare_exchange(0, id, AcqRel, Acquire)
                .is_err()
        {
            return false;
        }
        if !self.send(epoch, at, Command::Tune(id, value)) {
            let _ = self.decision.compare_exchange(id, 0, AcqRel, Acquire);
            return false;
        }
        let start = std::time::Instant::now();
        loop {
            let state = self.decision.load(Acquire);
            if state >> 2 != id >> 2 {
                return false;
            }
            if state & 2 != 0 {
                self.decision.store(0, Release);
                return state == (id | 2);
            }
            if start.elapsed().as_millis() >= 250
                || !self.alive()
                || self.epoch.load(Acquire) != epoch
            {
                if self
                    .decision
                    .compare_exchange(id, 0, AcqRel, Acquire)
                    .is_ok()
                {
                    return false;
                }
            }
            self.ack.wait(10);
        }
    }
    /// The CAS is the linearization point. If the worker withdrew the request nothing
    /// changes. Only the controller may act on a successful positive decision.
    pub fn decide(&self, id: u64, accepted: bool) -> bool {
        let value = if accepted { id | 2 } else { id | 3 };
        if self
            .decision
            .compare_exchange(id, value, AcqRel, Acquire)
            .is_err()
        {
            return false;
        }
        self.ack.signal();
        accepted
    }
    pub fn play_sounds(self: &Arc<Self>, epoch: u64, at: i64, sounds: &super::scripts::Sounds) {
        let accepted = crate::speech::board::play_scripts(self, epoch, at, sounds.ids());
        let dropped = u64::from(sounds.dropped) + (sounds.ids().len() - accepted) as u64;
        if dropped != 0 {
            self.events_lost.fetch_add(dropped, Relaxed);
        }
    }
    pub fn publish(&self, s: Snapshot, e: &Evidence) {
        if let Ok(mut lock) = self.evidence.try_lock() {
            lock.update(e);
        } else {
            self.lost.fetch_add(1, Relaxed);
        }
        if let Ok(mut lock) = self.latest.try_lock() {
            *lock = s;
        } else {
            self.lost.fetch_add(1, Relaxed);
        }
    }
    pub fn emit(&self, at: i64, kind: u32, value: u32, epoch: u64, id: u64) {
        if let Ok(mut ring) = self.events.try_lock() {
            if ring.len() == 128 {
                ring.pop_front();
                self.events_lost.fetch_add(1, Relaxed);
            }
            let sequence = self.sequence.fetch_add(1, Relaxed) + 1;
            ring.push_back(Event {
                sequence,
                at,
                kind,
                value,
                epoch,
                id,
            });
        } else {
            self.events_lost.fetch_add(1, Relaxed);
        }
    }
}

#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn pose_signals_expire_by_slot_and_epoch() {
        let mut frame = SignalFrame::new(7);
        frame.set(0, 100, 420, 1.);
        frame.set(31, 250, 570, -1.);
        let both = frame.sample(7, 300, 300);
        assert_eq!((both.values[0], both.values[31]), (1., -1.));
        assert_eq!(frame.sample(7, 200, 300).values[31], 0.);
        let recent = frame.sample(7, 430, 430);
        assert_eq!((recent.values[0], recent.values[31]), (0., -1.));
        assert_eq!(frame.sample(8, 300, 300).values, [0.; 32]);
        assert_eq!(frame.sample(7, 580, 580).values, [0.; 32]);
    }
    #[test]
    fn revoke_still_wakes_when_the_command_queue_is_full() {
        let (port, rx) = Port::create(4).unwrap();
        for _ in 0..64 {
            assert!(port.send(1, 1000, Command::Arm(true)));
        }
        assert!(!port.send(1, 1001, Command::Arm(true)));
        assert_ne!(port.epoch.load(Acquire), 1);
        assert!(rx.try_iter().all(|c| c.epoch != port.epoch.load(Acquire)));
        assert!(!port.send(1, 1002, Command::Arm(true)));
    }
    #[test]
    fn stop_all_survives_full_queue_and_route_exchange() {
        let (port, rx) = Port::create(4).unwrap();
        port.set_scripts(true);
        let before = port.epoch.load(Acquire);
        for _ in 0..64 {
            assert!(port.send(before, 1000, Command::Arm(true)));
        }
        port.muted.store(true, Release);
        port.revoke();
        port.set_scripts(false);
        port.revoke();
        assert!(!port.scripts_enabled.load(Acquire));
        assert!(
            rx.try_iter()
                .all(|message| message.epoch != port.epoch.load(Acquire))
        );
    }
    #[test]
    fn busy_snapshot_reader_does_not_block_output() {
        let (port, _rx) = Port::create(7).unwrap();
        let _reader = port.latest.lock().unwrap();
        port.publish(Snapshot::default(), &Evidence::default());
        assert_eq!(port.lost.load(Relaxed), 1);
    }
    #[test]
    fn fixed_event_history_is_ordered() {
        let (port, _rx) = Port::create(7).unwrap();
        for i in 1..=300 {
            port.emit(i, NAV, 0, 1, i as u64);
        }
        let q = port.events.lock().unwrap();
        assert_eq!(q.len(), 128);
        assert_eq!(q.front().unwrap().id, 173);
        assert_eq!(q.back().unwrap().id, 300);
        assert_eq!(port.events_lost.load(Relaxed), 172);
    }
}
