//! The control poll is the sole owner of gestures, physical overrides and tap timers.
//! A provider only proposes a decision for its exact epoch and physical hold.
use super::{
    LT, Pad,
    bus::Port,
    elapsed_ms,
    input::{Sample, Settings},
    ms_ticks,
    scheduler::Arbiter,
};
use crate::motion_v1::*;
use std::sync::atomic::Ordering::Acquire;

#[derive(Debug, Clone, Copy)]
pub(crate) enum MotionMode {
    Hold {
        control: u32,
        right: bool,
        allow_manual: bool,
        pulses: bool,
    },
    Offline {
        wireless_remote: bool,
    },
}
#[derive(Clone, Copy, Default)]
pub(crate) struct Intent {
    pub owner: u64,
    pub at: i64,
    flags: u32,
    axes: Pad,
    trigger_limit: f64,
    neutral_limit: f64,
    press_ms: u32,
    rest_ms: u32,
    button: u16,
    tap_ms: u32,
    pulse: u32,
    action: Action,
}
impl Intent {
    pub fn new(d: &Decision, roles: u32) -> Self {
        let axis = |v: f64| (v.clamp(-1., 1.) * 32767.).round_ties_even() as i16;
        let axes = if roles & RIGHT != 0 {
            Pad {
                rx: axis(d.x),
                ry: axis(d.y),
                ..Default::default()
            }
        } else {
            Pad {
                lx: axis(d.x),
                ly: axis(d.y),
                rx: d.right_x,
                ry: d.right_y,
                lt: d.left_trigger as u8,
                ..Default::default()
            }
        };
        Self {
            owner: d.owner,
            at: d.capture,
            flags: d.flags,
            axes,
            trigger_limit: d.limit,
            neutral_limit: d.neutral,
            press_ms: d.press_ms,
            rest_ms: d.rest_ms,
            button: d.button as u16,
            tap_ms: d.tap_ms.clamp(30, 180),
            pulse: d.pulse,
            action: d.action,
        }
    }
    fn active(self) -> bool {
        self.flags & ACTIVE != 0
    }
    fn sprint(self) -> bool {
        self.flags & SPRINT != 0
    }
}
#[derive(Default)]
struct Hold {
    centered: bool,
    gesture: Option<i64>,
    resume: i64,
    trigger: i64,
    down: bool,
}
impl Hold {
    fn overridden(
        &mut self,
        p: Pad,
        output: Pad,
        tracked: bool,
        now: i64,
        hz: i64,
        owner: &mut Owner,
    ) -> bool {
        let (ax, ay) = (i32::from(p.rx).abs(), i32::from(p.ry).abs());
        if ax <= 8500
            && ay <= 8500
            && output.rx.unsigned_abs() <= 8500
            && output.ry.unsigned_abs() <= 8500
        {
            self.centered = true;
            self.gesture = None;
            return false;
        }
        if self.centered && ax >= 22000 && ax * 2 > ay * 3 {
            self.centered = false;
            if tracked {
                owner.flicks = owner.flicks.wrapping_add(i32::from(p.rx.signum()));
                self.gesture = Some(now);
            }
        }
        if ay >= 19000 && ay > ax {
            self.centered = false;
            self.gesture = None;
        }
        if self.gesture.is_some_and(|t| now - t < hz / 5) {
            return false;
        }
        self.resume = now;
        true
    }
}
#[derive(Default)]
struct Pilot {
    trigger: i64,
    baseline: u64,
    cooldown: i64,
    button: u16,
    last_tap: i64,
    until: i64,
    repeat: Option<(u16, i64)>,
    after: i64,
    action: Action,
    started: i64,
    action_pad: Pad,
    returned: i64,
}
impl Pilot {
    fn finish(&mut self, owner: &mut Owner, at: i64, outcome: u32) {
        if self.action.sequence != 0 {
            owner.action = ActionResult {
                sequence: self.action.sequence,
                at,
                outcome,
                reserved: 0,
            };
        }
        self.action = Action::default();
        self.action_pad = Pad::default();
        self.returned = 0;
    }
    fn clear_taps(&mut self) {
        self.button = 0;
        self.repeat = None;
        self.until = 0;
    }
    fn tap(&mut self, i: Intent, now: i64, hz: i64) {
        if i.flags & REPEAT == 0 {
            self.repeat = None;
        }
        if self.button != 0 && now >= self.until {
            if self.repeat.is_some() {
                self.after = now + ms_ticks(20., hz);
            }
            self.button = 0;
        }
        if i.button != 0 && self.last_tap != i.at {
            self.last_tap = i.at;
            self.button = i.button;
            let duration = ms_ticks(i.tap_ms as f64, hz);
            self.until = now + duration;
            self.repeat = (i.flags & REPEAT != 0).then_some((i.button, duration));
        } else if self.button == 0
            && now >= self.after
            && let Some((b, duration)) = self.repeat.take()
        {
            self.button = b;
            self.until = now + duration;
        }
    }
}
#[derive(Default)]
pub(crate) struct Movement {
    next: u64,
    mode: Option<MotionMode>,
    owner: Owner,
    released: bool,
    result: Option<Intent>,
    pulse: Option<i64>,
    hold: Hold,
    pilot: Pilot,
}
impl Movement {
    fn begin(&mut self, role: u32, now: i64) {
        self.next = self.next.wrapping_add(1).max(1);
        self.owner = Owner {
            id: self.next,
            since: now,
            role,
            ..Default::default()
        };
        self.released = false;
    }
    pub fn start(&mut self, mode: MotionMode, now: i64) {
        self.stop();
        self.mode = Some(mode);
        if matches!(mode, MotionMode::Offline { .. }) {
            self.begin(PILOT, now);
        }
    }
    fn release(&mut self, released: bool) {
        self.released = released;
        self.owner = Owner::default();
        self.pulse = None;
        self.result = None;
        self.hold = Hold::default();
        self.pilot = Pilot::default();
    }
    pub fn gap(&mut self) {
        if self.owner.role == PILOT {
            self.stop();
        } else {
            self.release(false);
        }
    }
    pub fn stop(&mut self) {
        self.mode = None;
        self.release(false);
    }
    pub fn configured(&self) -> bool {
        self.mode.is_some()
    }
    pub fn owner(&self) -> Option<u64> {
        (self.owner.id != 0).then_some(self.owner.id)
    }
    pub fn evidence(&self) -> Owner {
        self.owner
    }
    pub fn virtual_hold(&self) -> bool {
        self.pilot.trigger != 0
    }
    pub fn publish(&mut self, i: Intent, now: i64) -> bool {
        if self.owner() != Some(i.owner)
            || i.at < self.owner.since
            || i.at > now
            || self.result.is_some_and(|s| i.at <= s.at)
        {
            return false;
        }
        if i.flags & STOP != 0 || self.owner.role == PILOT && i.flags & OFFLINE == 0 {
            self.gap();
            return false;
        }
        self.result = Some(i);
        true
    }
    pub fn permits_sleep(&self, remote: bool, armed: bool, ready: bool) -> bool {
        remote
            && armed
            && ready
            && matches!(
                self.mode,
                Some(MotionMode::Offline {
                    wireless_remote: true
                })
            )
    }
    fn pulse(&mut self, i: Intent, enabled: bool, now: i64, hz: i64) -> bool {
        if !enabled {
            self.pulse = None;
            return false;
        }
        let t = elapsed_ms(now, *self.pulse.get_or_insert(now), hz);
        i.press_ms == 0
            || i.rest_ms == 0
            || t % (i.press_ms as f64 + i.rest_ms as f64) < i.press_ms as f64
    }
    pub fn apply(
        &mut self,
        raw: Sample,
        mut output: Pad,
        cfg: &Settings,
        now: i64,
        hz: i64,
        eligible: bool,
        script: bool,
        remote: bool,
        ready: bool,
        arbiter: &Arbiter,
        port: &Port,
    ) -> Pad {
        let Some(mode) = self.mode else {
            return output;
        };
        if !eligible
            || script
            || raw.connected == 0 && !self.permits_sleep(remote, arbiter.armed(), ready)
        {
            self.gap();
            return output;
        }
        let p = raw.pad;
        let shot = arbiter.busy();
        let MotionMode::Hold {
            control,
            right,
            allow_manual,
            pulses,
        } = mode
        else {
            if !ready
                || !arbiter.armed()
                || cfg.manual(p, raw.held | raw.taps)
                || cfg.manual(output, 0)
                || port.policy_until.load(Acquire) < now
            {
                self.stop();
                return output;
            }
            return self.autopilot(output, now, hz, shot, arbiter, port);
        };
        if shot || arbiter.claims(raw) || port.policy_until.load(Acquire) < now {
            self.release(false);
            return output;
        }
        if p.mask(raw.held) & control == 0 {
            self.release(true);
            return output;
        }
        let manual = |s: Pad| i64::from(s.lx).pow(2) + i64::from(s.ly).pow(2) > 25_000_000;
        let manual = manual(p) || manual(output);
        if manual && !right && !allow_manual {
            self.release(false);
            return output;
        }
        if self.released {
            self.begin(HOLD, now);
        }
        if self.owner.id == 0 {
            return output;
        }
        if self
            .result
            .is_some_and(|i| now < i.at || now - i.at > hz / 5)
        {
            self.release(false);
            return output;
        }
        if right {
            let h = &mut self.hold;
            let over = h.overridden(
                p,
                output,
                self.result.is_some_and(Intent::active),
                now,
                hz,
                &mut self.owner,
            );
            let consuming = h.gesture.is_some_and(|start| now - start < hz / 5);
            if p.rt != 0 || output.rt != 0 || consuming || over {
                h.down = false;
                if pulses {
                    h.resume = now;
                }
            }
            let Some(i) = self
                .result
                .filter(|i| !over && i.at > h.resume && i.active())
            else {
                h.down = false;
                return output;
            };
            if pulses
                && control == LT
                && p.lt > 30
                && output.lt > 30
                && p.rt == 0
                && output.rt == 0
                && !consuming
                && now - i.at <= hz / 8
            {
                if h.down && now - h.trigger >= hz / 20 {
                    h.down = false;
                }
                if i.pulse > self.owner.pulse
                    && (self.owner.pulse == 0 || now - h.trigger >= hz / 5)
                {
                    self.owner.pulse = i.pulse;
                    h.trigger = now;
                    h.down = true;
                }
                if h.down {
                    output.rt = 255;
                }
            } else {
                h.down = false;
            }
            output.rx = i.axes.rx;
            output.ry = i.axes.ry;
            return output;
        }
        let Some(i) = self.result.filter(|i| i.active()) else {
            self.pulse = None;
            return output;
        };
        if !manual {
            output.lx = i.axes.lx;
            output.ly = i.axes.ly;
        }
        if p.rt > 25 || p.rx.unsigned_abs() > 5000 || p.ry.unsigned_abs() > 5000 || output.rt > 0 {
            self.pulse = None;
            return output;
        }
        let speed = (f64::from(output.lx).powi(2) + f64::from(output.ly).powi(2)).sqrt() / 32767.;
        let assist = speed < i.trigger_limit;
        if self.pulse(i, assist, now, hz) && output.lt == 0 {
            output.lt = 255;
        }
        if output.rx == 0
            && output.ry == 0
            && (speed <= i.neutral_limit || i.flags & FOLLOW_LT != 0 && (assist || output.lt > 25))
        {
            output.ry = i.axes.ry;
        }
        output
    }
    fn autopilot(
        &mut self,
        mut out: Pad,
        now: i64,
        hz: i64,
        shot: bool,
        arb: &Arbiter,
        port: &Port,
    ) -> Pad {
        let p = &mut self.pilot;
        if p.trigger != 0
            && (arb.cancelled_hold()
                || arb.receipt.is_some_and(|r| r.token > p.baseline)
                || now - p.trigger > ms_ticks(arb.cfg.max_attempt_ms.clamp(400., 3000.), hz))
        {
            p.trigger = 0;
            p.cooldown = now + ms_ticks(450., hz);
        }
        let Some(i) = self.result else {
            if !shot && now - self.owner.since > 20 * hz {
                self.stop();
            }
            return out;
        };
        if now < i.at || now - i.at > hz / 5 {
            p.finish(&mut self.owner, now, 1);
            p.clear_taps();
            self.pulse = None;
            if p.trigger == 0 && !shot && now - i.at > hz * 2 {
                self.stop();
            }
            return out;
        }
        if shot
            || p.trigger != 0
            || i.flags & CANCEL_ACTION != 0
            || i.action != p.action && p.action.sequence != 0
        {
            p.finish(&mut self.owner, now, 1);
            p.clear_taps();
            self.pulse = None;
            return out;
        }
        if i.action.sequence != 0 {
            p.clear_taps();
            self.pulse = None;
            if i.action.sequence <= self.owner.action.sequence {
                return out;
            }
            if i.action != p.action {
                p.action = i.action;
                p.started = now;
                p.returned = 0;
                p.action_pad = Pad::default();
            }
            if now - p.started >= ms_ticks(1500., hz) || now - p.returned.max(p.started) > hz / 50 {
                p.finish(&mut self.owner, now, 3);
                return out;
            }
            if let Ok(lock) = port.actions.try_lock()
                && let Some(worker) = lock.as_ref()
            {
                let epoch = port.epoch.load(Acquire);
                let response = worker.request(epoch, self.owner.id, p.action, p.started, now);
                if let Some(r) =
                    response.filter(|r| r.at >= p.started && now >= r.at && now - r.at <= hz / 50)
                {
                    if let Some(outcome) = r.finished {
                        p.finish(&mut self.owner, r.at, outcome);
                        return out;
                    }
                    p.returned = r.at;
                    p.action_pad = r.pad;
                }
            }
            return p.action_pad;
        }
        if i.at <= self.owner.action.at {
            return out;
        }
        if i.flags & TRIGGER != 0 && now >= p.cooldown {
            p.trigger = now;
            p.baseline = arb.receipt.map_or(0, |r| r.token);
            p.clear_taps();
            self.pulse = None;
            return out;
        }
        p.tap(i, now, hz);
        out.buttons |= p.button;
        if i.active() {
            out.lx = i.axes.lx;
            out.ly = i.axes.ly;
            if self.pulse(i, i.axes.lt != 0 && !i.sprint(), now, hz) && out.rt == 0 {
                out.lt = i.axes.lt;
            }
            if i.axes.rx != 0 || i.axes.ry != 0 {
                out.rx = i.axes.rx;
                out.ry = i.axes.ry;
            }
            if i.sprint() && i.axes.ly > 8191 {
                out.rt = 255;
            }
        } else {
            self.pulse = None;
        }
        out
    }
}

#[cfg(test)]
mod cases {
    use super::*;
    #[test]
    fn holds_reject_previous_owners_and_future_frames() {
        let mut movement = Movement::default();
        movement.begin(HOLD, 20);
        let mut intent = Intent {
            owner: movement.owner.id,
            at: 40,
            flags: ACTIVE,
            ..Default::default()
        };
        assert!(!movement.publish(intent, 39));
        assert!(movement.publish(intent, 40));
        movement.release(true);
        movement.begin(HOLD, 50);
        intent.at = 60;
        assert!(!movement.publish(intent, 60));
        intent.owner = movement.owner.id;
        assert!(movement.publish(intent, 60));
        assert!(!movement.publish(intent, 70));
    }
    #[test]
    fn disabling_offline_eligibility_revokes_taps_and_virtual_input() {
        let mut m = Movement::default();
        m.start(
            MotionMode::Offline {
                wireless_remote: true,
            },
            10,
        );
        m.pilot.trigger = 15;
        m.pilot.button = 4096;
        assert!(!m.permits_sleep(false, true, true));
        assert!(m.permits_sleep(true, true, true));
        assert!(!m.publish(
            Intent {
                owner: m.owner.id,
                at: 20,
                ..Default::default()
            },
            22
        ));
        assert!(!m.configured() && !m.virtual_hold() && m.pilot.button == 0);
    }
    #[test]
    fn repeat_has_a_visible_release() {
        let mut p = Pilot::default();
        let tap = Intent {
            at: 5,
            button: 4096,
            tap_ms: 70,
            flags: REPEAT,
            ..Default::default()
        };
        p.tap(tap, 10, 1000);
        assert_eq!(p.button, 4096);
        p.tap(tap, 80, 1000);
        assert_eq!(p.button, 0);
        p.tap(tap, 99, 1000);
        assert_eq!(p.button, 0);
        p.tap(tap, 100, 1000);
        assert_eq!(p.button, 4096);
        p.tap(tap, 170, 1000);
        assert_eq!(p.button, 0);
    }
    #[test]
    fn horizontal_flick_is_a_single_edge() {
        let mut h = Hold::default();
        let mut o = Owner::default();
        let neutral = Pad::default();
        let right = Pad {
            rx: 27000,
            ..neutral
        };
        h.overridden(neutral, neutral, true, 1, 1000, &mut o);
        assert!(!h.overridden(right, right, true, 2, 1000, &mut o));
        assert!(h.overridden(right, right, true, 202, 1000, &mut o));
        assert_eq!(o.flicks, 1);
        h.overridden(neutral, neutral, true, 203, 1000, &mut o);
        h.overridden(right, right, true, 204, 1000, &mut o);
        assert_eq!(o.flicks, 2);
    }
}
