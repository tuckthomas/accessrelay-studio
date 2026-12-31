//! Windows Gaming Input is the foreground fallback and the selected Xbox vibration target.
//! Never use a guessed XInput slot for output. Extended XInput only contributes Guide.
use super::{Hardware, Pad};
use crate::platform::Library;
use windows::Gaming::Input::{Gamepad, GamepadVibration, RawGameController};

pub struct WindowsPad {
    target: Gamepad,
    until: i64,
}
impl WindowsPad {
    pub fn find(id: Hardware) -> Option<Self> {
        let inventory = RawGameController::RawGameControllers().ok()?;
        let count = inventory.Size().ok()?;
        if count > 256 {
            return None;
        }
        let mut target = None;
        for index in 0..count {
            let item = inventory.GetAt(index).ok()?;
            if item.HardwareVendorId().ok()? != id.vendor
                || item.HardwareProductId().ok()? != id.product
            {
                continue;
            }
            let Ok(pad) = Gamepad::FromGameController(&item) else {
                continue;
            };
            if target.is_some() {
                return None;
            }
            target = Some(pad);
        }
        Some(Self {
            target: target?,
            until: 0,
        })
    }
    pub fn read(&self) -> Option<Pad> {
        let r = self.target.GetCurrentReading().ok()?;
        if ![
            r.LeftTrigger,
            r.RightTrigger,
            r.LeftThumbstickX,
            r.LeftThumbstickY,
            r.RightThumbstickX,
            r.RightThumbstickY,
        ]
        .into_iter()
        .all(f64::is_finite)
        {
            return None;
        }
        let axis = |x: f64| {
            (x.clamp(-1., 1.) * if x < 0. { 32768. } else { 32767. }).round_ties_even() as i16
        };
        let trigger = |x: f64| (x.clamp(0., 1.) * 255.).round_ties_even() as u8;
        let b = r.Buttons.0 as u16;
        Some(Pad {
            buttons: ((b & 3) << 4)
                | ((b & 0x3c) << 10)
                | ((b & 0x3c0) >> 6)
                | ((b & 0xc00) >> 2)
                | ((b & 0x3000) >> 6),
            lt: trigger(r.LeftTrigger),
            rt: trigger(r.RightTrigger),
            lx: axis(r.LeftThumbstickX),
            ly: axis(r.LeftThumbstickY),
            rx: axis(r.RightThumbstickX),
            ry: axis(r.RightThumbstickY),
        })
    }
    pub fn set(&mut self, strength: u16, until: i64) -> bool {
        let value = f64::from(strength) / 65535.;
        let ok = self
            .target
            .SetVibration(GamepadVibration {
                LeftMotor: value,
                RightMotor: value * 0.5,
                ..Default::default()
            })
            .is_ok();
        self.until = if ok && strength != 0 { until } else { 0 };
        ok
    }
    pub fn expire(&mut self, now: i64) {
        if self.until != 0 && now >= self.until {
            self.set(0, 0);
        }
    }
}
impl Drop for WindowsPad {
    fn drop(&mut self) {
        if self.until != 0 {
            self.set(0, 0);
        }
    }
}

#[repr(C)]
#[derive(Default)]
struct XState {
    packet: u32,
    pad: Pad,
}
pub struct Guide {
    get: unsafe extern "system" fn(u32, *mut XState) -> u32,
    _dll: Library,
}
impl Guide {
    pub fn new() -> Option<Self> {
        let dll = Library::system("xinput1_4.dll")?;
        Some(Self {
            get: unsafe { dll.ordinal(100)? },
            _dll: dll,
        })
    }
    pub fn down(&self) -> bool {
        let mut state = XState::default();
        (0..4).any(
            |slot| unsafe { (self.get)(slot, &mut state) } == 0 && state.pad.buttons & 0x400 != 0,
        )
    }
}
