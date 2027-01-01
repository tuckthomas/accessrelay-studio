//! A message-only window on the native input thread. Discard everything except configured
//! switch controls and the four controller keypad buttons. No text conversion or key log.
use crate::platform::wide;
use std::mem::size_of;
#[cfg(test)]
mod checks;
const KEYBOARD: u32 = 1;
#[repr(C)]
#[derive(Default, Clone, Copy)]
struct Registration {
    page: u16,
    usage: u16,
    flags: u32,
    target: isize,
}
#[repr(C)]
#[derive(Default, Clone, Copy)]
struct Device {
    handle: isize,
    kind: u32,
}
#[repr(C)]
#[derive(Default)]
struct Header {
    kind: u32,
    size: u32,
    device: isize,
    code: usize,
}
#[repr(C)]
#[derive(Default)]
struct Packet {
    header: Header,
    scan: u16,
    flags: u16,
    reserved: u16,
    key: u16,
    message: u32,
    extra: u32,
}
#[repr(C)]
#[derive(Default)]
struct Message {
    window: isize,
    kind: u32,
    wparam: usize,
    lparam: isize,
    time: u32,
    x: i32,
    y: i32,
    private: u32,
}
#[link(name = "bcrypt")]
unsafe extern "system" {
    fn BCryptOpenAlgorithmProvider(
        out: *mut isize,
        name: *const u16,
        provider: usize,
        flags: u32,
    ) -> i32;
    fn BCryptHash(
        algorithm: isize,
        secret: usize,
        secret_len: u32,
        input: *const u8,
        len: u32,
        out: *mut u8,
        capacity: u32,
    ) -> i32;
    fn BCryptCloseAlgorithmProvider(handle: isize, flags: u32) -> i32;
}
// Match GameSwitchInput's saved per-device SHA-256. Never expose keyboard paths in telemetry.
fn identity(path: &str) -> Option<[u8; 32]> {
    let name = path.to_uppercase();
    let mut h = 0;
    let mut result = [0u8; 32];
    unsafe {
        if BCryptOpenAlgorithmProvider(&mut h, wide("SHA256").as_ptr(), 0, 0) < 0 {
            return None;
        }
        let status = BCryptHash(
            h,
            0,
            0,
            name.as_ptr(),
            name.len() as u32,
            result.as_mut_ptr(),
            32,
        );
        BCryptCloseAlgorithmProvider(h, 0);
        (status >= 0).then_some(result)
    }
}
fn configured(path: &str, id: &str) -> bool {
    id.len() == 64
        && id.bytes().all(|x| x.is_ascii_hexdigit())
        && identity(path).is_some_and(|result| {
            result
                .iter()
                .enumerate()
                .all(|(i, &b)| u8::from_str_radix(&id[2 * i..2 * i + 2], 16) == Ok(b))
        })
}
#[link(name = "user32")]
unsafe extern "system" {
    fn GetForegroundWindow() -> isize;
    fn CreateWindowExW(
        style: u32,
        class: *const u16,
        name: usize,
        flags: u32,
        x: i32,
        y: i32,
        w: i32,
        h: i32,
        parent: isize,
        menu: usize,
        instance: usize,
        param: usize,
    ) -> isize;
    fn DestroyWindow(window: isize) -> i32;
    fn PeekMessageW(m: *mut Message, window: isize, min: u32, max: u32, remove: u32) -> i32;
    fn DispatchMessageW(m: *const Message) -> isize;
    fn GetRegisteredRawInputDevices(buf: *mut Registration, count: *mut u32, size: u32) -> u32;
    fn RegisterRawInputDevices(buf: *const Registration, count: u32, size: u32) -> i32;
    fn GetRawInputDeviceList(buf: *mut Device, count: *mut u32, size: u32) -> u32;
    fn GetRawInputDeviceInfoW(device: isize, command: u32, buffer: *mut u16, size: *mut u32)
    -> u32;
    fn GetRawInputData(
        handle: isize,
        command: u32,
        buffer: *mut Packet,
        size: *mut u32,
        header: u32,
    ) -> u32;
}
// One explicit ten-second listen in the focused switch editor. A switch returns
// only its allow-listed index and device digest. Stop when the editor loses focus.
use std::sync::{
    Mutex,
    atomic::{AtomicU64, Ordering::*},
};
struct Listen {
    generation: u64,
    editor: isize,
    until: i64,
    result: Option<(usize, [u8; 32])>,
}
static LISTEN: Mutex<Option<Listen>> = Mutex::new(None);
static REQUESTED: AtomicU64 = AtomicU64::new(0);
pub(super) fn requested(generation: u64) -> bool {
    REQUESTED.load(Acquire) == generation && generation != 0
}
pub(super) fn editing(editor: isize) -> bool {
    editor != 0 && unsafe { GetForegroundWindow() } == editor
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_detect_switch_v1(
    id: u64,
    generation: u64,
    mode: u32,
    editor: isize,
    key: *mut u32,
    device: *mut u8,
    bytes: usize,
) -> i32 {
    use crate::{
        abi::ffi_guard,
        d3d12::{qpc_frequency, qpc_now},
        engine::*,
    };
    ffi_guard(|| {
        if key.is_null() || !key.is_aligned() || device.is_null() || bytes != 32 || mode > 2 {
            return Err(invalid("switch detection buffer"));
        }
        let owner = engine(id)?;
        let port = owner.port();
        if generation == 0 || generation != port.generation || !port.alive() {
            return Err(state("Controller configuration changed"));
        }
        unsafe { key.write(0) };
        let mut slot = LISTEN
            .lock()
            .map_err(|_| state("Switch editor unavailable"))?;
        if mode == 0 {
            if editing(editor) {
                *slot = Some(Listen {
                    generation,
                    editor,
                    until: qpc_now() + 10 * qpc_frequency(),
                    result: None,
                });
                REQUESTED.store(generation, Release);
                return Ok(());
            }
            return Err(state("Focus the Studio editor to detect switches"));
        }
        let Some(listen) = slot
            .as_ref()
            .filter(|l| l.generation == generation && l.editor == editor)
        else {
            unsafe { key.write(u32::MAX) };
            return Ok(());
        };
        if mode == 2 || !editing(editor) || qpc_now() > listen.until {
            unsafe { key.write(u32::MAX) };
        } else if let Some((i, digest)) = listen.result {
            unsafe {
                key.write(i as u32 + 1);
                std::ptr::copy_nonoverlapping(digest.as_ptr(), device, 32)
            };
        } else {
            return Ok(());
        }
        *slot = None;
        REQUESTED.store(0, Release);
        Ok(())
    })
}
fn detect(generation: u64, id: isize, event: &Packet) {
    if !requested(generation) {
        return;
    }
    let Some(i) = index(event.key, event.flags & 2 != 0) else {
        return;
    };
    let Ok(mut lock) = LISTEN.try_lock() else {
        return;
    };
    let Some(l) = lock.as_mut().filter(|l| l.generation == generation) else {
        return;
    };
    if !editing(l.editor) || crate::d3d12::qpc_now() > l.until {
        *lock = None;
        REQUESTED.store(0, Release);
        return;
    }
    if l.result.is_some() {
        return;
    }
    let mut buf = [0u16; 1024];
    let mut length = 1024;
    let n = unsafe { GetRawInputDeviceInfoW(id, 0x20000007, buf.as_mut_ptr(), &mut length) };
    if (1..=1024).contains(&n) {
        let name = String::from_utf16_lossy(&buf[..n as usize]);
        l.result = identity(name.trim_end_matches('\0')).map(|d| (i, d));
    }
}
pub(super) struct Keyboard {
    generation: u64,
    window: isize,
    keypad_enabled: bool,
    switch_id: String,
    buttons: Buttons,
    pub revision: u64,
    pub changed: bool,
}
// Device-bound edges are independent of the HWND and raw-input registration.
#[derive(Default)]
struct Buttons {
    targets: [u32; 19],
    device: isize,
    switch: isize,
    down: u8,
    taps: u8,
    held: u32,
    pressed: u32,
    blocked: u32,
    suppressed: bool,
}
fn index(key: u16, extended: bool) -> Option<usize> {
    Some(match key {
        0x20 => 0,
        0x0d => {
            if extended {
                2
            } else {
                1
            }
        }
        0x25..=0x28 => 3 + usize::from(key - 0x25),
        0x7c..=0x87 => 7 + usize::from(key - 0x7c),
        _ => return None,
    })
}
impl Keyboard {
    pub fn open(generation: u64, keypad: bool, path: String, targets: [u32; 19]) -> Option<Self> {
        // Registration is per process. A managed owner has to detach first.
        let size = size_of::<Registration>() as u32;
        let mut items = [Registration::default(); 64];
        let mut len = items.len() as u32;
        let n = unsafe { GetRegisteredRawInputDevices(items.as_mut_ptr(), &mut len, size) };
        if n > len
            || n > 64
            || items[..n as usize]
                .iter()
                .any(|k| k.page == 1 && k.usage == 6)
        {
            return None;
        }
        let window =
            unsafe { CreateWindowExW(0, wide("STATIC").as_ptr(), 0, 0, 0, 0, 0, 0, -3, 0, 0, 0) };
        if window == 0 {
            return None;
        }
        let registration = Registration {
            page: 1,
            usage: 6,
            flags: 0x2100,
            target: window,
        };
        if unsafe { RegisterRawInputDevices(&registration, 1, size) } == 0 {
            unsafe {
                DestroyWindow(window);
            }
            return None;
        }
        let mut k = Self {
            generation,
            window,
            keypad_enabled: keypad,
            switch_id: path,
            buttons: Buttons {
                targets,
                ..Default::default()
            },
            revision: 0,
            changed: false,
        };
        k.scan(0);
        Some(k)
    }
    fn scan(&mut self, removed: isize) {
        let mut list = [Device::default(); 256];
        let mut len = 256;
        let count = unsafe {
            GetRawInputDeviceList(list.as_mut_ptr(), &mut len, size_of::<Device>() as u32)
        };
        let (mut pad, mut switch) = (0, 0);
        let (mut repeated, mut ambiguous) = (false, false);
        if count <= 256 {
            for entry in &list[..count as usize] {
                if entry.kind != KEYBOARD || entry.handle == removed {
                    continue;
                }
                let mut text = [0u16; 1024];
                let mut capacity = 1024;
                let n = unsafe {
                    GetRawInputDeviceInfoW(
                        entry.handle,
                        0x20000007,
                        text.as_mut_ptr(),
                        &mut capacity,
                    )
                };
                if n == 0 || n > 1024 {
                    continue;
                }
                let name = String::from_utf16_lossy(&text[..n as usize]);
                let name = name.trim_end_matches('\0');
                if name
                    .to_ascii_uppercase()
                    .starts_with(r"\\?\HID#VID_045E&PID_0B02&IG_00#")
                {
                    if self.keypad_enabled {
                        repeated |= pad != 0;
                        pad = entry.handle;
                    }
                } else if !self.switch_id.is_empty() && configured(name, &self.switch_id) {
                    ambiguous |= switch != 0;
                    switch = entry.handle;
                }
            }
        }
        if repeated {
            pad = 0;
        }
        if ambiguous {
            switch = 0;
        }
        if self.buttons.select(pad, switch) {
            self.revision = self.revision.wrapping_add(1);
        }
    }
}
impl Buttons {
    fn select(&mut self, pad: isize, switch: isize) -> bool {
        if pad == self.device && switch == self.switch {
            return false;
        }
        if pad != self.device {
            self.down = 0;
            self.taps = 0;
            self.device = pad;
        }
        if switch != self.switch {
            // Like GameSwitchInput.SetDevices, a key held through reconnect
            // cannot rearm on an OS repeat. Wait for that key's break.
            self.blocked |= self.held;
            self.held = 0;
            self.pressed = 0;
            self.switch = switch;
        }
        true
    }
    fn process(&mut self, event: &Packet, identify: impl FnOnce(isize, &Packet)) {
        let id = event.header.device;
        if id == 0 || event.header.kind != KEYBOARD {
            return;
        }
        let up = event.flags & 1 != 0;
        if !up && id != self.device {
            identify(id, event);
        }
        if id == self.device {
            let paddle = match event.key {
                0x6f => 1,
                0x6a => 2,
                0x6d => 4,
                0x6b => 8,
                _ => return,
            };
            if up {
                self.down &= !paddle;
            } else if self.down & paddle == 0 {
                self.down |= paddle;
                if !self.suppressed {
                    self.taps |= paddle;
                }
            }
        } else if id == self.switch
            && let Some(i) = index(event.key, event.flags & 2 != 0)
            && self.targets[i] != 0
        {
            let bit = 1u32 << i;
            if up {
                self.held &= !bit;
                self.blocked &= !bit;
            } else if self.held & bit == 0 {
                self.held |= bit;
                if self.suppressed {
                    self.blocked |= bit;
                } else if self.blocked & bit == 0 {
                    self.pressed |= bit;
                }
            }
        }
    }
    fn suppress(&mut self, suppressed: bool) {
        if suppressed != self.suppressed {
            self.suppressed = suppressed;
            self.pressed = 0;
            self.taps = 0;
            self.blocked |= self.held;
        }
    }
    fn sample(&mut self) -> (u8, u8, bool, u32) {
        let mut keys = (self.held | std::mem::take(&mut self.pressed)) & !self.blocked;
        let mut controls = 0;
        while keys != 0 {
            controls |= self.targets[keys.trailing_zeros() as usize];
            keys &= keys - 1;
        }
        (
            self.down,
            std::mem::take(&mut self.taps),
            self.switch != 0,
            if self.suppressed { 0 } else { controls },
        )
    }
}
impl Keyboard {
    pub fn sample(&mut self, suppressed: bool) -> (u8, u8, bool, u32) {
        self.buttons.suppress(suppressed);
        let mut msg = Message::default();
        self.changed = false;
        for _ in 0..128 {
            if unsafe { PeekMessageW(&mut msg, self.window, 0, 0, 1) } == 0 {
                break;
            }
            if msg.kind == 0xfe {
                self.scan(if msg.wparam == 2 { msg.lparam } else { 0 });
                self.changed = true;
            } else if msg.kind == 0xff {
                let mut packet = Packet::default();
                let mut size = size_of::<Packet>() as u32;
                if unsafe {
                    GetRawInputData(
                        msg.lparam,
                        0x10000003,
                        &mut packet,
                        &mut size,
                        size_of::<Header>() as u32,
                    )
                } == size_of::<Packet>() as u32
                {
                    self.buttons
                        .process(&packet, |id, event| detect(self.generation, id, event));
                }
            }
            unsafe {
                DispatchMessageW(&msg);
            }
        }
        self.buttons.sample()
    }
}
impl Drop for Keyboard {
    fn drop(&mut self) {
        let reg = Registration {
            page: 1,
            usage: 6,
            flags: 1,
            target: 0,
        };
        unsafe {
            RegisterRawInputDevices(&reg, 1, size_of::<Registration>() as u32);
            DestroyWindow(self.window);
        }
    }
}
