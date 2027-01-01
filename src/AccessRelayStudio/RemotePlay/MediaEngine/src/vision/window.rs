//! Windows Graphics Capture is scoped to the exact window and PID chosen by the user.
//! Callbacks only signal capture. The optional model and capture serialize immediate commands.
use super::{
    capture::Writer,
    frame::{Frame, Metadata},
};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    engine::{Error, state},
    platform::{Apartment, Handle},
};
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering::*},
    },
    time::{Duration, Instant},
};
use windows::{
    Foundation::{TimeSpan, TypedEventHandler},
    Graphics::{
        Capture::{
            Direct3D11CaptureFrame, Direct3D11CaptureFramePool, GraphicsCaptureItem,
            GraphicsCaptureSession,
        },
        DirectX::{Direct3D11::IDirect3DDevice, DirectXPixelFormat},
        SizeInt32,
    },
    Win32::{
        Foundation::{HMODULE, HWND},
        Graphics::{
            Direct3D::D3D_DRIVER_TYPE_HARDWARE,
            Direct3D11::*,
            Dxgi::{
                Common::{DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC},
                DXGI_ERROR_WAS_STILL_DRAWING, IDXGIDevice,
            },
        },
        System::WinRT::{
            Direct3D11::{CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess},
            Graphics::Capture::IGraphicsCaptureItemInterop,
        },
    },
    core::{IInspectable, Interface, factory},
};

#[link(name = "user32")]
unsafe extern "system" {
    fn GetWindowThreadProcessId(hwnd: isize, pid: *mut u32) -> u32;
    fn IsWindowVisible(hwnd: isize) -> i32;
    fn IsIconic(hwnd: isize) -> i32;
}
pub fn valid(hwnd: isize, pid: u32) -> bool {
    let mut actual = 0;
    hwnd != 0
        && pid != 0
        && pid != std::process::id()
        && unsafe { GetWindowThreadProcessId(hwnd, &mut actual) } != 0
        && actual == pid
}
fn visible(hwnd: isize) -> bool {
    unsafe { IsWindowVisible(hwnd) != 0 && IsIconic(hwnd) == 0 }
}
fn check(d: SizeInt32) -> bool {
    (1..=16384).contains(&d.Width)
        && (1..=16384).contains(&d.Height)
        && d.Width * d.Height <= 3840 * 2160
}
fn error(e: windows::core::Error) -> Error {
    (crate::abi::AR_ERR_GPU, e.to_string())
}
struct Device {
    device: ID3D11Device,
    context: super::model::gpu::Immediate,
    gpu: bool,
    interop: IDirect3DDevice,
    staging: Option<(ID3D11Texture2D, usize, usize)>,
}
impl Device {
    fn new(gpu: bool, observer: bool) -> Result<Self, Error> {
        unsafe {
            let (mut device, mut context) = (None, None);
            let adapter = if gpu && !observer {
                Some(super::model::cuda::adapter()?)
            } else {
                None
            };
            D3D11CreateDevice(
                adapter.as_ref(),
                if adapter.is_some() {
                    windows::Win32::Graphics::Direct3D::D3D_DRIVER_TYPE_UNKNOWN
                } else {
                    D3D_DRIVER_TYPE_HARDWARE
                },
                HMODULE::default(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                None,
                D3D11_SDK_VERSION,
                Some(&mut device),
                None,
                Some(&mut context),
            )
            .map_err(error)?;
            let device = device.ok_or_else(|| state("No D3D11 device for window capture"))?;
            let context = context.ok_or_else(|| state("No D3D11 context for window capture"))?;
            // The recorder's wrapped GStreamer device may submit commands on another thread.
            if gpu {
                let shared: ID3D11Multithread = context.cast().map_err(error)?;
                let _ = shared.SetMultithreadProtected(true);
            }
            let dxgi: IDXGIDevice = device.cast().map_err(error)?;
            let interop = CreateDirect3D11DeviceFromDXGIDevice(&dxgi)
                .map_err(error)?
                .cast()
                .map_err(error)?;
            Ok(Self {
                device,
                context: Arc::new(std::sync::Mutex::new(context)),
                gpu,
                interop,
                staging: None,
            })
        }
    }
    fn copy(
        &mut self,
        source: &Direct3D11CaptureFrame,
        dest: &mut Frame,
        m: Metadata,
        cpu: bool,
    ) -> Result<bool, Error> {
        let access: IDirect3DDxgiInterfaceAccess =
            source.Surface().map_err(error)?.cast().map_err(error)?;
        unsafe {
            let input: ID3D11Texture2D = access.GetInterface().map_err(error)?;
            let mut desc = D3D11_TEXTURE2D_DESC::default();
            input.GetDesc(&mut desc);
            let (width, height) = (m.width as u32, m.height as u32);
            if desc.Width < width
                || desc.Height < height
                || desc.SampleDesc.Count != 1
                || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM
            {
                return Ok(false);
            }
            let cpu = cpu || !self.gpu;
            if cpu
                && self
                    .staging
                    .as_ref()
                    .is_none_or(|(_, w, h)| (*w, *h) != (m.width, m.height))
            {
                let desc = D3D11_TEXTURE2D_DESC {
                    Width: width,
                    Height: height,
                    MipLevels: 1,
                    ArraySize: 1,
                    Format: desc.Format,
                    SampleDesc: DXGI_SAMPLE_DESC {
                        Count: 1,
                        Quality: 0,
                    },
                    Usage: D3D11_USAGE_STAGING,
                    CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
                    ..Default::default()
                };
                let mut slot = None;
                self.device
                    .CreateTexture2D(&desc, None, Some(&mut slot))
                    .map_err(error)?;
                self.staging = Some((
                    slot.ok_or_else(|| state("Missing capture staging texture"))?,
                    m.width,
                    m.height,
                ));
            }
            let staging = if cpu {
                Some(
                    &self
                        .staging
                        .as_ref()
                        .ok_or_else(|| state("Missing capture staging texture"))?
                        .0,
                )
            } else {
                None
            };
            if self.gpu {
                super::model::gpu::Surface::copy(
                    &mut dest.gpu,
                    &self.device,
                    &self.context,
                    &input,
                    width,
                    height,
                    staging,
                )?;
            }
            let Some(tex) = staging else {
                dest.meta = m;
                dest.pixels.clear();
                dest.mask.clear();
                return Ok(true);
            };
            if !self.gpu {
                let bounds = D3D11_BOX {
                    right: width,
                    bottom: height,
                    back: 1,
                    ..Default::default()
                };
                let context = self
                    .context
                    .lock()
                    .map_err(|_| state("Capture context unavailable"))?;
                context.CopySubresourceRegion(tex, 0, 0, 0, 0, &input, 0, Some(&bounds));
                context.Flush();
            }
            if !dest.resize(m, false) {
                return Err(state("Window capture exceeds allocation limit"));
            }
            let started = Instant::now();
            let mut map = D3D11_MAPPED_SUBRESOURCE::default();
            loop {
                let result = self
                    .context
                    .lock()
                    .map_err(|_| state("Capture context unavailable"))?
                    .Map(
                        tex,
                        0,
                        D3D11_MAP_READ,
                        D3D11_MAP_FLAG_DO_NOT_WAIT.0 as u32,
                        Some(&mut map),
                    );
                // Drop the context guard before waiting. Temporal inference
                // and cropped GPU observers use the same immediate context.
                match result {
                    Ok(()) => break,
                    Err(e) if e.code() == DXGI_ERROR_WAS_STILL_DRAWING => {
                        if started.elapsed() >= Duration::from_millis(16) {
                            return Ok(false);
                        }
                        std::thread::sleep(Duration::from_millis(1));
                    }
                    Err(e) => return Err(error(e)),
                }
            }
            // Only this capture thread owns the staging texture. Its mapping
            // remains valid until Unmap while unrelated GPU commands proceed.
            let valid = !map.pData.is_null()
                && map.RowPitch as usize >= m.stride()
                && map.RowPitch <= 1_048_576;
            if valid {
                for (y, row) in dest.pixels.chunks_exact_mut(m.stride()).enumerate() {
                    let src = map.pData.cast::<u8>().add(y * map.RowPitch as usize);
                    std::ptr::copy_nonoverlapping(src, row.as_mut_ptr(), row.len());
                }
            }
            let context = self
                .context
                .lock()
                .unwrap_or_else(|poison| poison.into_inner());
            context.Unmap(tex, 0);
            Ok(valid)
        }
    }
}
impl Drop for Device {
    fn drop(&mut self) {
        let _ = self.interop.Close();
    }
}
struct Session {
    item: GraphicsCaptureItem,
    pool: Direct3D11CaptureFramePool,
    session: GraphicsCaptureSession,
    frame: Option<i64>,
    close: Option<i64>,
    wake: Arc<Handle>,
    closed: Arc<AtomicBool>,
}
const FORMAT: DirectXPixelFormat = DirectXPixelFormat::B8G8R8A8UIntNormalized;
impl Session {
    fn start(device: &Device, hwnd: isize) -> Result<(Self, SizeInt32), Error> {
        Self::start_at(device, hwnd, 10_000)
    }
    fn start_at(
        device: &Device,
        hwnd: isize,
        interval: i64,
    ) -> Result<(Self, SizeInt32), Error> {
        let interop: IGraphicsCaptureItemInterop =
            factory::<GraphicsCaptureItem, _>().map_err(error)?;
        let item: GraphicsCaptureItem =
            unsafe { interop.CreateForWindow(HWND(hwnd as *mut _)) }.map_err(error)?;
        let size = item.Size().map_err(error)?;
        if !check(size) {
            return Err(state("Choose a nonempty window no larger than 4K"));
        }
        let wake = Arc::new(Handle::event(false).ok_or_else(|| state("No frame-ready event"))?);
        let closed = Arc::new(AtomicBool::new(false));
        let pool = Direct3D11CaptureFramePool::CreateFreeThreaded(&device.interop, FORMAT, 2, size)
            .map_err(error)?;
        let session = pool.CreateCaptureSession(&item).map_err(error)?;
        let mut instance = Self {
            item,
            pool,
            session,
            frame: None,
            close: None,
            wake: wake.clone(),
            closed: closed.clone(),
        };
        instance
            .session
            .SetIsCursorCaptureEnabled(false)
            .map_err(error)?;
        let _ = instance
            .session
            .SetMinUpdateInterval(TimeSpan { Duration: interval });
        let available = wake.clone();
        let arrived =
            TypedEventHandler::<Direct3D11CaptureFramePool, IInspectable>::new(move |_, _| {
                available.signal();
                Ok(())
            });
        let ending = TypedEventHandler::<GraphicsCaptureItem, IInspectable>::new(move |_, _| {
            closed.store(true, Release);
            wake.signal();
            Ok(())
        });
        instance.frame = Some(instance.pool.FrameArrived(&arrived).map_err(error)?);
        instance.close = Some(instance.item.Closed(&ending).map_err(error)?);
        instance.session.StartCapture().map_err(error)?;
        Ok((instance, size))
    }
}
impl Drop for Session {
    fn drop(&mut self) {
        if let Some(t) = self.frame.take() {
            let _ = self.pool.RemoveFrameArrived(t);
        }
        if let Some(t) = self.close.take() {
            let _ = self.item.RemoveClosed(t);
        }
        let _ = self.session.Close();
        let _ = self.pool.Close();
    }
}
struct FrameLease(Direct3D11CaptureFrame);
impl Drop for FrameLease {
    fn drop(&mut self) {
        let _ = self.0.Close();
    }
}
// With no matching gameplay capture, the indicator worker may sample only
// the selected window. Keep the WGC lease alive just through cropped staging.
pub(crate) struct CaptionWindow {
    session: Session,
    device: Device,
    size: SizeInt32,
    hwnd: isize,
    pid: u32,
    sequence: i64,
}
impl CaptionWindow {
    pub(crate) fn available(hwnd: isize, pid: u32, player: bool) -> bool {
        let mut owner = 0;
        hwnd != 0
            && pid != 0
            && player == (pid == std::process::id())
            && unsafe { GetWindowThreadProcessId(hwnd, &mut owner) } != 0
            && owner == pid
            && visible(hwnd)
    }
    pub(crate) fn open(hwnd: isize, pid: u32, player: bool) -> Result<Self, Error> {
        if !Self::available(hwnd, pid, player) {
            return Err(state("Selected window unavailable"));
        }
        let device = Device::new(false, true)?;
        let (session, size) = Session::start_at(&device, hwnd, 2_500_000)?;
        Ok(Self {
            session,
            device,
            size,
            hwnd,
            pid,
            sequence: 0,
        })
    }
    pub(crate) fn current(&self) -> bool {
        !self.session.closed.load(Acquire)
            && Self::available(self.hwnd, self.pid, self.pid == std::process::id())
    }
    pub(crate) fn read(
        &mut self,
        copy: impl FnOnce(
            Metadata,
            &ID3D11Device,
            &super::model::gpu::Immediate,
            &ID3D11Texture2D,
        ) -> Result<bool, Error>,
    ) -> Result<bool, Error> {
        if !self.current() || !self.session.wake.wait(30) {
            return Ok(false);
        }
        let mut latest = None;
        for _ in 0..=2 {
            let Ok(frame) = self.session.pool.TryGetNextFrame() else {
                break;
            };
            latest = Some(FrameLease(frame));
        }
        let Some(frame) = latest else {
            unsafe { self.device.device.GetDeviceRemovedReason() }.map_err(error)?;
            return Ok(false);
        };
        let size = frame.0.ContentSize().map_err(error)?;
        if !check(size) {
            return Err(state("Caption window exceeds the capture limit"));
        }
        if self.size.Width != size.Width || self.size.Height != size.Height {
            drop(frame);
            self.session
                .pool
                .Recreate(&self.device.interop, FORMAT, 2, size)
                .map_err(error)?;
            self.size = size;
            return Ok(false);
        }
        let now = qpc_now();
        let hz = qpc_frequency();
        let capture = frame
            .0
            .SystemRelativeTime()
            .ok()
            .map(|t| ((i128::from(t.Duration) * i128::from(hz)) / 10_000_000) as i64)
            .unwrap_or(now);
        if !(now - hz..=now + hz / 10).contains(&capture) || !self.current() {
            return Ok(false);
        }
        let access: IDirect3DDxgiInterfaceAccess =
            frame.0.Surface().map_err(error)?.cast().map_err(error)?;
        let texture: ID3D11Texture2D = unsafe { access.GetInterface() }.map_err(error)?;
        self.sequence += 1;
        let meta = Metadata {
            epoch: 1,
            sequence: self.sequence,
            capture,
            width: size.Width as usize,
            height: size.Height as usize,
            backend: 4,
            ..Default::default()
        };
        Ok(copy(meta, &self.device.device, &self.device.context, &texture)? && self.current())
    }
}

fn stream(
    writer: &mut Writer<'_>,
    hwnd: isize,
    pid: u32,
    device: &mut Device,
) -> Result<(), Error> {
    let (session, mut size) = Session::start(device, hwnd)?;
    let hz = qpc_frequency();
    let mut paused = false;
    while writer.capture.running() && !session.closed.load(Acquire) && valid(hwnd, pid) {
        if !visible(hwnd) {
            if !paused {
                writer.reset();
                paused = true;
            }
            std::thread::sleep(Duration::from_millis(100));
            continue;
        }
        if paused {
            // Flush any pre-minimize surfaces before resuming.
            session
                .pool
                .Recreate(&device.interop, FORMAT, 2, size)
                .map_err(error)?;
            paused = false;
        }
        if !session.wake.wait(50) {
            unsafe { device.device.GetDeviceRemovedReason() }.map_err(error)?;
            continue;
        }
        if session.closed.load(Acquire) || !valid(hwnd, pid) || !visible(hwnd) {
            continue;
        }
        let mut latest = None;
        for _ in 0..=8 {
            // The WinRT null return for an empty queue maps to an error in windows-rs.
            let Ok(frame) = session.pool.TryGetNextFrame() else {
                break;
            };
            if latest.replace(FrameLease(frame)).is_some() {
                writer.capture.dropped.fetch_add(1, Relaxed);
            }
        }
        let Some(frame) = latest else {
            unsafe { device.device.GetDeviceRemovedReason() }.map_err(error)?;
            continue;
        };
        let capture = qpc_now();
        let dimensions = frame.0.ContentSize().map_err(error)?;
        if dimensions.Width != size.Width || dimensions.Height != size.Height {
            drop(frame);
            writer.reset();
            if !check(dimensions) {
                return Err(state("Capture dimensions exceeded the 4K limit"));
            }
            size = dimensions;
            session
                .pool
                .Recreate(&device.interop, FORMAT, 2, size)
                .map_err(error)?;
            continue;
        }
        let compositor = frame
            .0
            .SystemRelativeTime()
            .ok()
            .map(|t| ((i128::from(t.Duration) * i128::from(hz)) / 10_000_000) as i64);
        let meta = Metadata {
            capture,
            compositor,
            width: size.Width as usize,
            height: size.Height as usize,
            backend: 4,
            ..Default::default()
        };
        let colors = writer.capture.colors;
        let cpu = writer.capture.needs_pixels(capture);
        writer.publish(meta, |out, info| {
            if !device.copy(&frame.0, out, info, cpu)? || !valid(hwnd, pid) || !visible(hwnd) {
                return Ok(false);
            }
            if let Some(c) = colors {
                c.classify(out);
            }
            Ok(true)
        })?;
    }
    Ok(())
}
pub(super) fn run(writer: &mut Writer<'_>, hwnd: isize, pid: u32) -> Result<(), Error> {
    let _apartment = Apartment::mta().ok_or_else(|| state("Cannot start WinRT capture"))?;
    if !valid(hwnd, pid)
        || !visible(hwnd)
        || !GraphicsCaptureSession::IsSupported().map_err(error)?
    {
        return Err(state("Selected capture source is unavailable"));
    }
    for attempt in 0..3 {
        if !writer.capture.running() || !valid(hwnd, pid) {
            return Ok(());
        }
        let mut device = Device::new(writer.capture.gpu, writer.capture.observer)?;
        match stream(writer, hwnd, pid, &mut device) {
            Err(_) if attempt < 2 && unsafe { device.device.GetDeviceRemovedReason() }.is_err() => {
                writer.reset();
                drop(device);
                std::thread::sleep(Duration::from_millis(100));
            }
            other => return other,
        }
    }
    Err(state("Could not recover the capture adapter"))
}
