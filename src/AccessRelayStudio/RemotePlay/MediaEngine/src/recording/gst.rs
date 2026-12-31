//! GStreamer is initialized once by Studio at setup. Only recorder threads own pipelines.
//! Caps and paths are properties and never interpolated into a pipeline description.
use crate::{platform::Library, vision::frame::Frame};
use std::{
    ffi::{CString, c_char, c_void},
    io::{Error, Result},
    path::Path,
    ptr::null_mut,
    sync::Arc,
};
use windows::core::Interface;

type P = *mut c_void;
type Name = *const c_char;
const MAX_PACKET: usize = 32 << 20;
pub const NS: u64 = 1_000_000_000 / 60;
const EOS: u32 = 1;
const ERROR: u32 = 2;

// GstMiniObject, GstBuffer and GstMessage public ABI, x64 MSVC.
#[repr(C)]
struct Mini {
    ty: usize,
    refs: i32,
    lock: i32,
    flags: u32,
    copy: P,
    dispose: P,
    free: P,
    private: u32,
    data: P,
}
#[repr(C)]
struct Buffer {
    mini: Mini,
    pool: P,
    pts: u64,
    dts: u64,
    duration: u64,
}
const _: () = assert!(std::mem::offset_of!(Buffer, pts) == 72);
fn library(root: &Path, name: &str) -> Result<Library> {
    Library::bundled(&root.join(name))
        .ok_or_else(|| Error::other(format!("Missing recording component {name}")))
}
struct Modules {
    gst: Library,
    app: Library,
    d3d: Library,
    glib: Library,
}
macro_rules! imports {
    ($($name:ident => $module:ident($($a:ty),*) $(-> $r:ty)?;)+) => {
        struct Api { $( $name:unsafe extern "C" fn($($a),*) $(-> $r)?, )+
            _libs:Modules }
        impl Api {
            fn load(root:&Path)->Result<Self>{
                let gst=library(root,"gstreamer-1.0-0.dll")?;
                let app=library(root,"gstapp-1.0-0.dll")?;
                let d3d=library(root,"gstd3d11-1.0-0.dll")?;
                let glib=library(root,"glib-2.0-0.dll")?;
                let modules=Modules{gst,app,d3d,glib};
                macro_rules! bind {
                    ($lib:expr,$func:ident) => {{
                        let symbol=std::ffi::CStr::from_bytes_with_nul(concat!(stringify!($func),"\0").as_bytes()).unwrap();
                        unsafe{$lib.proc(symbol)}.ok_or_else(||Error::other(concat!("Unavailable recording API ",stringify!($func))))?
                    }}
                }
                Ok(Self{$($name:bind!(modules.$module,$name),)+ _libs:modules})
            }
        }
    }
}
imports! {
    gst_parse_launch=>gst(Name,*mut P)->P;
    gst_bin_get_by_name=>gst(P,Name)->P;
    gst_element_get_bus=>gst(P)->P;
    gst_element_set_state=>gst(P,i32)->i32;
    gst_element_set_context=>gst(P,P);
    gst_util_set_object_arg=>gst(P,Name,Name);
    gst_mini_object_unref=>gst(P);
    gst_object_unref=>gst(P);
    gst_buffer_new=>gst()->P;
    gst_buffer_new_allocate=>gst(P,usize,P)->P;
    gst_buffer_fill=>gst(P,usize,*const u8,usize)->usize;
    gst_buffer_get_size=>gst(P)->usize;
    gst_buffer_extract=>gst(P,usize,*mut u8,usize)->usize;
    gst_buffer_append_memory=>gst(P,P);
    gst_sample_get_buffer=>gst(P)->P;
    gst_bus_timed_pop_filtered=>gst(P,u64,u32)->P;
    gst_app_src_push_buffer=>app(P,P)->i32;
    gst_app_src_get_current_level_bytes=>app(P)->u64;
    gst_app_src_get_current_level_buffers=>app(P)->u64;
    gst_app_src_end_of_stream=>app(P)->i32;
    gst_app_sink_try_pull_sample=>app(P,u64)->P;
    gst_d3d11_device_new_wrapped=>d3d(P)->P;
    gst_d3d11_context_new=>d3d(P)->P;
    gst_d3d11_allocator_alloc_wrapped=>d3d(P,P,P,usize,P,unsafe extern "C" fn(P))->P;
    g_error_free=>glib(P);
}
unsafe extern "C" fn release(handle: P) {
    // Only the final GstMemory reference returns this capture slot to the pool.
    if !handle.is_null() {
        unsafe { drop(Arc::from_raw(handle.cast::<Frame>())) };
    }
}

pub struct Pipe {
    api: Api,
    pipeline: P,
    source: P,
    sink: P,
    bus: P,
    device: P,
}
impl Pipe {
    fn create(
        root: &Path,
        chain: &str,
        caps: &str,
        out: Option<&Path>,
        surface: Option<&Frame>,
    ) -> Result<Self> {
        let api = Api::load(root)?;
        let desc = CString::new(format!(
            "appsrc name=source format=time block=false max-bytes=0 ! {chain}"
        ))
        .map_err(Error::other)?;
        let caps = CString::new(caps).map_err(Error::other)?;
        let mut p = Self {
            api,
            pipeline: null_mut(),
            source: null_mut(),
            sink: null_mut(),
            bus: null_mut(),
            device: null_mut(),
        };
        unsafe {
            let a = &p.api;
            let mut error = null_mut();
            p.pipeline = (a.gst_parse_launch)(desc.as_ptr(), &mut error);
            if !error.is_null() {
                (a.g_error_free)(error);
                return Err(Error::other("Recording pipeline unavailable"));
            }
            if p.pipeline.is_null() {
                return Err(Error::other("Missing recorder pipeline"));
            }
            p.source = (a.gst_bin_get_by_name)(p.pipeline, c"source".as_ptr());
            p.sink = (a.gst_bin_get_by_name)(p.pipeline, c"sink".as_ptr());
            p.bus = (a.gst_element_get_bus)(p.pipeline);
            if p.source.is_null() || p.sink.is_null() || p.bus.is_null() {
                return Err(Error::other("Incomplete recorder pipeline"));
            }
            if let Some(gpu) = surface.and_then(|f| f.gpu.as_ref()) {
                p.device = (a.gst_d3d11_device_new_wrapped)(gpu.device.as_raw());
                if p.device.is_null() {
                    return Err(Error::other("Cannot share the capture device"));
                }
                let ctx = (a.gst_d3d11_context_new)(p.device);
                if ctx.is_null() {
                    return Err(Error::other("Cannot create the capture context"));
                }
                (a.gst_element_set_context)(p.pipeline, ctx);
                (a.gst_mini_object_unref)(ctx);
            }
            (a.gst_util_set_object_arg)(p.source, c"caps".as_ptr(), caps.as_ptr());
            if let Some(path) = out {
                let path = CString::new(
                    path.to_str()
                        .ok_or_else(|| Error::other("Invalid recording path"))?,
                )
                .map_err(Error::other)?;
                (a.gst_util_set_object_arg)(p.sink, c"location".as_ptr(), path.as_ptr());
            }
            if (a.gst_element_set_state)(p.pipeline, 4) == 0 {
                return Err(Error::other("Recording codec failed to start"));
            }
        }
        Ok(p)
    }
    pub fn mux(root: &Path, path: &Path) -> Result<Self> {
        Self::create(
            root,
            "h264parse ! video/x-h264,stream-format=avc,alignment=au ! mp4mux trak-timescale=90000 fragment-duration=1000 fragment-mode=first-moov-then-finalise ! filesink name=sink sync=false",
            "video/x-h264,stream-format=byte-stream,alignment=au,framerate=0/1",
            Some(path),
            None,
        )
    }
    pub fn encoder(root: &Path, frame: &Frame, clip: bool, alternative: bool) -> Result<Self> {
        let m = frame.meta;
        let gpu = frame.gpu.is_some();
        if !m.valid() || m.width < 2 || m.height < 2 {
            return Err(Error::other("Invalid window dimensions"));
        }
        let memory = if gpu { "(memory:D3D11Memory)" } else { "" };
        let caps = format!(
            "video/x-raw{memory},format=BGRA,width={},height={},framerate=60/1,colorimetry=sRGB",
            m.width, m.height
        );
        let begin = if gpu { "" } else { "d3d11upload ! " };
        let w = m.width & !1;
        let h = m.height & !1;
        let encoder = match (clip, alternative) {
            (true, false) => {
                "nvd3d11h264enc preset=p1 tune=ultra-low-latency rc-mode=constqp qp-const-i=16 gop-size=1 bframes=0 zerolatency=true"
            }
            (true, true) => "mfh264enc low-latency=true bitrate=60000 gop-size=1",
            (false, false) => {
                "nvd3d11h264enc preset=p2 tune=low-latency rc-mode=vbr const-quality=21 max-bitrate=60000 bitrate=30000 gop-size=120 bframes=0 zerolatency=true"
            }
            (false, true) => "mfh264enc low-latency=true bitrate=30000 gop-size=120",
        };
        let chain = format!(
            "{begin}d3d11convert ! video/x-raw(memory:D3D11Memory),format=NV12,colorimetry=bt709,width={w},height={h} ! {encoder} ! h264parse config-interval=-1 ! video/x-h264,stream-format=byte-stream,alignment=au ! appsink name=sink sync=false async=false enable-last-sample=false max-buffers=8 drop=false"
        );
        Self::create(root, &chain, &caps, None, Some(frame))
    }
    pub fn available(&self) -> Result<bool> {
        unsafe {
            self.check(0, ERROR)?;
            Ok(
                (self.api.gst_app_src_get_current_level_bytes)(self.source) < 16 << 20
                    && (self.api.gst_app_src_get_current_level_buffers)(self.source) < 64,
            )
        }
    }
    fn push(&self, b: P, pts: u64, duration: u64) -> Result<()> {
        unsafe {
            let buf = &mut *b.cast::<Buffer>();
            buf.pts = pts;
            buf.dts = pts;
            buf.duration = duration;
            // Push consumes the reference on success and failure.
            if (self.api.gst_app_src_push_buffer)(self.source, b) != 0 {
                return Err(Error::other("Recorder rejected a picture"));
            }
        }
        Ok(())
    }
    pub fn write(&self, data: &[u8], pts: u64, duration: u64) -> Result<()> {
        if data.is_empty() || data.len() > MAX_PACKET {
            return Err(Error::other("Invalid recorder buffer length"));
        }
        unsafe {
            let a = &self.api;
            let buffer = (a.gst_buffer_new_allocate)(null_mut(), data.len(), null_mut());
            if buffer.is_null() {
                return Err(Error::other("Cannot allocate recording buffer"));
            }
            if (a.gst_buffer_fill)(buffer, 0, data.as_ptr(), data.len()) != data.len() {
                (a.gst_mini_object_unref)(buffer);
                return Err(Error::other("Short recording buffer"));
            }
            self.push(buffer, pts, duration)
        }
    }
    pub fn texture(&self, frame: &Arc<Frame>, pts: u64) -> Result<()> {
        let Some(gpu) = &frame.gpu else {
            return self.write(&frame.pixels, pts, NS);
        };
        if self.device.is_null() {
            return Err(Error::other("Capture device changed"));
        }
        unsafe {
            let a = &self.api;
            let pin = Arc::into_raw(frame.clone()).cast_mut().cast();
            let memory = (a.gst_d3d11_allocator_alloc_wrapped)(
                null_mut(),
                self.device,
                gpu.texture.as_raw(),
                frame.meta.stride() * frame.meta.height,
                pin,
                release,
            );
            if memory.is_null() {
                release(pin);
                return Err(Error::other("Cannot wrap the capture texture"));
            }
            let b = (a.gst_buffer_new)();
            if b.is_null() {
                (a.gst_mini_object_unref)(memory);
                return Err(Error::other("Cannot create a video buffer"));
            }
            (a.gst_buffer_append_memory)(b, memory);
            self.push(b, pts, NS)
        }
    }
    pub fn read(&self, timeout: u64) -> Result<Option<Vec<u8>>> {
        unsafe {
            let a = &self.api;
            let sample = (a.gst_app_sink_try_pull_sample)(self.sink, timeout);
            if sample.is_null() {
                self.check(0, ERROR)?;
                return Ok(None);
            }
            let b = (a.gst_sample_get_buffer)(sample);
            let n = if b.is_null() {
                0
            } else {
                (a.gst_buffer_get_size)(b)
            };
            if !(1..=MAX_PACKET).contains(&n) {
                (a.gst_mini_object_unref)(sample);
                return Err(Error::other("Invalid encoded window picture"));
            }
            let mut data = vec![0; n];
            let wrote = (a.gst_buffer_extract)(b, 0, data.as_mut_ptr(), n);
            (a.gst_mini_object_unref)(sample);
            if wrote != n {
                return Err(Error::other("Incomplete encoded picture"));
            }
            Ok(Some(data))
        }
    }
    pub fn end(&self) -> Result<()> {
        if unsafe { (self.api.gst_app_src_end_of_stream)(self.source) } != 0 {
            return Err(Error::other("Cannot close the video input"));
        }
        Ok(())
    }
    pub fn complete(&self) -> Result<()> {
        self.end()?;
        self.check(15_000_000_000, EOS | ERROR)
    }
    fn check(&self, ns: u64, types: u32) -> Result<()> {
        unsafe {
            let a = &self.api;
            let msg = (a.gst_bus_timed_pop_filtered)(self.bus, ns, types);
            if msg.is_null() {
                return if ns == 0 {
                    Ok(())
                } else {
                    Err(Error::other("Video finalization timed out"))
                };
            }
            let ty = msg.byte_add(size_of::<Mini>()).cast::<u32>().read();
            (a.gst_mini_object_unref)(msg);
            if ty != EOS {
                return Err(Error::other(
                    "Recording pipeline reported a codec or disk error",
                ));
            }
            Ok(())
        }
    }
}
impl Drop for Pipe {
    fn drop(&mut self) {
        unsafe {
            let a = &self.api;
            if !self.pipeline.is_null() {
                (a.gst_element_set_state)(self.pipeline, 1);
            }
            for value in [self.bus, self.source, self.sink, self.pipeline, self.device] {
                if !value.is_null() {
                    (a.gst_object_unref)(value);
                }
            }
        }
    }
}
