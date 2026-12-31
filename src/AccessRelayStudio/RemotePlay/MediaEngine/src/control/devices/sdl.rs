//! SDL is limited to the configured, physically identified non-Xbox gamepads.
//! Hold its subsystem reference until the last open handle has closed.
use super::{Binding, Pad, inventory};
use crate::platform::Library;
use std::{
    ffi::{CStr, c_char},
    path::Path,
};

const GAMEPADS: u32 = 0x2000;
type Hint = unsafe extern "C" fn(*const c_char, *const c_char) -> bool;
type Id = unsafe extern "C" fn(u32) -> u16;
pub(super) struct Sdl {
    handles: [usize; 2],
    instances: [u32; 2],
    update: unsafe extern "C" fn(),
    ids: unsafe extern "C" fn(*mut i32) -> *mut u32,
    vendor: Id,
    product: Id,
    path: unsafe extern "C" fn(u32) -> *const c_char,
    free: unsafe extern "C" fn(*mut u32),
    open: unsafe extern "C" fn(u32) -> usize,
    close: unsafe extern "C" fn(usize),
    connected: unsafe extern "C" fn(usize) -> bool,
    button: unsafe extern "C" fn(usize, i32) -> bool,
    axis: unsafe extern "C" fn(usize, i32) -> i16,
    rumble: unsafe extern "C" fn(usize, u16, u16, u32) -> bool,
    quit: unsafe extern "C" fn(u32),
    started: bool,
    _dll: Library,
}

impl Sdl {
    pub fn new(app: &Path) -> Option<Self> {
        let dll = Library::bundled(&app.join("SDL3.dll"))?;
        unsafe {
            let hint: Hint = dll.proc(c"SDL_SetHint")?;
            let init: unsafe extern "C" fn(u32) -> bool = dll.proc(c"SDL_InitSubSystem")?;
            let mut s = Self {
                handles: [0; 2],
                instances: [0; 2],
                update: dll.proc(c"SDL_UpdateGamepads")?,
                ids: dll.proc(c"SDL_GetGamepads")?,
                vendor: dll.proc(c"SDL_GetGamepadVendorForID")?,
                product: dll.proc(c"SDL_GetGamepadProductForID")?,
                path: dll.proc(c"SDL_GetGamepadPathForID")?,
                free: dll.proc(c"SDL_free")?,
                open: dll.proc(c"SDL_OpenGamepad")?,
                close: dll.proc(c"SDL_CloseGamepad")?,
                connected: dll.proc(c"SDL_GamepadConnected")?,
                button: dll.proc(c"SDL_GetGamepadButton")?,
                axis: dll.proc(c"SDL_GetGamepadAxis")?,
                rumble: dll.proc(c"SDL_RumbleGamepad")?,
                quit: dll.proc(c"SDL_QuitSubSystem")?,
                started: false,
                _dll: dll,
            };
            for (name, value) in [
                (c"SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", c"1"),
                (c"SDL_JOYSTICK_THREAD", c"1"),
                (c"SDL_XINPUT_ENABLED", c"0"),
                (c"SDL_JOYSTICK_WGI", c"0"),
                (c"SDL_JOYSTICK_RAWINPUT", c"0"),
                (c"SDL_JOYSTICK_GAMEINPUT", c"0"),
                (c"SDL_JOYSTICK_HIDAPI_XBOX", c"0"),
                (c"SDL_NO_SIGNAL_HANDLERS", c"1"),
            ] {
                hint(name.as_ptr(), value.as_ptr());
            }
            s.started = init(GAMEPADS);
            s.started.then_some(s)
        }
    }
    pub fn update(&self) {
        unsafe { (self.update)() }
    }
    pub fn forget(&mut self, i: usize) {
        let h = std::mem::take(&mut self.handles[i]);
        self.instances[i] = 0;
        if h != 0 {
            unsafe {
                (self.rumble)(h, 0, 0, 0);
                (self.close)(h);
            }
        }
    }
    pub fn bind(&mut self, i: usize, b: &Binding) {
        if !b.enabled() || b.id.vendor == 0x045e || self.handles[i] != 0 {
            return;
        }
        unsafe {
            let mut count = 0;
            let ids = (self.ids)(&mut count);
            if ids.is_null() {
                return;
            }
            let mut selected = None;
            if (1..=256).contains(&count) {
                for &id in std::slice::from_raw_parts(ids, count as usize) {
                    if (self.vendor)(id) != b.id.vendor
                        || (self.product)(id) != b.id.product
                        || self.instances.contains(&id)
                    {
                        continue;
                    }
                    let path = (self.path)(id);
                    if !path.is_null()
                        && CStr::from_ptr(path)
                            .to_str()
                            .is_ok_and(|p| inventory::matches(p, b.container))
                    {
                        if selected.is_some() {
                            selected = None;
                            break;
                        }
                        selected = Some(id);
                    }
                }
            }
            (self.free)(ids);
            if let Some(id) = selected {
                let h = (self.open)(id);
                if h != 0 {
                    self.handles[i] = h;
                    self.instances[i] = id;
                }
            }
        }
    }
    pub fn read(&mut self, i: usize) -> Option<(Pad, u8, u32)> {
        let h = self.handles[i];
        if h == 0 {
            return None;
        }
        if !unsafe { (self.connected)(h) } {
            self.forget(i);
            return None;
        }
        let pressed = |index| unsafe { (self.button)(h, index) };
        let axis = |index| unsafe { (self.axis)(h, index) };
        let trigger = |index| (i32::from(axis(index)).max(0) * 255 / 32767) as u8;
        let mut buttons = 0u16;
        for (index, mask) in [
            0x1000, 0x2000, 0x4000, 0x8000, 0x20, 0x400, 0x10, 0x40, 0x80, 0x100, 0x200, 1, 2, 4, 8,
        ]
        .into_iter()
        .enumerate()
        {
            if pressed(index as i32) {
                buttons |= mask;
            }
        }
        let mut paddles = 0;
        for (index, bit) in [2, 1, 8, 4].into_iter().enumerate() {
            if pressed(16 + index as i32) {
                paddles |= bit;
            }
        }
        Some((
            Pad {
                buttons,
                lt: trigger(4),
                rt: trigger(5),
                lx: axis(0),
                ly: axis(1).saturating_neg(),
                rx: axis(2),
                ry: axis(3).saturating_neg(),
            },
            paddles,
            self.instances[i],
        ))
    }
    pub fn vibrate(&mut self, strength: u16, duration: u32) -> bool {
        let h = self.handles[0];
        h != 0 && unsafe { (self.rumble)(h, strength, strength / 2, duration.min(5000)) }
    }
}
impl Drop for Sdl {
    fn drop(&mut self) {
        if self.started {
            for i in 0..2 {
                self.forget(i);
            }
            unsafe {
                (self.quit)(GAMEPADS);
            }
        }
    }
}
