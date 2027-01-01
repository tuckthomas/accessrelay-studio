//! Single-writer control plane. The same pad layout is used for replay, USB/IP and Remote Play.
pub(crate) mod bus;
pub mod devices;
mod feedback;
pub mod input;
mod menu;
mod metrics;
mod movement;
pub(crate) mod practice;
pub mod replay;
pub(crate) mod route;
pub(crate) mod runtime;
pub mod scheduler;
pub(crate) mod scripts;
mod trial;
pub(crate) mod variation;
pub(crate) mod voice;
pub mod wire;

#[repr(C)]
#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub struct Pad {
    pub buttons: u16,
    pub lt: u8,
    pub rt: u8,
    pub lx: i16,
    pub ly: i16,
    pub rx: i16,
    pub ry: i16,
}

pub const LT: u32 = 1 << 16;
pub const RT: u32 = 1 << 17;
pub const PADDLES: u32 = 15 << 18;
pub const CONTROLS: u32 = 0xf3ff | LT | RT | PADDLES;

impl Pad {
    pub fn mask(self, paddles: u8) -> u32 {
        u32::from(self.buttons)
            | (u32::from(paddles & 15) << 18)
            | if self.lt >= 30 { LT } else { 0 }
            | if self.rt >= 30 { RT } else { 0 }
    }
    pub fn consume(&mut self, mask: u32) {
        self.buttons &= !(mask as u16);
        if mask & LT != 0 {
            self.lt = 0;
        }
        if mask & RT != 0 {
            self.rt = 0;
        }
    }
    pub fn press(&mut self, mask: u32) {
        self.buttons |= mask as u16;
        if mask & LT != 0 {
            self.lt = 255;
        }
        if mask & RT != 0 {
            self.rt = 255;
        }
    }
    pub fn neutral(&self) -> bool {
        *self == Pad::default()
    }
    pub fn usb(self) -> [u8; 12] {
        let mut out = [0; 12];
        out[..2].copy_from_slice(&self.buttons.to_le_bytes());
        out[2] = self.lt;
        out[3] = self.rt;
        for (pair, value) in out[4..]
            .chunks_exact_mut(2)
            .zip([self.lx, self.ly, self.rx, self.ry])
        {
            pair.copy_from_slice(&value.to_le_bytes());
        }
        out
    }
}

pub fn ms_ticks(ms: f64, hz: i64) -> i64 {
    (ms * hz as f64 / 1000.0).ceil() as i64
}
pub fn elapsed_ms(now: i64, then: i64, hz: i64) -> f64 {
    now.saturating_sub(then) as f64 * 1000.0 / hz as f64
}
