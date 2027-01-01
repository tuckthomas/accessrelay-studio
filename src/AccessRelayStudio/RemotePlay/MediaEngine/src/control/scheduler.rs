//! Deterministic arbiter. A deadline is another input to the poll owner, never another writer.
use super::variation::{Applied, Motion};
use super::{CONTROLS, Pad, elapsed_ms, input::Sample, ms_ticks};

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct Config {
    pub generation: u64,
    pub frequency: i64,
    // 0 = button, 1 = stick; a zero stick mask uses physical right-down.
    pub kind: u32,
    pub trigger: u32,
    pub curve: u32,
    pub tap: u32,
    pub threshold: i32,
    pub direction: u32,
    /// 1 = require every selected paddle, 2 = virtual source only, 4 = allow virtual input,
    /// 8 = sampled variation, 16 = keyed timing settings.
    pub trigger_flags: u32,
    pub confidence: f64,
    pub uncertainty_ms: f64,
    pub age_ms: f64,
    pub max_late_ms: f64,
    pub max_attempt_ms: f64,
    pub video_ms: f64,
    pub input_ms: f64,
    pub correction_ms: f64,
    pub tempo_ms: f64,
    pub hold_ms: f64,
    pub duration_ms: f64,
    pub anchor: f64,
    pub end_ms: f64,
}
impl Default for Config {
    fn default() -> Self {
        Self {
            generation: 1,
            frequency: 10_000_000,
            kind: 0,
            trigger: 0x4000,
            curve: 0,
            tap: 0,
            threshold: 16000,
            direction: 0,
            trigger_flags: 0,
            confidence: 0.9,
            uncertainty_ms: 5.0,
            age_ms: 80.0,
            max_late_ms: 5.0,
            max_attempt_ms: 5000.0,
            video_ms: 0.0,
            input_ms: 0.0,
            correction_ms: 0.0,
            tempo_ms: 0.0,
            hold_ms: 0.0,
            duration_ms: 80.0,
            anchor: 0.5,
            end_ms: 48.0,
        }
    }
}
impl Config {
    pub fn valid(&self) -> bool {
        self.generation != 0
            && (1000..=1_000_000_000).contains(&self.frequency)
            && self.kind <= 1
            && self.curve <= 4
            && self.tap <= 1
            && self.direction <= 8
            && self.trigger_flags & !31 == 0
            && (self.trigger_flags & 1 == 0
                || self.trigger != 0 && self.trigger & !super::PADDLES == 0)
            && self.trigger & !CONTROLS == 0
            && (self.direction == 0 || self.trigger == 0)
            && (self.kind != 0 || self.trigger.count_ones() == 1 && self.trigger <= 0x8000)
            && (self.tap == 0 || self.assigned() || self.kind == 0)
            && (4000..=30000).contains(&self.threshold)
            && (0.0..=1.0).contains(&self.confidence)
            && (0.0..=1000.0).contains(&self.uncertainty_ms)
            && (1.0..=1000.0).contains(&self.age_ms)
            && (0.0..=100.0).contains(&self.max_late_ms)
            && (1.0..=10000.0).contains(&self.max_attempt_ms)
            && (0.0..=1000.0).contains(&self.video_ms)
            && (0.0..=1000.0).contains(&self.input_ms)
            && self.correction_ms.is_finite()
            && self.correction_ms.abs() * self.frequency as f64 / 1000. < i64::MAX as f64
            && (self.trigger_flags & 16 != 0 || (-1000.0..=1000.0).contains(&self.correction_ms))
            && (-200.0..=200.0).contains(&self.tempo_ms)
            && (0.0..=500.0).contains(&self.hold_ms)
            && (8.0..=500.0).contains(&self.duration_ms)
            && (0.0..=1.0).contains(&self.anchor)
            && (0.0..=500.0).contains(&self.end_ms)
    }
    pub fn assigned(&self) -> bool {
        self.kind == 1 && (self.trigger != 0 || self.direction != 0 || self.trigger_flags & 6 != 0)
    }
    fn axis(&self, p: Pad) -> i32 {
        let [lx, ly, rx, ry] = [p.lx, p.ly, p.rx, p.ry].map(i32::from);
        match self.direction {
            1 => ly,
            2 => -ly,
            3 => -lx,
            4 => lx,
            5 => ry,
            6 => -ry,
            7 => -rx,
            8 => rx,
            _ => 0,
        }
    }
    pub fn consume(&self, p: &mut Pad) {
        if self.assigned() {
            p.consume(self.trigger);
            if self.axis(*p) > 0 {
                match self.direction {
                    5 | 6 => p.ry = 0,
                    7 | 8 => p.rx = 0,
                    _ => {}
                }
            }
        }
    }
    fn held(&self, raw: Sample, previous: bool) -> bool {
        if raw.connected == 0 || self.trigger_flags & 2 != 0 && self.trigger == 0 {
            return false;
        }
        if self.trigger != 0 {
            let held = raw.pad.mask(raw.held) & self.trigger;
            return if self.trigger_flags & 1 != 0 {
                held == self.trigger
            } else {
                held != 0
            };
        }
        if self.direction != 0 {
            return self.axis(raw.pad)
                >= if self.tap != 0 && previous {
                    4000
                } else {
                    self.threshold
                };
        }
        i32::from(raw.pad.ry) <= -self.threshold && i32::from(raw.pad.rx).abs() < self.threshold
    }
}

pub(super) fn curve(kind: u32, t: f64) -> f64 {
    let t = t.clamp(0.0, 1.0);
    if t == 0.0 || t == 1.0 {
        return t;
    }
    match kind {
        1 => t * t * (3.0 - 2.0 * t),
        2 if t < 0.5 => 4.0 * t * t * t,
        2 => 1.0 - (2.0 - 2.0 * t).powi(3) * 0.5,
        3 => {
            let (mut a, mut b) = (0.0, 1.0);
            for _ in 0..24 {
                let u = (a + b) * 0.5;
                let v = 1.0 - u;
                if 3.0 * v * v * u * 0.42 + 3.0 * v * u * u * 0.22 + u * u * u < t {
                    a = u;
                } else {
                    b = u;
                }
            }
            let u = (a + b) * 0.5;
            3.0 * (1.0 - u) * u * u + u * u * u
        }
        4 => t * t * t * (t * (6.0 * t - 15.0) + 10.0),
        _ => t,
    }
}
pub(super) fn inverse(kind: u32, target: f64) -> f64 {
    if kind == 0 || target == 0.0 || target == 1.0 {
        return target;
    }
    let (mut a, mut b) = (0.0, 1.0);
    for _ in 0..28 {
        let mid = (a + b) * 0.5;
        if curve(kind, mid) < target {
            a = mid;
        } else {
            b = mid;
        }
    }
    (a + b) * 0.5
}

pub const TRACKED: u32 = 1;
pub const WITHDRAW: u32 = 2;
pub const CONTINUE: u32 = 4;
pub const BACKUP: u32 = 8;
pub const FAILURE: u32 = 16;
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct Prediction {
    pub generation: u64,
    pub token: u64,
    pub sequence: u64,
    pub capture: i64,
    pub completed: i64,
    pub backup: i64,
    pub context_load: f64,
    pub release_ms: f64,
    pub confidence: f64,
    pub uncertainty_ms: f64,
    pub duration_ms: f64,
    pub flags: u32,
    pub reserved: u32,
}

#[derive(Default, Debug, Clone, Copy)]
pub struct Delay {
    pub fps: f64,
    pub recovery_ms: f64,
    pub adjustment_ms: f64,
    pub extra_uncertainty_ms: f64,
    pub blocked: bool,
    pub can_adapt: bool,
    pub changing: bool,
}

#[derive(Default, Debug, Clone, Copy)]
pub struct Receipt {
    pub generation: u64,
    pub token: u64,
    pub scheduled: i64,
    pub actual: i64,
    pub accepted: bool,
    pub backup: bool,
    pub cancelled: bool,
    pub eligible: bool,
    pub press: i64,
    pub start: i64,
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
    pub curve: u32,
    pub gap: bool,
    pub assigned: bool,
    pub applied: Applied,
    pub can_adapt: bool,
    pub changing: bool,
}

#[derive(Default, Debug, Clone, Copy)]
pub struct Tune {
    pub token: u64,
    pub capture: i64,
    pub current: f64,
    pub current_tempo: f64,
    pub timing: f64,
    pub tempo: f64,
    pub review: bool,
    pub keyed: bool,
}

#[derive(Default, Debug, Clone, Copy)]
struct Attempt {
    token: u64,
    pressed: i64,
    frame: Option<u64>,
    captured: i64,
    start: i64,
    anchor: i64,
    next: Option<i64>,
    duration: f64,
    base_duration: f64,
    anchor_time: f64,
    applied: Applied,
    backup: bool,
    in_motion: bool,
    gap: bool,
    submitted: bool,
    endpoint: Option<i64>,
    delay: f64,
    adjustment: f64,
    actual: i64,
    actual_start: i64,
    target: i64,
    recovery: f64,
    changing: bool,
    can_adapt: bool,
}

pub struct Arbiter {
    pub cfg: Config,
    armed: bool,
    paused: bool,
    eligible: bool,
    held: bool,
    needs_release: bool,
    blocked_button: u16,
    blocked_axis: bool,
    holding_cancelled: bool,
    virtual_active: bool,
    pressed: Option<i64>,
    sampled: i64,
    composed: Pad,
    next_id: u64,
    attempt: Option<Attempt>,
    stick: Option<i16>,
    down_started: i64,
    transition: Option<i64>,
    returning: Option<(i64, i16, i16)>,
    stick_x: i16,
    motion: Motion,
    anchor_time: f64,
    pub receipt: Option<Receipt>,
    last_completed: Option<Receipt>,
    next_timing: Option<(f64, f64)>,
    pub missed: u64,
    pub rejected: u64,
    pub accepted: u64,
    pub cancelled: u64,
}

impl Arbiter {
    pub fn new(cfg: Config) -> Option<Self> {
        Self::configured(cfg, Motion::fixed())
    }
    pub(crate) fn configured(cfg: Config, motion: Motion) -> Option<Self> {
        if !cfg.valid() || (cfg.trigger_flags & 8 != 0) != motion.enabled() {
            return None;
        }
        Some(Self {
            cfg,
            armed: false,
            paused: false,
            eligible: false,
            held: false,
            needs_release: true,
            blocked_button: 0,
            blocked_axis: false,
            holding_cancelled: false,
            virtual_active: false,
            pressed: None,
            sampled: 0,
            composed: Pad::default(),
            next_id: 0,
            attempt: None,
            stick: None,
            down_started: 0,
            transition: None,
            returning: None,
            stick_x: 0,
            motion,
            anchor_time: inverse(cfg.curve, cfg.anchor),
            receipt: None,
            last_completed: None,
            next_timing: None,
            missed: 0,
            rejected: 0,
            accepted: 0,
            cancelled: 0,
        })
    }
    fn assigned(&self) -> bool {
        self.cfg.assigned() || (self.cfg.kind == 1 && self.virtual_active)
    }
    pub fn busy(&self) -> bool {
        self.attempt.is_some() || self.stick.is_some() || self.returning.is_some()
    }
    pub fn cancelled_hold(&self) -> bool {
        self.holding_cancelled
    }
    pub fn token(&self) -> u64 {
        self.attempt.map_or(0, |a| a.token)
    }
    pub fn started(&self) -> i64 {
        self.attempt.map_or(0, |a| a.pressed)
    }
    pub fn deadline(&self) -> Option<i64> {
        match (self.attempt.and_then(|a| a.next), self.transition) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (a, b) => a.or(b),
        }
    }
    pub fn anchor(&self) -> Option<i64> {
        self.attempt.filter(|a| a.anchor > 0).map(|a| a.anchor)
    }
    pub fn held_since(&self) -> i64 {
        if self.held {
            self.pressed.unwrap_or_default()
        } else {
            0
        }
    }
    pub fn stroke_anchor(&self) -> i64 {
        self.attempt.filter(|a| a.in_motion).map_or(0, |a| a.anchor)
    }
    pub fn adjustment(&self) -> f64 {
        self.attempt.map_or(0., |a| a.adjustment)
    }
    pub fn lead(&self) -> f64 {
        let video = self.attempt.map_or(self.cfg.video_ms, |a| a.delay);
        let stroke = if self.cfg.kind == 1 {
            self.attempt.map_or(self.anchor_time, |a| a.anchor_time)
                * self.attempt.map_or(
                    (self.cfg.duration_ms + self.cfg.tempo_ms).clamp(8., 500.),
                    |a| a.duration,
                )
        } else {
            0.
        };
        video + self.cfg.input_ms - self.cfg.correction_ms + stroke - self.cfg.max_late_ms
    }
    pub fn claims(&self, raw: Sample) -> bool {
        self.armed
            && (self.attempt.is_some()
                || self.cfg.held(raw, self.held)
                || self.cfg.tap != 0
                    && self.cfg.trigger & (u32::from(raw.taps) << 18) & super::PADDLES != 0)
    }
    pub fn armed(&self) -> bool {
        self.armed
    }
    pub fn arm(&mut self, enabled: bool) {
        if self.armed == enabled {
            return;
        }
        self.armed = enabled;
        self.reset();
    }
    pub fn can_stage(&self, t: Tune, now: i64, delay: Delay) -> bool {
        let Some(r) = self.last_completed else {
            return false;
        };
        if !self.armed
            || self.paused
            || !self.eligible
            || !r.assigned
            || !r.accepted
            || !r.eligible
            || r.cancelled
            || !r.can_adapt
            || r.changing
            || delay.blocked
            || !delay.can_adapt
            || delay.changing
            || self.next_timing.is_some()
            || r.generation != self.cfg.generation
            || t.token != r.token
            || r.token == 0
            || t.capture < r.completed
            || r.completed <= 0
            || t.capture > now
            || now < self.sampled
            || self.ms(now, self.sampled) > 50.
            || !t.review
                && (self.next_id != r.token
                    || self.ms(now, t.capture) > 1000.
                    || r.correction_ms != t.current
                    || r.tempo_ms != t.current_tempo)
            || self.cfg.correction_ms != t.current
            || self.cfg.tempo_ms != t.current_tempo
            || !(-200.0..=200.0).contains(&t.tempo)
            || !t.timing.is_finite()
            || t.timing.abs() * self.cfg.frequency as f64 / 1000. >= i64::MAX as f64
            || !t.keyed && t.timing.abs() > 1000.
        {
            return false;
        }
        true
    }
    pub fn stage(&mut self, t: Tune) {
        self.next_timing = Some((t.timing, t.tempo));
        self.apply_timing();
    }
    fn apply_timing(&mut self) {
        if !self.held
            && self.attempt.is_none()
            && !self.holding_cancelled
            && let Some((timing, tempo)) = self.next_timing.take()
        {
            self.cfg.correction_ms = timing;
            self.cfg.tempo_ms = tempo;
        }
    }
    fn snapshot(&self, a: Attempt, completed: i64, cancelled: bool) -> Receipt {
        Receipt {
            generation: self.cfg.generation,
            token: a.token,
            scheduled: a.anchor,
            actual: a.actual,
            press: a.pressed,
            start: a.start,
            actual_start: a.actual_start,
            completed,
            target: a.target,
            duration_ms: a.duration,
            fraction: self.cfg.anchor,
            correction_ms: self.cfg.correction_ms,
            tempo_ms: self.cfg.tempo_ms,
            recovery_ms: a.recovery,
            adjustment_ms: a.adjustment,
            curve: self.cfg.curve,
            end_ms: a.applied.end_ms,
            applied: a.applied,
            assigned: self.cfg.kind == 1 && (self.cfg.trigger != 0 || self.cfg.direction != 0),
            gap: a.gap,
            backup: a.backup,
            can_adapt: a.can_adapt,
            changing: a.changing,
            accepted: !cancelled && a.actual > 0,
            cancelled,
            eligible: !cancelled
                && !a.gap
                && !a.backup
                && a.actual > 0
                && self.ms(a.actual, a.anchor).abs() <= self.cfg.max_late_ms,
        }
    }
    pub fn reset(&mut self) {
        self.cancel(false);
        self.last_completed = None;
        self.virtual_active = false;
        self.next_timing = None;
        self.eligible = false;
        self.paused = false;
        self.held = false;
        self.needs_release = true;
        self.blocked_button = 0;
        self.blocked_axis = false;
        self.stick = None;
        self.stick_x = 0;
        self.pressed = None;
        self.down_started = 0;
        self.transition = None;
        self.returning = None;
        self.holding_cancelled = false;
        self.composed = Pad::default();
    }
    fn cancel(&mut self, keep_down: bool) {
        if let Some(a) = self.attempt.take() {
            self.cancelled += 1;
            self.receipt = Some(self.snapshot(a, self.sampled.max(a.pressed), true));
            self.blocked_axis |= a.in_motion;
            self.holding_cancelled =
                keep_down && self.assigned() && self.held && !a.in_motion && self.cfg.tap == 0;
            self.stick = self.holding_cancelled.then_some(i16::MIN);
            self.stick_x = 0;
            self.needs_release = self.cfg.tap == 0 || self.held;
            if self.cfg.tap != 0 && self.held && self.cfg.kind == 0 {
                self.blocked_button |= self.cfg.trigger as u16;
            }
            self.transition = None;
        }
    }
    fn ms(&self, now: i64, then: i64) -> f64 {
        elapsed_ms(now, then, self.cfg.frequency)
    }
    fn ticks(&self, ms: f64) -> i64 {
        (ms * self.cfg.frequency as f64 / 1000.0).round_ties_even() as i64
    }
    pub fn output(&self) -> Pad {
        let mut p = self.composed;
        if self.attempt.is_some() && self.cfg.tap != 0 && self.cfg.kind == 0 {
            p.press(self.cfg.trigger);
        }
        p.buttons &= !self.blocked_button;
        if let Some(y) = self.stick {
            p.rx = self.stick_x;
            p.ry = y;
        } else if self.blocked_axis {
            p.rx = 0;
            p.ry = 0;
        }
        p
    }
    pub fn sample(
        &mut self,
        raw: Sample,
        mut composed: Pad,
        eligible: bool,
        virtual_hold: bool,
        now: i64,
        delay: Delay,
    ) -> Pad {
        if now <= 0
            || raw.at <= 0
            || raw.at > now
            || raw.at < self.sampled
            || !eligible
            || self.ms(now, raw.at) > 50.0
        {
            self.reset();
            if !eligible
                && raw.connected == 1
                && now >= raw.at
                && raw.at > 0
                && self.ms(now, raw.at) <= 50.0
            {
                self.composed = composed;
            }
            return self.composed;
        }
        self.eligible = true;
        self.sampled = raw.at;
        self.apply_timing();
        if let Some(a) = &mut self.attempt {
            a.changing |= delay.changing;
            a.can_adapt &= delay.can_adapt;
        }
        if self.armed {
            self.cfg.consume(&mut composed);
        }
        self.composed = composed;
        if !self.armed {
            return composed;
        }
        self.blocked_button &= raw.pad.buttons;
        self.virtual_active = virtual_hold;
        let held = virtual_hold || self.cfg.held(raw, self.held);
        let pulse = self.cfg.tap != 0
            && raw.connected != 0
            && raw.pad.mask(raw.taps) & self.cfg.trigger & super::PADDLES != 0;
        let rising = !self.held && (held || pulse);
        let neutral = raw.pad.rx.unsigned_abs() < 4000 && raw.pad.ry.unsigned_abs() < 4000;
        if neutral && !held {
            self.blocked_axis = false;
        }
        if rising && self.attempt.is_none() {
            self.pressed = Some(raw.at);
            self.motion.begin(self.cfg);
            self.stick_x = 0;
        }
        self.held = held;
        if !held && !(self.cfg.tap != 0 && (rising || self.attempt.is_some())) {
            self.cancel(false);
            self.holding_cancelled = false;
            if self.returning.is_none() {
                // Cancelling an attempt gives the physical stick back immediately.
                // Only a down ramp without an active attempt may still need a return.
                let from = self.stick.take();
                self.transition = None;
                if (self.cfg.curve != 0 || self.motion.enabled())
                    && let Some(y) = from
                    && y != 0
                {
                    self.begin_return(now, y);
                }
            }
            if self.cfg.kind == 0 || neutral {
                self.needs_release = false;
            }
            self.pressed = None;
            if self.returning.is_some() {
                self.transition = Some(now);
            }
            self.advance(now);
            return self.output();
        }
        if self.holding_cancelled {
            if self
                .pressed
                .is_none_or(|t| self.ms(now, t) > self.cfg.max_attempt_ms)
            {
                self.holding_cancelled = false;
                self.stick = None;
                self.blocked_axis = true;
            }
            return self.output();
        }
        let ready =
            !self.paused && !self.needs_release && !self.blocked_axis && self.blocked_button == 0;
        if let Some(pressed) = self.pressed
            && ready
            && self.attempt.is_none()
        {
            if self.assigned() && (rising || self.returning.is_some()) {
                self.returning = None;
                self.stick = Some(i16::MIN);
                self.transition = None;
                if self.cfg.curve != 0 || self.motion.enabled() {
                    // Qualification uses the physical edge. The output ramp
                    // starts when the poll owner actually observes it.
                    self.down_started = now;
                    self.transition = Some(now);
                }
            }
            if self.cfg.tap != 0 || self.ms(now, pressed) >= self.cfg.hold_ms {
                self.next_id = self.next_id.wrapping_add(1).max(1);
                self.attempt = Some(Attempt {
                    token: self.next_id,
                    pressed,
                    duration: (self.cfg.duration_ms + self.cfg.tempo_ms).clamp(8.0, 500.0),
                    base_duration: self.cfg.duration_ms,
                    anchor_time: self.anchor_time,
                    applied: self.motion.applied,
                    delay: (self.cfg.video_ms - delay.recovery_ms + delay.adjustment_ms).max(0.0),
                    adjustment: delay.adjustment_ms,
                    recovery: delay.recovery_ms,
                    changing: delay.changing,
                    can_adapt: delay.can_adapt,
                    ..Default::default()
                });
            }
        }
        if self
            .attempt
            .is_some_and(|a| self.ms(now, a.pressed) > self.cfg.max_attempt_ms)
        {
            self.cancel(false);
        }
        if self.transition.is_some() {
            self.transition = Some(now);
        }
        self.advance(now);
        self.output()
    }

    pub fn resume_capture(&mut self) {
        if self.paused && self.attempt.is_none() {
            self.needs_release = true;
            self.pressed = None;
        }
        self.paused = false;
    }
    pub fn pause_capture(&mut self, now: i64, token: u64, backup: i64) {
        self.paused = true;
        self.needs_release = true;
        let Some(mut a) = self.attempt else {
            return;
        };
        if !self.armed || !self.eligible || !self.assigned() || !self.held && self.cfg.tap == 0 {
            self.cancel(false);
            return;
        }
        // Preserve a confirmed schedule, even if the predictor has no reserve timing.
        if a.next.is_some() {
            a.gap = true;
            self.attempt = Some(a);
            return;
        }
        if a.token != token
            || a.in_motion
            || backup <= now
            || self.ms(backup, a.pressed) > self.cfg.max_attempt_ms
        {
            return;
        }
        let start = backup.saturating_sub(self.ticks(a.anchor_time * a.duration));
        if start < a.pressed || self.ms(now, start) > self.cfg.max_late_ms {
            return;
        }
        a.anchor = backup;
        a.start = start;
        a.next = Some(start);
        a.gap = true;
        a.backup = true;
        if self.stick.is_none() {
            self.stick = Some(i16::MIN);
        }
        self.attempt = Some(a);
    }
    pub fn has_gap_stroke(&self) -> bool {
        self.attempt.is_some_and(|a| a.gap)
    }
    pub fn submit(&mut self, p: Prediction, now: i64, delay: Delay) -> bool {
        let ok = self.predict(p, now, delay);
        if ok {
            self.accepted += 1;
        } else {
            self.rejected += 1;
        }
        ok
    }
    fn predict(&mut self, p: Prediction, now: i64, delay: Delay) -> bool {
        let Some(mut a) = self.attempt else {
            return false;
        };
        if !self.armed
            || !self.eligible
            || p.token != a.token
            || p.generation != self.cfg.generation
            || a.frame.is_some_and(|seq| p.sequence <= seq)
            || p.flags & !31 != 0
            || !(0.0..=1.0).contains(&p.context_load)
            || p.reserved != 0
        {
            return false;
        }
        if a.gap && (!a.backup || p.flags & (WITHDRAW | CONTINUE | BACKUP) != 0) {
            return false;
        }
        if a.backup && (a.in_motion || a.next.is_some_and(|d| now >= d)) {
            return false;
        }
        a.frame = Some(p.sequence);
        self.attempt = Some(a);
        let tracked = p.flags & TRACKED != 0;
        let age = self.ms(now, p.capture);
        let fresh = p.capture >= a.pressed
            && p.capture <= p.completed
            && p.completed <= now
            && now >= self.sampled
            && age <= self.cfg.age_ms
            && self.ms(now, self.sampled) <= 50.0;
        if p.flags & CONTINUE != 0 {
            if fresh
                && a.in_motion
                && p.flags & (FAILURE | WITHDRAW | BACKUP) == 0
                && p.release_ms == 0.0
                && ((!tracked && a.submitted) || p.capture >= a.anchor)
            {
                return true;
            }
            self.cancel(false);
            return false;
        }
        let backup = p.flags & BACKUP != 0;
        if !fresh
            || !tracked
            || p.flags & FAILURE != 0
            || delay.blocked
            || !(0.0..=self.cfg.max_attempt_ms).contains(&p.release_ms)
            || !(self.cfg.confidence..=1.0).contains(&p.confidence)
            || !p.uncertainty_ms.is_finite()
            || p.uncertainty_ms < 0.0
            || !delay.extra_uncertainty_ms.is_finite()
            || !backup
                && p.uncertainty_ms.hypot(delay.extra_uncertainty_ms) > self.cfg.uncertainty_ms
        {
            if !(a.backup && (a.gap || tracked && p.flags & FAILURE == 0)) {
                self.cancel(true);
            }
            return false;
        }
        if p.flags & WITHDRAW != 0 {
            if self.cfg.kind == 0 || a.in_motion || a.next.is_none() || backup {
                return false;
            }
            a.next = None;
            a.start = 0;
            a.anchor = 0;
            a.backup = false;
            self.attempt = Some(a);
            return true;
        }
        if a.in_motion {
            return !backup;
        }
        if backup {
            if !self.assigned()
                || a.next.is_some() && !a.backup
                || p.backup <= now
                || self.ms(p.backup, a.pressed) > self.cfg.max_attempt_ms
                || p.release_ms != 0.0
            {
                return false;
            }
            a.anchor = p.backup;
        } else {
            if (8.0..=500.0).contains(&p.duration_ms) {
                a.base_duration = p.duration_ms;
                a.duration =
                    (p.duration_ms + self.cfg.tempo_ms + a.applied.tempo).clamp(8.0, 500.0);
            }
            a.target = p.capture.saturating_add(self.ticks(p.release_ms));
            let mut wait =
                p.release_ms - age - a.delay - self.cfg.input_ms + self.cfg.correction_ms;
            if self.cfg.kind == 1
                && (wait <= 0.0 || wait < a.anchor_time * a.duration - self.cfg.max_late_ms)
            {
                return false;
            }
            if !wait.is_finite() || wait < -self.cfg.max_late_ms {
                self.missed += 1;
                self.cancel(true);
                return false;
            }
            a.applied = self.motion.sample(
                self.cfg,
                p.context_load.max(delay.extra_uncertainty_ms / 10.),
                delay.fps,
            );
            a.anchor_time = a.applied.anchor;
            a.duration = (a.base_duration + self.cfg.tempo_ms + a.applied.tempo).clamp(8., 500.);
            if self.motion.enabled() {
                let min = if self.cfg.kind == 1 {
                    (a.anchor_time * a.duration - self.cfg.max_late_ms + 1.).max(0.5)
                } else {
                    0.
                };
                wait = (wait + a.applied.timing).max(min);
            }
            let Some(anchor) = now.checked_add(self.ticks(wait)) else {
                return false;
            };
            a.anchor = anchor;
        }
        a.start = a.anchor;
        if self.cfg.kind == 1 {
            a.start = a
                .anchor
                .saturating_sub(self.ticks(a.anchor_time * a.duration));
            if a.anchor <= now
                || backup && a.start < a.pressed
                || self.ms(now, a.start) > self.cfg.max_late_ms
            {
                return false;
            }
            if self.stick.is_none() {
                self.stick = Some(i16::MIN);
            }
        }
        if self.transition.is_some() && self.returning.is_none() {
            self.transition = Some(now);
            self.transition(now);
        }
        a.captured = p.capture;
        a.next = Some(a.start);
        a.backup = backup;
        self.attempt = Some(a);
        true
    }

    fn begin_return(&mut self, now: i64, from: i16) {
        self.returning = Some((now, self.stick_x, from));
        self.stick = Some(from);
        self.transition = Some(now.saturating_add(ms_ticks(2.0, self.cfg.frequency)));
    }
    fn transition(&mut self, now: i64) -> bool {
        if self.transition.is_none_or(|due| now < due) {
            return false;
        }
        let (start, elapsed, duration) = if let Some((start, x, from)) = self.returning {
            let elapsed = self.ms(now, start);
            let u = (elapsed / self.motion.decay).clamp(0.0, 1.0);
            if u >= 1.0 {
                self.returning = None;
                self.transition = None;
                self.stick = None;
                return true;
            }
            let end = 7.0 * (-6.0_f64).exp();
            let decay = ((1.0 + 6.0 * u) * (-6.0 * u).exp() - end) / (1.0 - end);
            self.stick = Some((f64::from(from) * decay).round_ties_even() as i16);
            self.stick_x = self.motion.returning(self.cfg.frequency, now, x, u, decay);
            (start, elapsed, self.motion.decay)
        } else if self.pressed.is_some() {
            let start = self.down_started;
            let elapsed = self.ms(now, start);
            let u = elapsed / self.motion.ramp;
            let (x, y) = self.motion.down(self.cfg, now, u);
            self.stick_x = x;
            self.stick = Some(y);
            if u >= 1.0 {
                self.transition = None;
                return true;
            }
            (start, elapsed, self.motion.ramp)
        } else {
            self.transition = None;
            return false;
        };
        // UpdateDownRamp and UpdateReturnDecay round the whole offset from
        // the transition start. Rounding just the step can move a wake by a tick.
        let offset = ms_ticks((elapsed + 2.0).min(duration), self.cfg.frequency);
        self.transition = Some(start.saturating_add(offset));
        true
    }
    pub fn advance(&mut self, now: i64) -> bool {
        let changed = self.transition(now);
        let Some(mut a) = self.attempt else {
            return changed;
        };
        let Some(due) = a.next else {
            return changed;
        };
        if now < due {
            return changed;
        }
        if !self.eligible
            || !self.armed
            || !self.held && self.cfg.tap == 0
            || now < self.sampled
            || self.ms(now, due) > self.cfg.max_late_ms
            || self.ms(now, self.sampled) > 50.0
            || !a.gap && !a.in_motion && self.ms(now, a.captured) > self.cfg.age_ms
            || self.ms(now, a.pressed) > self.cfg.max_attempt_ms
        {
            self.missed += 1;
            self.cancel(true);
            return self.cfg.kind == 1;
        }
        let elapsed = self.ms(now, a.start);
        if self.cfg.kind == 0 || a.endpoint.is_some() {
            self.needs_release = self.cfg.tap == 0 || self.held;
            if self.cfg.kind == 0 {
                if self.needs_release {
                    self.blocked_button |= self.cfg.trigger as u16;
                }
            } else {
                self.blocked_axis = self.needs_release
                    || self.composed.rx.unsigned_abs() >= 4000
                    || self.composed.ry.unsigned_abs() >= 4000;
                if self.cfg.curve != 0 || self.motion.enabled() {
                    self.begin_return(now, i16::MAX);
                } else {
                    self.stick = None;
                }
            }
            self.receipt = Some(self.snapshot(a, now, false));
            self.attempt = None;
            return true;
        }
        a.in_motion = true;
        self.transition = None;
        let (x, phase) = self.motion.stick(self.cfg, now, elapsed / a.duration);
        self.stick_x = x;
        let target = (65535.0 * self.cfg.anchor).ceil() as i32;
        let units = (phase * 65535.0).round_ties_even() as i32;
        let units = if now < a.anchor {
            units.min((target - 1).max(0))
        } else {
            units.max(target)
        };
        self.stick = Some((units - 32768) as i16);
        if phase >= 1.0 {
            a.endpoint = Some(now);
            a.next =
                Some(now.saturating_add(ms_ticks(a.applied.end_ms.max(2.0), self.cfg.frequency)));
        } else {
            let next = a.start.saturating_add(ms_ticks(
                (elapsed + 2.0).min(a.duration),
                self.cfg.frequency,
            ));
            a.next = Some(if now < a.anchor {
                next.min(a.anchor)
            } else {
                next
            });
        }
        self.attempt = Some(a);
        true
    }
    pub fn submitted(&mut self, pad: Pad, now: i64, accepted: bool) {
        if !accepted {
            if let Some(r) = self.receipt.as_mut().filter(|r| !r.accepted) {
                r.cancelled = true;
                r.eligible = false;
            }
            self.reset();
            return;
        }
        if let Some(a) = &mut self.attempt
            && a.in_motion
            && self.stick == Some(pad.ry)
        {
            if a.actual_start == 0 {
                a.actual_start = now;
            }
            a.submitted |= pad.ry > i16::MIN;
            if a.actual == 0
                && now >= a.anchor
                && (i32::from(pad.ry) + 32768) as f64 >= (65535.0 * self.cfg.anchor).ceil()
            {
                a.actual = now;
            }
        } else if self.cfg.kind == 0
            && let Some(r) = &mut self.receipt
            && !r.cancelled
            && !r.accepted
            && pad.buttons & self.cfg.trigger as u16 == 0
        {
            r.actual_start = now;
            r.actual = now;
            r.accepted = true;
            r.eligible = !r.gap
                && !r.backup
                && elapsed_ms(now, r.scheduled, self.cfg.frequency).abs() <= self.cfg.max_late_ms;
        }
        if let Some(r) = self.receipt
            && r.accepted
            && !r.cancelled
            && r.token == self.next_id
            && r.completed == now
        {
            self.last_completed = Some(r);
        }
    }
}

#[cfg(test)]
mod timing_tests {
    use super::*;

    #[test]
    fn down_and_return_round_the_whole_elapsed_offset_from_their_origin() {
        let mut control = Arbiter::new(Config {
            kind: 1,
            curve: 1,
            frequency: 10_000_000,
            ..Default::default()
        })
        .unwrap();
        let start = 1_000_000;
        control.pressed = Some(start);
        control.down_started = start;
        control.transition = Some(start + 20_000);
        // At 10 MHz, converting 2.4891 ms + 2 ms back to ticks produces
        // 44891.00000000001 before the reference's ceiling operation.
        assert!(control.advance(start + 24_891));
        assert_eq!(control.deadline(), Some(start + 44_892));
        assert!(control.advance(start + 190_000));
        assert_eq!(control.deadline(), Some(start + 200_000));

        let release = start + 300_000;
        control.begin_return(release, i16::MAX);
        assert!(control.advance(release + 24_891));
        assert_eq!(control.deadline(), Some(release + 44_892));
        assert!(control.advance(release + 230_000));
        assert_eq!(control.deadline(), Some(release + 240_000));
    }

    fn completed() -> (Arbiter, Tune, Delay) {
        let mut control = Arbiter::new(Config {
            kind: 1,
            frequency: 1_000_000,
            ..Default::default()
        })
        .unwrap();
        control.next_id = 7;
        control.sampled = 1_200_000;
        control.eligible = true;
        control.armed = true;
        control.last_completed = Some(Receipt {
            generation: 1,
            token: 7,
            completed: 1_000_000,
            assigned: true,
            accepted: true,
            eligible: true,
            can_adapt: true,
            ..Default::default()
        });
        (
            control,
            Tune {
                token: 7,
                capture: 1_150_000,
                timing: 15.,
                tempo: -5.,
                ..Default::default()
            },
            Delay {
                can_adapt: true,
                ..Default::default()
            },
        )
    }
    #[test]
    fn grades_match_the_attempt_capture_time_and_independent_limits() {
        let (control, t, d) = completed();
        assert!(control.can_stage(t, 1_200_000, d));
        for other in [
            Tune { token: 6, ..t },
            Tune {
                capture: 999_999,
                ..t
            },
            Tune {
                capture: 1_200_001,
                ..t
            },
            Tune {
                current_tempo: 2.,
                ..t
            },
            Tune { tempo: 200.1, ..t },
            Tune { timing: 1001., ..t },
            Tune {
                timing: f64::NAN,
                keyed: true,
                ..t
            },
        ] {
            assert!(!control.can_stage(other, 1_200_000, d));
        }
        assert!(control.can_stage(
            Tune {
                timing: 1001.,
                keyed: true,
                ..t
            },
            1_200_000,
            d
        ));
        assert!(!control.can_stage(
            t,
            1_200_000,
            Delay {
                changing: true,
                ..d
            }
        ));
    }
    #[test]
    fn held_values_are_immutable_and_reviews_cannot_cross_reset() {
        let (mut c, t, d) = completed();
        c.held = true;
        c.stage(t);
        assert_eq!(c.cfg.correction_ms, 0.);
        assert!(!c.can_stage(t, 1_200_000, d));
        c.held = false;
        c.apply_timing();
        assert_eq!((c.cfg.correction_ms, c.cfg.tempo_ms), (15., -5.));
        c.next_id += 1;
        let review = Tune {
            review: true,
            current: 15.,
            current_tempo: -5.,
            ..t
        };
        assert!(c.can_stage(review, 1_200_000, d));
        assert!(!c.can_stage(
            Tune {
                review: false,
                ..review
            },
            1_200_000,
            d
        ));
        c.reset();
        assert!(!c.can_stage(review, 1_200_000, d));
    }
}
