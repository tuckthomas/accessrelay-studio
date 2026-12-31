//! GameInput v4 (redistributable) and Windows inbox v0. Slots follow GameInputBackground.cs.
//! Device callbacks own their COM references, and never dereference a stale host context.
use super::{Hardware, Pad};
use crate::platform::{Handle, Library};
use std::{
    collections::HashMap,
    panic::catch_unwind,
    sync::{
        Arc, Mutex, OnceLock, Weak,
        atomic::{AtomicUsize, Ordering},
    },
};
use windows::core::GUID;

const GAMEPAD: u32 = 0x40000;
const V0: GUID = GUID::from_u128(0x11be2a7e_4254_445a_9c09_ffc40f006918);
const V4: GUID = GUID::from_u128(0xf2daae4c_4d21_4250_8953_4f791e6279ab);
type Pointer = usize;
struct Object(Pointer);
impl Object {
    unsafe fn method<T: Copy>(&self, i: usize) -> T {
        let vtable = unsafe { *(self.0 as *const *const usize) };
        let p = unsafe { *vtable.add(i) };
        debug_assert_eq!(size_of::<T>(), size_of::<usize>());
        unsafe { std::mem::transmute_copy(&p) }
    }
    fn retain(ptr: Pointer) -> Self {
        let obj = Self(ptr);
        unsafe {
            obj.method::<unsafe extern "system" fn(Pointer) -> u32>(1)(ptr);
        }
        obj
    }
}
impl Drop for Object {
    fn drop(&mut self) {
        unsafe {
            self.method::<unsafe extern "system" fn(Pointer) -> u32>(2)(self.0);
        }
    }
}
#[repr(C)]
#[derive(Default)]
struct State {
    buttons: u32,
    lt: f32,
    rt: f32,
    lx: f32,
    ly: f32,
    rx: f32,
    ry: f32,
}
impl State {
    fn pad(&self) -> Option<Pad> {
        if ![self.lt, self.rt, self.lx, self.ly, self.rx, self.ry]
            .into_iter()
            .all(f32::is_finite)
        {
            return None;
        }
        let trigger = |t: f32| (f64::from(t.clamp(0., 1.)) * 255.).round_ties_even() as u8;
        let axis = |v: f32| {
            (f64::from(v.clamp(-1., 1.)) * if v < 0. { 32768. } else { 32767. }).round_ties_even()
                as i16
        };
        let b = self.buttons as u16;
        Some(Pad {
            buttons: ((b & 3) << 4)
                | ((b & 0x3c) << 10)
                | ((b & 0x3c0) >> 6)
                | ((b & 0xc00) >> 2)
                | ((b & 0x3000) >> 6),
            lt: trigger(self.lt),
            rt: trigger(self.rt),
            lx: axis(self.lx),
            ly: axis(self.ly),
            rx: axis(self.rx),
            ry: axis(self.ry),
        })
    }
}
fn paddles(b: u32) -> u8 {
    let bits = (b >> 26) as u8;
    (bits & 9) | ((bits & 2) << 1) | ((bits & 4) >> 1)
}
struct Device {
    object: Object,
    id: Hardware,
    paddles: bool,
}
struct Registry {
    devices: Mutex<Vec<Arc<Device>>>,
    changes: AtomicUsize,
    wake: Arc<Handle>,
    _dll: Arc<Library>,
}
static IDS: AtomicUsize = AtomicUsize::new(1);
static CALLBACKS: OnceLock<Mutex<HashMap<usize, Weak<Registry>>>> = OnceLock::new();

fn changed(key: usize, ptr: Pointer, connected: bool, redist: bool) {
    if ptr == 0 {
        return;
    }
    let table = CALLBACKS.get_or_init(Default::default);
    let Some(reg) = table.lock().ok().and_then(|t| t.get(&key)?.upgrade()) else {
        return;
    };
    let Ok(mut devices) = reg.devices.lock() else {
        return;
    };
    if !connected {
        devices.retain(|d| d.object.0 != ptr);
    } else if devices.len() < 64 && !devices.iter().any(|d| d.object.0 == ptr) {
        let object = Object::retain(ptr);
        let (id, has) = unsafe {
            if redist {
                type Identifier = unsafe extern "system" fn(Pointer) -> u16;
                let mut info = [0u32; 64];
                let ok = object.method::<unsafe extern "system" fn(Pointer, *mut u32) -> u8>(32)(
                    ptr,
                    info.as_mut_ptr(),
                ) != 0;
                (
                    Hardware {
                        vendor: object.method::<Identifier>(3)(ptr),
                        product: object.method::<Identifier>(4)(ptr),
                    },
                    ok && paddles(info[0]) != 0,
                )
            } else {
                let p = object.method::<unsafe extern "system" fn(Pointer) -> *const u32>(3)(ptr);
                if p.is_null() || *p < 8 {
                    return;
                }
                let ids = *p.add(1);
                (
                    Hardware {
                        vendor: ids as u16,
                        product: (ids >> 16) as u16,
                    },
                    false,
                )
            }
        };
        devices.push(Arc::new(Device {
            object,
            id,
            paddles: has,
        }));
    }
    reg.changes.fetch_add(1, Ordering::Release);
    reg.wake.signal();
}
extern "system" fn v4_change(_: u64, key: usize, kind: u32, device: Pointer) {
    if kind <= 1 {
        let _ = catch_unwind(|| changed(key, device, kind == 0, true));
    }
}
extern "system" fn v0_change(_: u64, key: usize, device: Pointer, _: u64, state: u32, _: u32) {
    let _ = catch_unwind(|| changed(key, device, state & 1 != 0, false));
}
pub(super) struct GameInput {
    input: Object,
    registry: Arc<Registry>,
    key: usize,
    token: u64,
    redist: bool,
}
impl GameInput {
    pub fn open(wake: Arc<Handle>) -> Option<Self> {
        unsafe { Self::create(true, wake.clone()).or_else(|| Self::create(false, wake)) }
    }
    unsafe fn create(redist: bool, wake: Arc<Handle>) -> Option<Self> {
        let dll = Arc::new(Library::system(if redist {
            "GameInputRedist.dll"
        } else {
            "GameInput.dll"
        })?);
        let mut ptr = 0;
        unsafe {
            if redist {
                let create = dll
                    .proc::<unsafe extern "system" fn(*const GUID, *mut Pointer) -> i32>(
                        c"GameInputInitialize",
                    )?;
                if create(&V4, &mut ptr) < 0 || ptr == 0 {
                    return None;
                }
            } else {
                let create =
                    dll.proc::<unsafe extern "system" fn(*mut Pointer) -> i32>(c"GameInputCreate")?;
                let mut initial = 0;
                if create(&mut initial) < 0 || initial == 0 {
                    return None;
                }
                let obj = Object(initial);
                let query = obj
                    .method::<unsafe extern "system" fn(Pointer, *const GUID, *mut Pointer) -> i32>(
                        0,
                    );
                if query(initial, &V0, &mut ptr) < 0 || ptr == 0 {
                    return None;
                }
            }
            let input = Object(ptr);
            let key = IDS.fetch_add(1, Ordering::Relaxed);
            let registry = Arc::new(Registry {
                devices: Mutex::new(Vec::new()),
                changes: AtomicUsize::new(0),
                wake,
                _dll: dll,
            });
            let table = CALLBACKS.get_or_init(Default::default);
            table.lock().ok()?.insert(key, Arc::downgrade(&registry));
            let mut token = 0;
            let status = if redist {
                input.method::<unsafe extern "system" fn(Pointer, u8)>(13)(ptr, 1);
                type Register = unsafe extern "system" fn(
                    Pointer,
                    Pointer,
                    u32,
                    usize,
                    extern "system" fn(u64, usize, u32, Pointer),
                    *mut u64,
                ) -> i32;
                input.method::<Register>(8)(ptr, 0, GAMEPAD, key, v4_change, &mut token)
            } else {
                input.method::<unsafe extern "system" fn(Pointer, u32)>(21)(ptr, 0);
                type Register = unsafe extern "system" fn(
                    Pointer,
                    Pointer,
                    u32,
                    u32,
                    u32,
                    usize,
                    extern "system" fn(u64, usize, Pointer, u64, u32, u32),
                    *mut u64,
                ) -> i32;
                input.method::<Register>(9)(ptr, 0, GAMEPAD, 1, 2, key, v0_change, &mut token)
            };
            if status < 0 {
                table.lock().ok()?.remove(&key);
                drop(input);
                return None;
            }
            Some(Self {
                input,
                registry,
                key,
                token,
                redist,
            })
        }
    }
    pub fn revision(&self) -> usize {
        self.registry.changes.load(Ordering::Acquire)
    }
    pub fn read(&self, id: Hardware) -> Option<(Pad, u8, usize)> {
        let selected = {
            let devices = self.registry.devices.lock().ok()?;
            let mut matches = devices.iter().filter(|d| d.id == id);
            let selected = matches.next()?.clone();
            if matches.next().is_some() {
                return None;
            }
            selected
        };
        let device = &selected.object;
        let mut raw = 0;
        unsafe {
            if self.redist {
                if device.method::<unsafe extern "system" fn(Pointer) -> u8>(43)(device.0) == 0 {
                    return None;
                }
            } else if device.method::<unsafe extern "system" fn(Pointer) -> u32>(4)(device.0) & 1
                == 0
            {
                return None;
            }
            let read = self.input.method::<unsafe extern "system" fn(
                Pointer,
                u32,
                Pointer,
                *mut Pointer,
            ) -> i32>(4);
            if read(self.input.0, GAMEPAD, device.0, &mut raw) < 0 || raw == 0 {
                return None;
            }
            let reading = Object(raw);
            let get = reading.method::<unsafe extern "system" fn(Pointer, *mut State) -> u8>(
                if self.redist { 18 } else { 22 },
            );
            let mut state = State::default();
            if get(raw, &mut state) == 0 {
                return None;
            }
            Some((
                state.pad()?,
                if selected.paddles {
                    paddles(state.buttons)
                } else {
                    0
                },
                device.0,
            ))
        }
    }
}
impl Drop for GameInput {
    fn drop(&mut self) {
        if let Some(table) = CALLBACKS.get()
            && let Ok(mut lock) = table.lock()
        {
            lock.remove(&self.key);
        }
        unsafe {
            if self.redist {
                self.input
                    .method::<unsafe extern "system" fn(Pointer, u64) -> u8>(9)(
                    self.input.0,
                    self.token,
                );
            } else {
                self.input
                    .method::<unsafe extern "system" fn(Pointer, u64)>(12)(
                    self.input.0,
                    self.token,
                );
                self.input
                    .method::<unsafe extern "system" fn(Pointer, u64, u64) -> u8>(13)(
                    self.input.0,
                    self.token,
                    1_000_000,
                );
            }
        }
    }
}
