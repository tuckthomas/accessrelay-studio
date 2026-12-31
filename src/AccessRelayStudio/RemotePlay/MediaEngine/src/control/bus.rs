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
    Suppress(bool),
    Menu(u32),
    StopMotion,
    StartMotion(MotionMode),
    Move(Intent),
    Prediction(Prediction),
    Tune(u64, Tune),
    Scripts(bool),
    Manual(u64),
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
}
impl Snapshot {
    pub fn receipt(&mut self, r: Receipt) {
        self.scheduled = r.scheduled;
        self.actual = r.actual;
        self.receipt = r.token;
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

pub(crate) struct Port {
    pub generation: u64,
    pub wake: Arc<Handle>,
    pub stop: AtomicBool,
    pub finished: AtomicBool,
    pub epoch: AtomicU64,
    pub fresh_until: AtomicI64,
    pub policy_until: AtomicI64,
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
    pub scripts: Mutex<super::scripts::Telemetry>,
    pub signals: Mutex<(u64, i64, i64, super::scripts::Inputs)>,
    pub sounds: Mutex<VecDeque<(u64, i64, [u8; 16])>>,
    ticket: AtomicU64,
    decision: AtomicU64,
    ack: Handle,
    tx: SyncSender<Envelope>,
    pub latest: Mutex<Snapshot>,
    pub events: Mutex<VecDeque<Event>>,
    pub evidence: Mutex<Evidence>,
}
impl Port {
    pub fn create(generation: u64) -> Option<(Arc<Self>, Receiver<Envelope>)> {
        let (tx, rx) = mpsc::sync_channel(64);
        Some((
            Arc::new(Self {
                generation,
                wake: Arc::new(Handle::event(false)?),
                stop: AtomicBool::new(false),
                finished: AtomicBool::new(false),
                epoch: AtomicU64::new(1),
                fresh_until: AtomicI64::new(0),
                policy_until: AtomicI64::new(0),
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
                scripts: Default::default(),
                signals: Default::default(),
                sounds: Mutex::new(VecDeque::with_capacity(16)),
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
    pub fn play_sound(&self, epoch: u64, at: i64, id: [u8; 16]) {
        if let Ok(mut q) = self.sounds.try_lock()
            && q.len() < 16
        {
            q.push_back((epoch, at, id));
        } else {
            self.events_lost.fetch_add(1, Relaxed);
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
