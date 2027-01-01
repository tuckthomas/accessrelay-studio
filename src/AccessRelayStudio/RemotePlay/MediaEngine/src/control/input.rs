//! All timestamps are supplied by the caller, including during replay.
use super::{CONTROLS, Pad};
use std::collections::VecDeque;

fn norm(x: i16, y: i16) -> i64 {
    i64::from(x).pow(2) + i64::from(y).pow(2)
}

#[repr(C)]
#[derive(Clone, Copy, Default, Debug)]
pub struct Sample {
    pub at: i64,
    pub device_epoch: u64,
    pub pad: Pad,
    pub held: u8,
    pub taps: u8,
    pub connected: u8,
    pub wireless: u8,
}

#[derive(Default)]
pub struct Paddles {
    direct: u8,
    held: u8,
    keypad: bool,
    key_during_press: bool,
}

impl Paddles {
    pub fn read(&mut self, direct: u8, keys: u8, taps: u8) -> (u8, u8) {
        self.read_driver(direct, 0, keys, taps)
    }
    pub(super) fn read_driver(&mut self, direct: u8, pressed: u8, keys: u8, taps: u8) -> (u8, u8) {
        let down = keys | taps != 0;
        if self.direct == 0 {
            self.key_during_press = false;
        }
        self.key_during_press |= down;
        // A full press/release can occur between polls. It contributes an
        // edge, never a held bit that masks a second tap on the next poll.
        let mut rising = (direct | pressed) & !self.direct;
        if down && !self.keypad {
            self.keypad = true;
            rising = taps & !self.held;
        } else if self.keypad {
            rising = taps;
            if direct == 0 && (self.direct | pressed) != 0 && !self.key_during_press {
                self.keypad = false;
            }
        }
        self.direct = direct;
        self.held = if self.keypad { keys } else { direct };
        (self.held & 15, rising & 15)
    }
}

#[derive(Clone, Copy, Default)]
pub enum Owner {
    #[default]
    Primary,
    Companion,
    Strongest,
}

#[derive(Clone, Copy, Default)]
pub struct CoPilot {
    pub primary_only: u16,
    pub companion_only: u16,
    pub left: Owner,
    pub right: Owner,
    pub triggers: Owner,
}
impl CoPilot {
    pub fn merge(&self, p: Option<Pad>, c: Option<Pad>) -> Pad {
        let (p, c) = (p.unwrap_or_default(), c.unwrap_or_default());
        let mut buttons = (p.buttons & !self.companion_only) | (c.buttons & !self.primary_only);
        for pair in [3, 12] {
            if buttons & pair == pair {
                buttons &= !pair;
            }
        }
        let pair = |owner, x, y, a, b| match owner {
            Owner::Primary => (x, y),
            Owner::Strongest if norm(x, y) >= norm(a, b) => (x, y),
            _ => (a, b),
        };
        let trigger = |a: u8, b: u8| match self.triggers {
            Owner::Primary => a,
            Owner::Companion => b,
            Owner::Strongest => a.max(b),
        };
        let (lx, ly) = pair(self.left, p.lx, p.ly, c.lx, c.ly);
        let (rx, ry) = pair(self.right, p.rx, p.ry, c.rx, c.ry);
        Pad {
            buttons,
            lt: trigger(p.lt, c.lt),
            rt: trigger(p.rt, c.rt),
            lx,
            ly,
            rx,
            ry,
        }
    }
}

#[derive(Default)]
struct Edges {
    previous: u32,
    blocked: u32,
}
impl Edges {
    fn reset(&mut self) {
        self.previous = 0;
        self.blocked = u32::MAX;
    }
    fn sample(&mut self, pressed: u32) -> u32 {
        self.blocked &= pressed;
        let rising = pressed & !self.previous & !self.blocked;
        self.previous = pressed;
        rising
    }
}

#[derive(Clone, Copy)]
pub struct Settings {
    pub deadzone: [f64; 2],
    pub smoothing_ms: [f64; 2],
    pub sticky: u32,
    pub reserved: u32,
}
impl Default for Settings {
    fn default() -> Self {
        Self {
            deadzone: [5.0; 2],
            smoothing_ms: [0.0; 2],
            sticky: 0,
            reserved: 0,
        }
    }
}
impl Settings {
    pub fn valid(&self) -> bool {
        self.deadzone.iter().all(|x| (0.0..=50.0).contains(x))
            && self.smoothing_ms.iter().all(|x| (0.0..=100.0).contains(x))
            && self.sticky & !(CONTROLS & 0x3ffff) == 0
            && self.reserved & !CONTROLS == 0
    }
    pub fn filter(&self, mut p: Pad) -> Pad {
        if norm(p.lx, p.ly) as f64 <= (32767.0 * self.deadzone[0] / 100.0).powi(2) {
            p.lx = 0;
            p.ly = 0;
        }
        if norm(p.rx, p.ry) as f64 <= (32767.0 * self.deadzone[1] / 100.0).powi(2) {
            p.rx = 0;
            p.ry = 0;
        }
        p
    }
    pub fn manual(&self, p: Pad, paddles: u8) -> bool {
        let p = self.filter(p);
        p.buttons != 0
            || paddles != 0
            || p.lt > 25
            || p.rt > 25
            || norm(p.lx, p.ly) > 25_000_000
            || norm(p.rx, p.ry) > 25_000_000
    }
}

#[derive(Default)]
pub struct Manual {
    sticky: Edges,
    latched: u32,
    history: [f64; 4],
    last: Option<i64>,
    needs_neutral: bool,
    epoch: Option<u64>,
}
impl Manual {
    pub fn reset(&mut self) {
        self.last = None;
        self.history = [0.0; 4];
        self.sticky.reset();
        self.latched = 0;
        self.needs_neutral = true;
    }
    pub fn sample(
        &mut self,
        mut raw: Sample,
        cfg: &Settings,
        hz: i64,
        suppressed: bool,
    ) -> Option<Pad> {
        if self.epoch != Some(raw.device_epoch) {
            self.reset();
            self.epoch = Some(raw.device_epoch);
        }
        if suppressed || raw.connected == 0 || hz <= 0 || !cfg.valid() {
            self.reset();
            return None;
        }
        let centered = cfg.filter(raw.pad);
        if self.needs_neutral {
            if raw.pad.mask(raw.held | raw.taps) != 0
                || [centered.lx, centered.ly, centered.rx, centered.ry] != [0; 4]
            {
                return None;
            }
            self.needs_neutral = false;
        }
        raw.pad.consume(cfg.reserved);
        let mut p = cfg.filter(raw.pad);
        let ms = (i128::from(raw.at) * 1000 / i128::from(hz)) as i64;
        let dt = self
            .last
            .replace(ms)
            .map(|last| ms.saturating_sub(last))
            .unwrap_or(-1);
        for (i, (x, y)) in [(&mut p.lx, &mut p.ly), (&mut p.rx, &mut p.ry)]
            .into_iter()
            .enumerate()
        {
            let tau = cfg.smoothing_ms[i];
            let alpha = if tau == 0.0 || (*x == 0 && *y == 0) || !(0..=250).contains(&dt) {
                1.0
            } else {
                1.0 - (-(dt as f64) / tau).exp()
            };
            for (j, axis) in [x, y].into_iter().enumerate() {
                let old = &mut self.history[2 * i + j];
                *old += alpha * (f64::from(*axis) - *old);
                *axis = old.round_ties_even() as i16;
            }
        }
        self.latched ^= self.sticky.sample(p.mask(0) & cfg.sticky);
        p.consume(cfg.sticky);
        p.press(self.latched);
        p.consume(cfg.reserved);
        Some(p)
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum SwitchAction {
    Step,
    Activate,
}
#[derive(Clone, Copy, Debug)]
pub struct SwitchEvent {
    pub generation: u64,
    pub sequence: u64,
    pub ms: i64,
    pub action: SwitchAction,
}
pub struct Navigation {
    pub generation: u64,
    next: u64,
    edges: Edges,
    last: [Option<i64>; 2],
    step: u32,
    activate: u32,
    debounce: i64,
    pub events: VecDeque<SwitchEvent>,
}
impl Navigation {
    pub fn new(step: Option<u32>, activate: u32, debounce: i64) -> Option<Self> {
        let step = step.unwrap_or(0);
        if step.count_ones() > 1
            || activate.count_ones() != 1
            || (step | activate) & !CONTROLS != 0
            || step == activate
            || !(50..=1000).contains(&debounce)
        {
            return None;
        }
        let mut n = Self {
            generation: 0,
            next: 0,
            edges: Edges::default(),
            last: [None; 2],
            step,
            activate,
            debounce,
            events: VecDeque::with_capacity(32),
        };
        n.reset();
        Some(n)
    }
    pub fn reset(&mut self) {
        self.generation += 1;
        self.next = 0;
        self.last = [None; 2];
        self.events.clear();
        self.edges.reset();
    }
    pub fn sample(&mut self, raw: Sample, now_ms: i64) {
        if raw.connected == 0 {
            return;
        }
        let mask = self.edges.sample(raw.pad.mask(raw.held | raw.taps));
        let (idx, action) = match (mask & self.step != 0, mask & self.activate != 0) {
            (true, false) => (0, SwitchAction::Step),
            (false, true) => (1, SwitchAction::Activate),
            _ => return,
        };
        if self.last[idx].is_some_and(|prev| now_ms.saturating_sub(prev) < self.debounce) {
            return;
        }
        self.last[idx] = Some(now_ms);
        self.next += 1;
        if self.events.len() == 32 {
            self.events.pop_front();
        }
        self.events.push_back(SwitchEvent {
            generation: self.generation,
            sequence: self.next,
            ms: now_ms,
            action,
        });
    }
}

pub(crate) use super::movement::{Intent, MotionMode, Movement};

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn key_tap_suppresses_duplicate_direct_press() {
        let mut p = Paddles::default();
        assert_eq!(p.read(1, 0, 2), (0, 2));
        assert_eq!(p.read(1, 0, 0), (0, 0));
        assert_eq!(p.read(0, 0, 0), (0, 0));
    }
    #[test]
    fn companion_never_splices_axes() {
        let cfg = CoPilot {
            left: Owner::Strongest,
            ..Default::default()
        };
        let a = Pad {
            buttons: 1,
            lx: 100,
            ..Default::default()
        };
        let b = Pad {
            buttons: 2,
            ly: -100,
            ..Default::default()
        };
        let merged = cfg.merge(Some(a), Some(b));
        assert_eq!((merged.buttons, merged.lx, merged.ly), (0, 100, 0));
    }
    #[test]
    fn reset_requires_release_and_neutral_is_immediate() {
        let cfg = Settings {
            sticky: 1,
            smoothing_ms: [20.0; 2],
            ..Default::default()
        };
        let mut manual = Manual::default();
        let mut s = Sample {
            connected: 1,
            pad: Pad {
                buttons: 1,
                ..Default::default()
            },
            ..Default::default()
        };
        assert!(manual.sample(s, &cfg, 1000, false).is_none());
        s.pad = Pad::default();
        manual.sample(s, &cfg, 1000, false);
        s.at = 30;
        s.pad.lx = 32000;
        s.pad.buttons = 1;
        assert_eq!(manual.sample(s, &cfg, 1000, false).unwrap().buttons, 1);
        s.at = 34;
        s.pad = Pad::default();
        assert_eq!(
            manual.sample(s, &cfg, 1000, false).unwrap(),
            Pad {
                buttons: 1,
                ..Default::default()
            }
        );
    }
}
