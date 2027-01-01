//! The trial clock, physical cancellation and final handoff all stay on the
//! controller thread. A stale script result cannot finish a newer trial.
use super::{
    CONTROLS, Pad,
    input::{Sample, Settings},
    ms_ticks,
    scripts::Outcome,
};

const WAIT: u32 = 1;
const RUN: u32 = 2;
const COMPLETE: u32 = 3;
const SENT: u32 = 4;
const CANCELLED: u32 = 5;
#[derive(Default)]
pub struct Trial {
    pub key: u32,
    pub phase: u32,
    pub started: i64,
    pub ended: i64,
    control: u32,
    duration: i64,
    began: i64,
    due: i64,
    down: bool,
}
impl Trial {
    pub fn active(&self) -> bool {
        matches!(self.phase, WAIT | RUN)
    }
    pub fn cancel(&mut self) {
        // advance() marks the release before submit(). A rejected final
        // handoff must invalidate the preparation receipt, too.
        if self.active() || matches!(self.phase, COMPLETE | SENT) {
            self.phase = CANCELLED
        }
    }
    pub fn deadline(&self) -> Option<i64> {
        (self.active() && self.duration != 0).then_some(self.due)
    }
    pub fn neutral(s: Sample, cfg: Settings) -> bool {
        s.connected != 0 && cfg.filter(s.pad) == Pad::default() && s.held | s.taps == 0
    }
    pub fn begin(&mut self, value: u64, now: i64, hz: i64, allowed: bool, bound: u32) {
        let control = value as u32 & ((1 << 22) - 1);
        let duration = (value >> 22) & 511;
        let delay = (value >> 31) & 16383;
        let key = (value >> 45) as u32;
        *self = Self {
            control,
            key,
            phase: CANCELLED,
            ..Default::default()
        };
        if !allowed
            || key == 0
            || control.count_ones() != 1
            || control & !CONTROLS != 0
            || duration > 500
            || duration != 0 && (delay == 0 || control > 65535)
            || delay != 0 && !(3000..=10000).contains(&delay)
            || duration == 0 && bound & control == 0
        {
            return;
        }
        self.phase = WAIT;
        self.duration = ms_ticks(duration as f64, hz);
        self.began = now;
        self.due = if delay == 0 {
            0
        } else {
            now + ms_ticks(delay as f64, hz)
        };
    }
    pub fn preparation(&self) -> Option<Pad> {
        self.deadline().map(|_| Pad {
            buttons: if self.phase == RUN {
                self.control as u16
            } else {
                0
            },
            ..Default::default()
        })
    }
    pub fn advance(&mut self, now: i64, hz: i64) -> Option<Pad> {
        if self.deadline()? > now {
            return None;
        }
        if self.phase == RUN {
            self.phase = SENT;
            self.ended = now;
        } else if now - self.due > hz / 50 {
            self.cancel()
        } else {
            self.phase = RUN;
            self.started = now;
            self.due = now + self.duration;
        }
        Some(self.preparation().unwrap_or_default())
    }
    // Return a single external trigger after the explicit delay or selected
    // physical edge. Remove that one control from the raw replay input.
    pub fn sample(&mut self, s: &mut Sample, cfg: Settings, now: i64, hz: i64) -> Option<u32> {
        if !self.active() && self.phase != COMPLETE {
            return Some(0);
        }
        if self.duration != 0 {
            return Self::neutral(*s, cfg).then_some(0);
        }
        let down = s.pad.mask(s.held) & self.control != 0;
        let tap = Pad::default().mask(s.taps) & self.control != 0;
        let rising = down && !self.down || tap;
        self.down = down;
        let mut free = *s;
        free.pad.consume(self.control);
        free.held &= !(self.control >> 18) as u8;
        free.taps &= !(self.control >> 18) as u8;
        if self.phase == COMPLETE {
            if rising || !Self::neutral(free, cfg) {
                self.cancel()
            } else {
                // A physical trigger held to the end of a replay must not
                // leak into gameplay or retrigger the script on the next poll.
                *s = free;
            }
            return Some(0);
        }
        if now - self.began > hz * 30
            || !Self::neutral(free, cfg)
            || rising && (self.due != 0 || self.phase == RUN)
            || self.phase == WAIT && self.due != 0 && now - self.due > hz / 50
        {
            return None;
        }
        *s = free;
        if self.phase == WAIT && (rising || self.due != 0 && now >= self.due) {
            self.phase = RUN;
            self.started = now;
            return Some(self.control);
        }
        Some(0)
    }
    pub fn observe(&mut self, result: &Outcome, now: i64) -> bool {
        if !self.active() {
            return true;
        }
        if self.duration != 0 || result.failed != 0 || result.virtual_hold {
            return false;
        }
        if self.phase == WAIT {
            return result.control == 0 && result.completed == 0;
        }
        if result.kind != 6 {
            return false;
        }
        if result.completed == self.control
            && result.control == 0
            && result.pad.rx == 0
            && result.pad.ry == 0
        {
            self.ended = now;
            self.phase = COMPLETE;
            return true;
        }
        result.control == self.control && result.completed == 0
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn sample() -> Sample {
        Sample {
            connected: 1,
            ..Default::default()
        }
    }
    #[test]
    fn short_prep_has_separate_release_wake() {
        let mut t = Trial::default();
        t.begin(
            (7 << 45) | (3000 << 31) | (1 << 22) | 4096,
            100,
            1000,
            true,
            0,
        );
        assert_eq!(t.advance(3100, 1000).unwrap().buttons, 4096);
        assert_eq!(t.deadline(), Some(3101));
        assert_eq!(t.advance(3101, 1000), Some(Pad::default()));
        assert_eq!(t.phase, SENT);
        t.cancel();
        assert_eq!(t.phase, CANCELLED);
    }
    #[test]
    fn completed_trial_consumes_held_trigger_until_release() {
        let mut t = Trial::default();
        t.begin((7 << 45) | 4096, 1, 1000, true, 4096);
        let mut s = sample();
        s.pad.buttons = 4096;
        assert_eq!(t.sample(&mut s, Settings::default(), 10, 1000), Some(4096));
        assert!(t.observe(
            &Outcome {
                kind: 6,
                completed: 4096,
                ..Default::default()
            },
            20
        ));
        s.pad.buttons = 4096;
        assert_eq!(t.sample(&mut s, Settings::default(), 24, 1000), Some(0));
        assert_eq!(s.pad, Pad::default());
        assert_eq!(t.phase, COMPLETE);
    }
    #[test]
    fn trial_rejects_another_press_and_stale_wake() {
        let mut t = Trial::default();
        t.begin((7 << 45) | (1 << 18), 1, 1000, true, 1 << 18);
        let mut s = sample();
        s.taps = 1;
        assert_eq!(
            t.sample(&mut s, Settings::default(), 10, 1000),
            Some(1 << 18)
        );
        s.taps = 1;
        assert_eq!(t.sample(&mut s, Settings::default(), 15, 1000), None);
        t.begin((5 << 45) | (3000 << 31) | 4096, 100, 1000, true, 4096);
        assert_eq!(
            t.sample(&mut sample(), Settings::default(), 3121, 1000),
            None
        );
    }
}
