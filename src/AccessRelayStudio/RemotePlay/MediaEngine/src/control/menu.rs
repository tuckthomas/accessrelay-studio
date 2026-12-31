use super::{Pad, devices::Frame};
#[repr(u32)]
#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub enum Action {
    Open = 1,
    Guide,
    Previous,
    Next,
    Select,
    Back,
}
#[derive(Default)]
pub struct Menu {
    pub mode: u32,
    pending: u16,
    previous: u16,
    began: i64,
    repeat: i64,
    passed: bool,
    captured: bool,
    guide: bool,
    direction: i32,
}
fn direction(p: Pad) -> i32 {
    if p.buttons & 5 != 0 {
        return -1;
    }
    if p.buttons & 10 != 0 {
        return 1;
    }
    let n = if p.lx.unsigned_abs() >= p.ly.unsigned_abs() {
        i32::from(p.lx)
    } else {
        -i32::from(p.ly)
    };
    if n > 18000 {
        1
    } else if n < -18000 {
        -1
    } else {
        0
    }
}
impl Menu {
    pub fn reset(&mut self) {
        *self = Self {
            mode: self.mode,
            ..Default::default()
        };
    }
    pub fn sample(&mut self, f: &mut Frame, ms: i64) -> (bool, Option<Action>) {
        let nav = if f.connected & 1 != 0 {
            f.navigation
        } else {
            Pad::default()
        };
        let keys = nav.buttons;
        let guide = keys & 0x400 != 0;
        let rising = guide && !self.guide;
        self.guide = guide;
        if rising && self.mode != 0 {
            self.mode = 2;
            self.pending = 0;
            self.passed = false;
            self.captured = true;
            self.previous = keys;
            self.repeat = ms + 420;
            return (true, Some(Action::Guide));
        }
        let pair = keys & 0x30;
        let mut action = None;
        if self.mode == 1 && f.connected & 1 != 0 && !self.captured {
            if !self.passed && pair == 0x30 && (self.pending == 0 || ms - self.began <= 90) {
                self.mode = 2;
                action = Some(Action::Open);
            } else {
                if !self.passed && self.pending == 0 && pair != 0 {
                    self.began = ms;
                    self.pending = pair;
                }
                if self.pending != 0 {
                    let flush = pair != self.pending || ms - self.began >= 90;
                    f.raw.pad.buttons &= !pair;
                    if flush {
                        f.raw.pad.buttons |= self.pending | pair;
                        self.pending = 0;
                        self.passed = true;
                    }
                }
                if pair == 0 {
                    self.passed = false;
                }
                return (false, None);
            }
        }
        self.pending = 0;
        self.passed = false;
        if self.mode != 2 {
            let capture = self.captured;
            if f.raw.connected == 0
                || f.raw.pad.mask(f.raw.taps | f.raw.held) == 0
                    && f.raw.pad.lx.unsigned_abs() < 12000
                    && f.raw.pad.ly.unsigned_abs() < 12000
            {
                self.captured = false;
            }
            return (capture, None);
        }
        let d = direction(nav);
        let new = keys & !self.previous;
        if self.captured {
            if new & 0x2000 != 0 {
                action = Some(Action::Back);
            } else if new & 0x1000 != 0 {
                action = Some(Action::Select);
            } else if d != 0 && (d != self.direction || ms >= self.repeat) {
                action = Some(if d > 0 {
                    Action::Next
                } else {
                    Action::Previous
                });
                self.repeat = ms + if d != self.direction { 420 } else { 150 };
            }
        } else {
            self.repeat = ms + 420;
        }
        self.captured = true;
        self.direction = d;
        self.previous = keys;
        (true, action)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn sample(menu: &mut Menu, buttons: u16, now: i64) -> (bool, Option<Action>, u16) {
        let mut f = Frame {
            connected: 1,
            navigation: Pad {
                buttons,
                ..Default::default()
            },
            ..Default::default()
        };
        f.raw.connected = 1;
        f.raw.pad = f.navigation;
        let (captured, action) = menu.sample(&mut f, now);
        (captured, action, f.raw.pad.buttons)
    }
    #[test]
    fn short_individual_press_survives_the_chord_window() {
        let mut m = Menu {
            mode: 1,
            ..Default::default()
        };
        assert_eq!(sample(&mut m, 0x10, 10), (false, None, 0));
        assert_eq!(sample(&mut m, 0, 25), (false, None, 0x10));
        assert_eq!(sample(&mut m, 0x30, 44).1, Some(Action::Open));
        assert_eq!(sample(&mut m, 0x1000, 100).1, Some(Action::Select));
        m.mode = 1;
        assert!(sample(&mut m, 0x1000, 108).0);
        assert!(sample(&mut m, 0, 114).0);
        assert!(!sample(&mut m, 0, 120).0);
    }
}
