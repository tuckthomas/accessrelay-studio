//! Overlapped reads stay on the device thread. Cancel and drain every request before releasing memory.
use super::{Binding, Hardware, Pad, inventory};
use crate::platform::{Handle, wide};
use std::ptr;
#[repr(C)]
#[derive(Default)]
struct Overlapped {
    status: usize,
    count: usize,
    offset: u64,
    event: isize,
}
#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateFileW(
        file: *const u16,
        access: u32,
        share: u32,
        security: usize,
        creation: u32,
        flags: u32,
        template: usize,
    ) -> isize;
    fn ReadFile(
        handle: isize,
        buffer: *mut u8,
        count: u32,
        read: *mut u32,
        overlap: *mut Overlapped,
    ) -> i32;
    fn DeviceIoControl(
        handle: isize,
        code: u32,
        input: usize,
        size: u32,
        out: usize,
        capacity: u32,
        done: usize,
        overlap: *mut Overlapped,
    ) -> i32;
    fn GetLastError() -> u32;
    fn CancelIoEx(handle: isize, overlap: *mut Overlapped) -> i32;
    fn GetOverlappedResult(
        handle: isize,
        overlap: *mut Overlapped,
        read: *mut u32,
        wait: i32,
    ) -> i32;
}
#[link(name = "hid")]
unsafe extern "system" {
    fn HidD_GetPreparsedData(device: isize, data: *mut isize) -> u8;
    fn HidD_FreePreparsedData(data: isize) -> u8;
    fn HidP_GetCaps(data: isize, caps: *mut u16) -> i32;
    fn HidP_GetValueCaps(kind: i32, caps: *mut ValueCaps, count: *mut u16, data: isize) -> i32;
    fn HidP_GetUsages(
        kind: i32,
        page: u16,
        collection: u16,
        list: *mut u16,
        count: *mut u32,
        data: isize,
        report: *const u8,
        bytes: u32,
    ) -> i32;
    fn HidP_GetUsageValue(
        kind: i32,
        page: u16,
        collection: u16,
        usage: u16,
        value: *mut u32,
        data: isize,
        report: *const u8,
        bytes: u32,
    ) -> i32;
}
const OK: i32 = 0x110000;
#[repr(C)]
#[derive(Default, Clone, Copy)]
struct ValueCaps {
    page: u16,
    header: [u16; 15],
    unit_exp: u32,
    units: u32,
    min: i32,
    max: i32,
    physical: [i32; 2],
    usage: u16,
    rest: [u16; 7],
}
struct Data(isize);
impl Drop for Data {
    fn drop(&mut self) {
        unsafe {
            HidD_FreePreparsedData(self.0);
        }
    }
}

fn file(path: &str, flags: u32) -> Option<Handle> {
    let path = wide(path);
    Handle::new(unsafe { CreateFileW(path.as_ptr(), flags, 3, 0, 3, 0x40000000, 0) })
}
struct Read {
    overlap: Box<Overlapped>,
    event: Handle,
    pending: bool,
    buf: Box<[u8]>,
}
impl Read {
    fn new(size: usize) -> Option<Self> {
        let event = Handle::event(true)?;
        Some(Self {
            overlap: Box::new(Overlapped::default()),
            event,
            pending: false,
            buf: vec![0; size].into_boxed_slice(),
        })
    }
    fn queue(&mut self, h: isize) -> bool {
        self.event.reset();
        *self.overlap = Overlapped {
            event: self.event.0,
            ..Default::default()
        };
        unsafe {
            let ok = if self.buf.is_empty() {
                // Listen for controller arrival records. No controller state is written.
                DeviceIoControl(h, 0x40001cd0, 0, 0, 0, 0, 0, self.overlap.as_mut())
            } else {
                ReadFile(
                    h,
                    self.buf.as_mut_ptr(),
                    self.buf.len() as u32,
                    ptr::null_mut(),
                    self.overlap.as_mut(),
                )
            };
            self.pending = ok != 0 || GetLastError() == 997;
        }
        self.pending
    }
    fn take(&mut self, h: isize) -> Result<Option<&[u8]>, ()> {
        if !self.event.wait(0) {
            return Ok(None);
        }
        let mut bytes = 0;
        if unsafe { GetOverlappedResult(h, self.overlap.as_mut(), &mut bytes, 0) } == 0 {
            return Err(());
        }
        self.pending = false;
        self.buf.get(..bytes as usize).map(Some).ok_or(())
    }
}
struct Reader {
    file: Handle,
    slots: Vec<Read>,
    next: usize,
}
impl Reader {
    fn open(file: Handle, size: usize, count: usize, announce: bool) -> Option<Self> {
        let mut r = Self {
            file,
            slots: Vec::with_capacity(count + 1),
            next: 0,
        };
        for i in 0..count + usize::from(announce) {
            let mut slot = Read::new(if i == count { 0 } else { size })?;
            if !slot.queue(r.file.0) {
                return None;
            }
            r.slots.push(slot);
        }
        Some(r)
    }
    fn drain(&mut self, n: usize, mut parse: impl FnMut(&[u8])) -> Result<(), ()> {
        for _ in 0..32 {
            let slot = &mut self.slots[self.next];
            let Some(report) = slot.take(self.file.0)? else {
                break;
            };
            parse(report);
            if !slot.queue(self.file.0) {
                return Err(());
            }
            self.next = (self.next + 1) % n;
        }
        Ok(())
    }
}
impl Drop for Reader {
    fn drop(&mut self) {
        unsafe {
            CancelIoEx(self.file.0, ptr::null_mut());
            for slot in &mut self.slots {
                if slot.pending {
                    let mut n = 0;
                    GetOverlappedResult(self.file.0, slot.overlap.as_mut(), &mut n, 1);
                }
            }
        }
    }
}
pub(super) struct Hid {
    reader: Reader,
    data: Data,
    unsigned: bool,
    latest: Option<Pad>,
    size: usize,
}
impl Hid {
    pub fn open(binding: &Binding) -> Option<Self> {
        inventory::interfaces(binding)
            .iter()
            .find_map(|path| Self::from_path(path))
    }
    fn from_path(path: &str) -> Option<Self> {
        let device = file(path, 0x80000000)?;
        let mut pp = 0;
        if unsafe { HidD_GetPreparsedData(device.0, &mut pp) } == 0 || pp == 0 {
            return None;
        }
        let data = Data(pp);
        let mut caps = [0u16; 32];
        if unsafe { HidP_GetCaps(pp, caps.as_mut_ptr()) } != OK
            || caps[0] != 5
            || caps[1] != 1
            || !(1..=4096).contains(&caps[2])
        {
            return None;
        }
        let mut count = caps[24];
        let unsigned = if (1..=1024).contains(&count) {
            let mut info = vec![ValueCaps::default(); count as usize];
            (unsafe { HidP_GetValueCaps(0, info.as_mut_ptr(), &mut count, pp) } == OK)
                && info.iter().take(count as usize).any(|c| {
                    c.page == 1
                        && matches!(c.usage, 0x30 | 0x31 | 0x33 | 0x34)
                        && c.min >= 0
                        && c.max >= 255
                })
        } else {
            false
        };
        let size = caps[2] as usize;
        Some(Self {
            reader: Reader::open(device, size, 2, false)?,
            data,
            unsigned,
            latest: None,
            size,
        })
    }
    pub fn poll(&mut self) -> Result<Option<Pad>, ()> {
        self.reader.drain(2, |report| {
            if report.len() == self.size
                && (!self.unsigned || report.iter().any(|&b| b != 0))
                && let Some(p) = parse(self.data.0, report)
            {
                self.latest = Some(p);
            }
        })?;
        Ok(self.latest)
    }
}
fn parse(data: isize, report: &[u8]) -> Option<Pad> {
    let mut keys = [0u16; 64];
    let mut count = 64;
    let bytes = report.len() as u32;
    let status = unsafe {
        HidP_GetUsages(
            0,
            9,
            0,
            keys.as_mut_ptr(),
            &mut count,
            data,
            report.as_ptr(),
            bytes,
        )
    };
    if status != OK && status != 0x110002 {
        return None;
    }
    let mut buttons = 0u16;
    const MASKS: [u16; 11] = [
        0, 0x1000, 0x2000, 0x4000, 0x8000, 0x100, 0x200, 0x20, 0x10, 0x40, 0x80,
    ];
    for &k in keys.iter().take(count as usize) {
        buttons |= MASKS.get(k as usize).copied().unwrap_or(0);
    }
    let get = |usage: u16| {
        let mut value = 0;
        (unsafe { HidP_GetUsageValue(0, 1, 0, usage, &mut value, data, report.as_ptr(), bytes) }
            == OK)
            .then_some(value)
    };
    buttons |= [0u16, 1, 9, 8, 10, 2, 6, 4, 5]
        .get(get(0x39).unwrap_or_default() as usize)
        .copied()
        .unwrap_or(0);
    let axis = |usage, sign: i32| {
        ((get(usage).unwrap_or(32768).min(65535) as i32 - 32768) * sign).clamp(-32768, 32767) as i16
    };
    let z = get(0x32).unwrap_or(32768).min(65535) as i32 - 32768;
    Some(Pad {
        buttons,
        lx: axis(0x30, 1),
        ly: axis(0x31, -1),
        rx: axis(0x33, 1),
        ry: axis(0x34, -1),
        lt: (z >> 7).clamp(0, 255) as u8,
        rt: ((-z) >> 7).clamp(0, 255) as u8,
    })
}

#[derive(Clone, Copy, Default)]
struct DriverPad {
    hardware: Hardware,
    held: u8,
    pressed: u8,
    profile: bool,
}
pub(super) struct Driver {
    reader: Reader,
    pads: std::collections::HashMap<u64, DriverPad>,
}
impl Driver {
    pub fn open() -> Option<Self> {
        Some(Self {
            reader: Reader::open(file(r"\\.\XboxGIP", 0xc0000000)?, 4096, 8, true)?,
            pads: Default::default(),
        })
    }
    pub fn refresh(&mut self) -> Result<(), ()> {
        let pads = &mut self.pads;
        self.reader.drain(8, |packet| {
            if packet.len() < 20 || packet[9] & 15 != 0 {
                return;
            }
            let id = u64::from_le_bytes(packet[..8].try_into().unwrap());
            let length = u32::from_le_bytes(packet[12..16].try_into().unwrap()) as usize;
            let Some(payload) = packet[20..].get(..length) else {
                return;
            };
            match packet[8] {
                2 if length >= 12 && pads.len() < 32 => {
                    let hardware = Hardware {
                        vendor: u16::from_le_bytes([payload[8], payload[9]]),
                        product: u16::from_le_bytes([payload[10], payload[11]]),
                    };
                    pads.insert(
                        id,
                        DriverPad {
                            hardware,
                            ..Default::default()
                        },
                    );
                }
                0xe0 if payload.first() == Some(&0) => {
                    if let Some(p) = pads.get_mut(&id) {
                        p.held = 0;
                        p.pressed = 0;
                    }
                }
                0x20 => {
                    if let Some(p) = pads.get_mut(&id)
                        && let Some((held, profile)) = driver_bits(payload)
                    {
                        p.profile = profile;
                        p.pressed |= held & !p.held;
                        p.held = held;
                        if profile {
                            p.pressed = 0;
                        }
                    }
                }
                _ => {}
            }
        })
    }
    pub fn sample(&mut self, hardware: Hardware) -> Option<(u8, u8, bool)> {
        let mut matches = self.pads.values_mut().filter(|p| p.hardware == hardware);
        let p = matches.next()?;
        if matches.next().is_some() {
            return None;
        }
        Some((p.held, std::mem::take(&mut p.pressed), p.profile))
    }
}
fn driver_bits(report: &[u8]) -> Option<(u8, bool)> {
    let (offset, profile) = match report.len() {
        34 => (14, report[15] != 0),
        46 => (18, report[19] != 0),
        47 => (14, report[20] != 0),
        29 => (28, report[..2] != report[14..16]),
        _ => return None,
    };
    if profile {
        return Some((0, true));
    }
    let b = report[offset] & 15;
    // Series 1 is ordered left/right by size. Series 2 groups right then left.
    Some((
        if report.len() == 29 {
            b
        } else {
            ((b & 1) << 1) | ((b & 2) << 2) | ((b & 4) >> 2) | ((b & 8) >> 1)
        },
        false,
    ))
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn mapped_profiles_leave_no_direct_pressed_bits() {
        let mut report = [0u8; 34];
        report[14] = 4;
        assert_eq!(driver_bits(&report), Some((1, false)));
        report[15] = 1;
        assert_eq!(driver_bits(&report), Some((0, true)));
        assert_eq!(driver_bits(&report[..11]), None);
        assert_eq!(size_of::<ValueCaps>(), 72);
    }
}
