//! Windows x64 CUDA driver interop. No toolkit, system PATH changes or implicit CPU fallback.
use super::Result;
use crate::{
    engine::{invalid, state},
    platform::Library,
};
use std::sync::Arc;
use windows::{
    Win32::Graphics::{
        Direct3D11::ID3D11Buffer,
        Dxgi::{CreateDXGIFactory1, IDXGIAdapter, IDXGIFactory1},
    },
    core::Interface,
};

fn check(code: i32) -> Result<()> {
    if code == 0 {
        Ok(())
    } else {
        Err(state(&format!("CUDA driver returned {code}")))
    }
}
macro_rules! driver {
    ($($field:ident: $name:literal ($($arg:ty),*);)*)=>{
        struct Driver{_lib:Library,$($field:unsafe extern "system" fn($($arg),*)->i32,)*}
        impl Driver{
            fn load()->Result<(Self,i32)>{
                let lib=Library::system("nvcuda.dll").ok_or_else(||state("NVIDIA driver unavailable"))?;
                unsafe{
                    let driver=Driver{
                        $($field:lib.proc($name).ok_or_else(||state("CUDA driver entry point unavailable"))?,)*
                        _lib:lib
                    };
                    let mut device=0;
                    check((driver.init)(0))?;
                    check((driver.device)(&mut device,0))?;
                    Ok((driver,device))
                }
            }
        }
    }
}
driver! {
    init:c"cuInit"(u32);
    device:c"cuDeviceGet"(*mut i32,i32);
    d3d:c"cuD3D11GetDevice"(*mut i32,*mut std::ffi::c_void);
    retain:c"cuDevicePrimaryCtxRetain"(*mut isize,i32);
    release:c"cuDevicePrimaryCtxRelease_v2"(i32);
    get:c"cuCtxGetCurrent"(*mut isize);
    set:c"cuCtxSetCurrent"(isize);
    create:c"cuStreamCreate"(*mut isize,u32);
    destroy:c"cuStreamDestroy_v2"(isize);
    sync:c"cuStreamSynchronize"(isize);
    alloc:c"cuMemAlloc_v2"(*mut u64,usize);
    free:c"cuMemFree_v2"(u64);
    zero:c"cuMemsetD8Async"(u64,u8,usize,isize);
    copy:c"cuMemcpyDtoDAsync_v2"(u64,u64,usize,isize);
    register:c"cuGraphicsD3D11RegisterResource"(*mut isize,*mut std::ffi::c_void,u32);
    unregister:c"cuGraphicsUnregisterResource"(isize);
    map:c"cuGraphicsMapResources"(u32,*mut isize,isize);
    unmap:c"cuGraphicsUnmapResources"(u32,*mut isize,isize);
    pointer:c"cuGraphicsResourceGetMappedPointer_v2"(*mut u64,*mut usize,isize);
}
pub(crate) fn adapter() -> Result<IDXGIAdapter> {
    let (driver, id) = Driver::load()?;
    unsafe {
        let factory: IDXGIFactory1 =
            CreateDXGIFactory1().map_err(|_| state("No graphics adapter inventory"))?;
        for n in 0..32 {
            let Ok(a) = factory.EnumAdapters1(n) else {
                break;
            };
            let mut candidate = -1;
            if (driver.d3d)(&mut candidate, a.as_raw()) == 0 && candidate == id {
                return a
                    .cast()
                    .map_err(|_| state("CUDA adapter interface unavailable"));
            }
        }
    }
    Err(state("No capture adapter matches CUDA device zero"))
}
struct Context {
    driver: Driver,
    device: i32,
    handle: isize,
}
struct Current<'a> {
    driver: &'a Driver,
    previous: isize,
}
impl Context {
    fn enter(&self) -> Result<Current<'_>> {
        let mut previous = 0;
        unsafe {
            check((self.driver.get)(&mut previous))?;
            check((self.driver.set)(self.handle))?;
        }
        Ok(Current {
            driver: &self.driver,
            previous,
        })
    }
}
impl Drop for Current<'_> {
    fn drop(&mut self) {
        unsafe {
            (self.driver.set)(self.previous);
        }
    }
}
impl Drop for Context {
    fn drop(&mut self) {
        unsafe {
            (self.driver.release)(self.device);
        }
    }
}
pub(super) struct Registration {
    ctx: Arc<Context>,
    handle: isize,
    _buffer: ID3D11Buffer,
}
impl Drop for Registration {
    fn drop(&mut self) {
        if let Ok(_scope) = self.ctx.enter() {
            unsafe {
                (self.ctx.driver.unregister)(self.handle);
            }
        }
    }
}
pub(super) struct Memory {
    ctx: Arc<Context>,
    stream: isize,
    frame: usize,
    pub bytes: usize,
    pub input: u64,
    scratch: u64,
}
impl Memory {
    pub fn new(length: usize, count: usize) -> Result<Self> {
        let frame = length.checked_mul(4).ok_or_else(|| invalid("CUDA frame"))?;
        let bytes = frame
            .checked_mul(count)
            .filter(|&n| n > 0 && n <= 64 * 1024 * 1024)
            .ok_or_else(|| invalid("CUDA history"))?;
        if !(2..=16).contains(&count) {
            return Err(invalid("CUDA history count"));
        }
        let (driver, device) = Driver::load()?;
        unsafe {
            let mut handle = 0;
            check((driver.retain)(&mut handle, device))?;
            let ctx = Arc::new(Context {
                driver,
                device,
                handle,
            });
            let mut memory = Self {
                ctx: ctx.clone(),
                stream: 0,
                frame,
                bytes,
                input: 0,
                scratch: 0,
            };
            let _scope = ctx.enter()?;
            let d = &ctx.driver;
            check((d.create)(&mut memory.stream, 1))?;
            check((d.alloc)(&mut memory.input, bytes))?;
            check((d.alloc)(&mut memory.scratch, bytes - frame))?;
            check((d.zero)(memory.input, 0, bytes, memory.stream))?;
            check((d.sync)(memory.stream))?;
            Ok(memory)
        }
    }
    pub fn register(&self, buffer: &ID3D11Buffer) -> Result<Registration> {
        let _scope = self.ctx.enter()?;
        let mut handle = 0;
        check(unsafe { (self.ctx.driver.register)(&mut handle, buffer.as_raw(), 0) })?;
        Ok(Registration {
            ctx: self.ctx.clone(),
            handle,
            _buffer: buffer.clone(),
        })
    }
    pub fn store(&self, slot: &Registration, index: usize, shift: bool) -> Result<()> {
        if !Arc::ptr_eq(&slot.ctx, &self.ctx) || index >= self.bytes / self.frame {
            return Err(invalid("CUDA slot"));
        }
        let _scope = self.ctx.enter()?;
        let d = &self.ctx.driver;
        let mut resource = slot.handle;
        let stream = self.stream;
        unsafe {
            check((d.map)(1, &mut resource, stream))?;
            let result = (|| {
                let (mut src, mut n) = (0, 0);
                check((d.pointer)(&mut src, &mut n, resource))?;
                if n < self.frame || src == 0 {
                    return Err(invalid("CUDA RGB allocation"));
                }
                if shift {
                    // CUDA copies must not overlap.
                    check((d.copy)(
                        self.scratch,
                        self.input + self.frame as u64,
                        self.bytes - self.frame,
                        stream,
                    ))?;
                    check((d.copy)(
                        self.input,
                        self.scratch,
                        self.bytes - self.frame,
                        stream,
                    ))?;
                }
                check((d.copy)(
                    self.input + (index * self.frame) as u64,
                    src,
                    self.frame,
                    stream,
                ))
            })();
            let unmap = check((d.unmap)(1, &mut resource, stream));
            let sync = check((d.sync)(stream));
            result.and(unmap).and(sync)
        }
    }
}
impl Drop for Memory {
    fn drop(&mut self) {
        if let Ok(_scope) = self.ctx.enter() {
            let d = &self.ctx.driver;
            unsafe {
                if self.stream != 0 {
                    (d.sync)(self.stream);
                }
                if self.scratch != 0 {
                    (d.free)(self.scratch);
                }
                if self.input != 0 {
                    (d.free)(self.input);
                }
                if self.stream != 0 {
                    (d.destroy)(self.stream);
                }
            }
        }
    }
}
