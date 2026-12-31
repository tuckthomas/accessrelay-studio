//! Win64 handles used by the engine workers. No process-wide DLL search path or timer changes.
use std::{
    ffi::{CStr, OsStr, c_void},
    os::windows::ffi::OsStrExt,
    path::Path,
};

#[link(name = "kernel32")]
unsafe extern "system" {
    fn LoadLibraryExW(name: *const u16, file: isize, flags: u32) -> isize;
    fn GetProcAddress(module: isize, name: *const i8) -> *const c_void;
    fn FreeLibrary(module: isize) -> i32;
    fn CreateEventW(security: usize, manual: i32, initial: i32, name: usize) -> isize;
    fn SetEvent(handle: isize) -> i32;
    fn ResetEvent(handle: isize) -> i32;
    fn CloseHandle(handle: isize) -> i32;
    fn CreateWaitableTimerExW(security: usize, name: usize, flags: u32, access: u32) -> isize;
    fn SetWaitableTimerEx(
        timer: isize,
        due: *const i64,
        period: i32,
        callback: usize,
        arg: usize,
        context: usize,
        slack: u32,
    ) -> i32;
    fn WaitForMultipleObjects(count: u32, handles: *const isize, all: i32, timeout: u32) -> u32;
    fn WaitForSingleObject(handle: isize, timeout: u32) -> u32;
}
pub fn wide(s: impl AsRef<OsStr>) -> Vec<u16> {
    s.as_ref().encode_wide().chain(Some(0)).collect()
}
pub struct Library(isize);
impl Library {
    pub fn system(name: &'static str) -> Option<Self> {
        if name.contains([':', '/', '\\']) {
            return None;
        }
        Self::load(&wide(name), 0x800)
    }
    pub fn bundled(path: &Path) -> Option<Self> {
        if !path.is_absolute() || !path.is_file() {
            return None;
        }
        Self::load(&wide(path), 0x900)
    }
    fn load(name: &[u16], flags: u32) -> Option<Self> {
        if name[..name.len() - 1].contains(&0) {
            return None;
        }
        let module = unsafe { LoadLibraryExW(name.as_ptr(), 0, flags) };
        (module != 0).then(|| Self(module))
    }
    /// # Safety
    /// T must match the exported function's calling convention and signature. Keep the module loaded.
    pub unsafe fn proc<T: Copy>(&self, name: &CStr) -> Option<T> {
        let ptr = unsafe { GetProcAddress(self.0, name.as_ptr()) };
        if ptr.is_null() || size_of::<T>() != size_of::<usize>() {
            return None;
        }
        Some(unsafe { std::mem::transmute_copy(&ptr) })
    }
}
impl Drop for Library {
    fn drop(&mut self) {
        unsafe {
            FreeLibrary(self.0);
        }
    }
}

pub struct Handle(pub isize);
impl Handle {
    pub fn new(h: isize) -> Option<Self> {
        (h != 0 && h != -1).then(|| Self(h))
    }
    pub fn event(manual: bool) -> Option<Self> {
        Self::new(unsafe { CreateEventW(0, manual as i32, 0, 0) })
    }
    pub fn signal(&self) {
        unsafe {
            SetEvent(self.0);
        }
    }
    pub fn reset(&self) {
        unsafe {
            ResetEvent(self.0);
        }
    }
    pub fn wait(&self, ms: u32) -> bool {
        unsafe { WaitForSingleObject(self.0, ms) == 0 }
    }
}
impl Drop for Handle {
    fn drop(&mut self) {
        unsafe {
            CloseHandle(self.0);
        }
    }
}

pub struct Timer {
    handle: Handle,
    hz: i64,
}
impl Timer {
    pub fn new(hz: i64) -> Option<Self> {
        // Windows 10 high-resolution waitable timer, followed by a standard timer on older hosts.
        let handle = [2, 0].into_iter().find_map(|flags| {
            Handle::new(unsafe { CreateWaitableTimerExW(0, 0, flags, 0x0010_0002) })
        })?;
        Some(Self { handle, hz })
    }
    pub fn wait(&self, wake: &Handle, now: i64, deadline: i64) -> bool {
        if deadline <= now {
            return true;
        }
        let delta = deadline.saturating_sub(now);
        let due = -((i128::from(delta) * 10_000_000 + i128::from(self.hz - 1))
            / i128::from(self.hz))
        .clamp(1, i128::from(i64::MAX)) as i64;
        let handles = [wake.0, self.handle.0];
        unsafe {
            if SetWaitableTimerEx(self.handle.0, &due, 0, 0, 0, 0, 0) == 0 {
                return false;
            }
            WaitForMultipleObjects(2, handles.as_ptr(), 0, u32::MAX) < 2
        }
    }
}

impl Library {
    /// # Safety
    /// The ordinal and type must match the specific system library and edition.
    pub unsafe fn ordinal<T: Copy>(&self, ordinal: u16) -> Option<T> {
        let ptr = unsafe { GetProcAddress(self.0, usize::from(ordinal) as *const i8) };
        if ptr.is_null() || size_of::<T>() != size_of::<usize>() {
            return None;
        }
        Some(unsafe { std::mem::transmute_copy(&ptr) })
    }
}

#[link(name = "runtimeobject")]
unsafe extern "system" {
    fn RoInitialize(kind: u32) -> i32;
    fn RoUninitialize();
}
/// Initialize a dedicated worker thread. Release WinRT objects before leaving the apartment.
pub struct Apartment(std::marker::PhantomData<*mut ()>);
impl Apartment {
    pub fn mta() -> Option<Self> {
        (unsafe { RoInitialize(1) } >= 0).then(|| Self(std::marker::PhantomData))
    }
}
impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe {
            RoUninitialize();
        }
    }
}
