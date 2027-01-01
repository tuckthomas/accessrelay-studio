use std::mem::size_of;
use std::sync::Mutex;

use windows::Win32::{
    Graphics::{
        Direct3D::{D3D_DRIVER_TYPE_HARDWARE, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_11_1},
        Direct3D11::{
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_CREATE_DEVICE_VIDEO_SUPPORT, D3D11CreateDevice,
            ID3D11Device, ID3D11DeviceContext, ID3D11Multithread, ID3D11Texture2D,
        },
    },
    Media::MediaFoundation::{
        CLSID_MSH264DecoderMFT, CODECAPI_AVLowLatencyMode, ICodecAPI, IMF2DBuffer,
        IMFDXGIBuffer, IMFDXGIDeviceManager, IMFMediaBuffer, IMFMediaType, IMFSample,
        IMFTransform, MF_E_TRANSFORM_NEED_MORE_INPUT, MF_E_TRANSFORM_STREAM_CHANGE,
        MF_LOW_LATENCY, MF_MT_FRAME_SIZE, MF_MT_MAJOR_TYPE, MF_MT_MINIMUM_DISPLAY_APERTURE,
        MF_MT_SUBTYPE, MF_VERSION, MFCreateDXGIDeviceManager, MFCreateMediaType,
        MFCreateMemoryBuffer, MFCreateSample, MFMediaType_Video, MFSTARTUP_NOSOCKET, MFShutdown,
        MFStartup, MFT_MESSAGE_COMMAND_FLUSH, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,
        MFT_MESSAGE_NOTIFY_START_OF_STREAM, MFT_MESSAGE_SET_D3D_MANAGER, MFT_OUTPUT_DATA_BUFFER,
        MFT_OUTPUT_STREAM_PROVIDES_SAMPLES, MFVideoArea, MFVideoFormat_H264, MFVideoFormat_NV12,
    },
    System::{
        Com::{CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize},
        Variant::VARIANT,
    },
};
use windows::core::Interface;

use crate::{
    d3d12::ExportedD3D12Frame,
    d3d12_video::{D3D12DecodeError, D3D12VideoDecoder},
    sps,
};

#[repr(u32)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum DecodeTier {
    D3D12Video = 1,
    D3D11Mft = 2,
    Software = 3,
}

impl DecodeTier {
    pub fn from_preference(pref: u32, detected: u32) -> Self {
        match pref {
            2 => DecodeTier::Software,
            _ => match detected {
                1 => DecodeTier::D3D12Video,
                2 => DecodeTier::D3D11Mft,
                _ => DecodeTier::Software,
            },
        }
    }
}

pub enum DecodedFrame {
    D3D12Texture(ExportedD3D12Frame),
    D3D11Texture {
        // The sample owns this array slice until the import copy has been queued.
        sample: IMFSample,
        texture: ID3D11Texture2D,
        subresource: u32,
        width: u32,
        height: u32,
        pts_ns: i64,
        decoded_qpc: i64,
    },
    CpuNv12 {
        y: Vec<u8>,
        uv: Vec<u8>,
        width: u32,
        height: u32,
        pts_ns: i64,
        decoded_qpc: i64,
    },
}

struct CachedD3D11Device(ID3D11Device, ID3D11DeviceContext);
unsafe impl Send for CachedD3D11Device {}
unsafe impl Sync for CachedD3D11Device {}

static SHARED_D3D11_VIDEO: Mutex<Option<CachedD3D11Device>> = Mutex::new(None);

fn get_or_create_d3d11_video_device() -> Result<(ID3D11Device, ID3D11DeviceContext), String> {
    let mut opt = SHARED_D3D11_VIDEO.lock().map_err(|_| "D3D11 video cache unavailable")?;
    if let Some(device) = opt.as_ref() && unsafe { device.0.GetDeviceRemovedReason() }.is_ok() {
        return Ok((device.0.clone(), device.1.clone()));
    }
    opt.take();
    *opt = (|| unsafe {
        let levels = [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0];
        let mut dev: Option<ID3D11Device> = None;
        let mut ctx: Option<ID3D11DeviceContext> = None;
        if D3D11CreateDevice(
            None,
            D3D_DRIVER_TYPE_HARDWARE,
            Default::default(),
            D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            Some(&levels),
            windows::Win32::Graphics::Direct3D11::D3D11_SDK_VERSION,
            Some(&mut dev),
            None,
            Some(&mut ctx),
        )
        .is_err()
        {
            return None;
        }
        let (dev, ctx) = (dev?, ctx?);
        if let Ok(mt) = dev.cast::<ID3D11Multithread>() {
            let _ = mt.SetMultithreadProtected(true);
        }
        Some(CachedD3D11Device(dev, ctx))
    })();
    opt.as_ref()
        .map(|c| (c.0.clone(), c.1.clone()))
        .ok_or_else(|| "D3D11CreateDevice(VIDEO_SUPPORT) failed".into())
}

const INITIAL_INPUT_CAPACITY: usize = 262_144;

/// Pre-warms the preferred hardware decoder (Tier 1 `ID3D12VideoDecoder` when available,
/// otherwise Tier 2 D3D11 DXVA MFT).
pub fn warmup_decoder() -> Result<(), String> {
    let _ = H264Decoder::new_with_hint(false, 2560, 1440)?;
    Ok(())
}

/// Tiered H.264 decoder:
/// - Tier 1: native `ID3D12VideoDecoder` directly into D3D12 `NV12` textures (zero bridge copy)
/// - Tier 2: Media Foundation DXVA (`MSH264DecoderMFT` + D3D11 video device)
/// - Tier 3: Media Foundation software MFT fallback
/// Always rewrites H.264 SPS VUI for zero-reorder low-latency decoding when eligible.
pub struct H264Decoder {
    d3d12_video: Option<D3D12VideoDecoder>,
    com_initialized: bool,
    mf_started: bool,
    mft: Option<IMFTransform>,
    d3d11_device: Option<ID3D11Device>,
    d3d11_context: Option<ID3D11DeviceContext>,
    dxgi_manager: Option<IMFDXGIDeviceManager>,
    input_sample: Option<IMFSample>,
    input_buffer: Option<IMFMediaBuffer>,
    input_capacity: usize,
    provides_samples: bool,
    output_sample_bytes: u32,
    pub width: u32,
    pub height: u32,
    pub tier: DecodeTier,
    awaiting_idr: bool,
    pub access_units: u64,
    pub decoded_frames: u64,
    pub dropped_corrupt: u64,
    pub last_qpc: i64,
    pub sps_description: String,
    pub sps_patched: bool,
}

// Each H264Decoder instance is exclusively owned by a single session worker thread.
unsafe impl Send for H264Decoder {}

impl H264Decoder {
    pub fn new(force_software: bool) -> Result<Self, String> {
        Self::new_with_hint(force_software, 0, 0)
    }

    pub fn new_with_hint(force_software: bool, hint_width: u32, hint_height: u32) -> Result<Self, String> {
        let mode = if force_software { 2 } else { 0 };
        Self::new_with_mode(mode, hint_width, hint_height)
    }

    /// `mode`: `0` = auto (Tier 1 -> Tier 2 -> Tier 3), `1` = force Tier 2 DXVA MFT, `2` = force Tier 3 SW MFT.
    pub fn new_with_mode(mode: u32, hint_width: u32, hint_height: u32) -> Result<Self, String> {
        let env_force_mft = std::env::var("ACCESSRELAY_RUST_FORCE_MFT").as_deref() == Ok("1");
        let mut decoder = Self {
            d3d12_video: None,
            com_initialized: false,
            mf_started: false,
            mft: None,
            d3d11_device: None,
            d3d11_context: None,
            dxgi_manager: None,
            input_sample: None,
            input_buffer: None,
            input_capacity: 0,
            provides_samples: false,
            output_sample_bytes: 0,
            width: hint_width,
            height: hint_height,
            tier: DecodeTier::Software,
            awaiting_idr: true,
            access_units: 0,
            decoded_frames: 0,
            dropped_corrupt: 0,
            last_qpc: 0,
            sps_description: "SPS unavailable".into(),
            sps_patched: false,
        };

        if mode == 0 && !env_force_mft {
            if let Ok(vdec) = D3D12VideoDecoder::acquire(hint_width, hint_height) {
                decoder.d3d12_video = Some(vdec);
                decoder.tier = DecodeTier::D3D12Video;
                return Ok(decoder);
            }
        }

        decoder.init_mft(mode == 2)?;
        Ok(decoder)
    }

    fn init_mft(&mut self, force_software: bool) -> Result<(), String> {
        if self.mft.is_some() {
            return Ok(());
        }
        let com_hr = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
        self.com_initialized = com_hr.is_ok();
        unsafe { MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET) }
            .map_err(|e| format!("MFStartup failed: {e}"))?;
        self.mf_started = true;

        let hw_attempt = if force_software {
            None
        } else {
            Self::try_init_dxva().ok()
        };

        let (mft, d3d11_device, d3d11_context, dxgi_manager, tier) =
            if let Some((mft, dev, ctx, mgr)) = hw_attempt {
                (mft, Some(dev), Some(ctx), Some(mgr), DecodeTier::D3D11Mft)
            } else {
                let mft: IMFTransform = unsafe {
                    CoCreateInstance(&CLSID_MSH264DecoderMFT, None, CLSCTX_INPROC_SERVER)
                }
                .map_err(|e| format!("CoCreateInstance(MSH264DecoderMFT) failed: {e}"))?;
                (mft, None, None, None, DecodeTier::Software)
            };

        self.mft = Some(mft);
        self.d3d11_device = d3d11_device;
        self.d3d11_context = d3d11_context;
        self.dxgi_manager = dxgi_manager;
        self.tier = tier;
        self.configure_low_latency_and_types()
    }

    fn try_init_dxva() -> Result<(IMFTransform, ID3D11Device, ID3D11DeviceContext, IMFDXGIDeviceManager), String> {
        unsafe {
            let (dev, ctx) = get_or_create_d3d11_video_device()?;
            let mut reset_token = 0u32;
            let mut mgr: Option<IMFDXGIDeviceManager> = None;
            MFCreateDXGIDeviceManager(&mut reset_token, &mut mgr)
                .map_err(|e| format!("MFCreateDXGIDeviceManager failed: {e}"))?;
            let mgr = mgr.ok_or("MFCreateDXGIDeviceManager returned null")?;
            mgr.ResetDevice(&dev, reset_token)
                .map_err(|e| format!("IMFDXGIDeviceManager::ResetDevice failed: {e}"))?;

            let mft: IMFTransform = CoCreateInstance(&CLSID_MSH264DecoderMFT, None, CLSCTX_INPROC_SERVER)
                .map_err(|e| format!("CoCreateInstance(MSH264DecoderMFT) failed: {e}"))?;
            mft.ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, mgr.as_raw() as usize)
                .map_err(|e| format!("MFT_MESSAGE_SET_D3D_MANAGER failed: {e}"))?;
            Ok((mft, dev, ctx, mgr))
        }
    }

    fn configure_low_latency_and_types(&mut self) -> Result<(), String> {
        let mft = self.mft.as_ref().ok_or("MFT missing")?;
        unsafe {
            if let Ok(attrs) = mft.GetAttributes() {
                let _ = attrs.SetUINT32(&MF_LOW_LATENCY, 1);
            }
            if let Ok(codec_api) = mft.cast::<ICodecAPI>() {
                let val = VARIANT::from(true);
                let _ = codec_api.SetValue(&CODECAPI_AVLowLatencyMode, &val);
            }
            let in_type: IMFMediaType = MFCreateMediaType()
                .map_err(|e| format!("MFCreateMediaType(in) failed: {e}"))?;
            in_type.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)
                .map_err(|e| format!("SetGUID(major) failed: {e}"))?;
            in_type.SetGUID(&MF_MT_SUBTYPE, &MFVideoFormat_H264)
                .map_err(|e| format!("SetGUID(subtype H264) failed: {e}"))?;
            mft.SetInputType(0, &in_type, 0)
                .map_err(|e| format!("SetInputType(H264) failed: {e}"))?;

            self.select_nv12_output()?;
            let mft = self.mft.as_ref().ok_or("MFT missing")?;
            let _ = mft.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
            let _ = mft.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        }
        Ok(())
    }

    fn select_nv12_output(&mut self) -> Result<(), String> {
        let mft = self.mft.as_ref().ok_or("MFT missing")?;
        unsafe {
            for idx in 0..32u32 {
                let Ok(out_type) = mft.GetOutputAvailableType(0, idx) else {
                    break;
                };
                if out_type.GetGUID(&MF_MT_SUBTYPE).ok() == Some(MFVideoFormat_NV12) {
                    mft.SetOutputType(0, &out_type, 0)
                        .map_err(|e| format!("SetOutputType(NV12) failed: {e}"))?;
                    if let Ok(packed) = out_type.GetUINT64(&MF_MT_FRAME_SIZE) {
                        self.width = (packed >> 32) as u32;
                        self.height = (packed & 0xFFFF_FFFF) as u32;
                    }
                    let mut area = MFVideoArea::default();
                    let bytes = std::slice::from_raw_parts_mut(
                        &mut area as *mut MFVideoArea as *mut u8,
                        size_of::<MFVideoArea>(),
                    );
                    if out_type.GetBlob(&MF_MT_MINIMUM_DISPLAY_APERTURE, bytes, None).is_ok()
                        && area.Area.cx > 0
                        && area.Area.cy > 0
                    {
                        self.width = area.Area.cx as u32;
                        self.height = area.Area.cy as u32;
                    }
                    if let Ok(info) = mft.GetOutputStreamInfo(0) {
                        self.provides_samples =
                            (info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES.0 as u32) != 0;
                        self.output_sample_bytes = info.cbSize;
                    }
                    return Ok(());
                }
            }
            Err("No NV12 output media type exposed by MSH264DecoderMFT".into())
        }
    }

    pub fn d3d11_device(&self) -> Option<&ID3D11Device> {
        self.d3d11_device.as_ref()
    }

    pub fn d3d11_context(&self) -> Option<&ID3D11DeviceContext> {
        self.d3d11_context.as_ref()
    }

    pub(crate) fn after_present(&self, fence: &windows::Win32::Graphics::Direct3D12::ID3D12Fence, value: u64) -> Result<(), (i32, String)> {
        if let Some(decoder) = &self.d3d12_video {
            decoder.after_present(fence, value)?;
        }
        Ok(())
    }

    pub fn is_hardware(&self) -> bool {
        self.d3d12_video.is_some() || self.d3d11_device.is_some()
    }

    pub fn decode_au(
        &mut self,
        annex_b: &[u8],
        pts_90khz: u32,
        idr: bool,
        discontinuity: bool,
        qpc_ticks: i64,
    ) -> Result<Vec<DecodedFrame>, String> {
        let pts_ns = (i64::from(pts_90khz) * 100_000) / 9;
        self.decode_au_ns(annex_b, pts_ns, idr, discontinuity, qpc_ticks)
    }

    pub fn decode_au_ns(
        &mut self,
        annex_b: &[u8],
        pts_ns: i64,
        idr: bool,
        discontinuity: bool,
        qpc_ticks: i64,
    ) -> Result<Vec<DecodedFrame>, String> {
        if annex_b.is_empty() {
            return Ok(Vec::new());
        }

        // Rewrite SPS VUI bitstream_restriction for zero-reorder low-latency decoding.
        let (data, maybe_sps) = sps::rewrite_sps_low_latency(annex_b);
        if let Some(info) = maybe_sps {
            self.sps_description = info.description();
            self.sps_patched = info.patched;
        }
        let payload = data.as_ref();

        if let Some(vdec) = self.d3d12_video.as_mut() {
            match vdec.decode_au(payload, pts_ns, idr, discontinuity, qpc_ticks) {
                Ok(Some(exported)) => {
                    self.width = exported.width;
                    self.height = exported.height;
                    self.access_units = vdec.access_units;
                    self.decoded_frames = vdec.decoded_frames;
                    self.dropped_corrupt = vdec.dropped_corrupt;
                    self.last_qpc = qpc_ticks;
                    return Ok(vec![DecodedFrame::D3D12Texture(exported)]);
                }
                Ok(None) => {
                    self.dropped_corrupt = vdec.dropped_corrupt;
                    return Ok(Vec::new());
                }
                Err(D3D12DecodeError::UnsupportedBitstream(_reason)) => {
                    // Seamless fallback from Tier 1 to Tier 2 MFT for B-slices/interlaced/etc.
                    if let Some(vdec) = self.d3d12_video.take() {
                        vdec.recycle();
                    }
                    self.init_mft(false)?;
                }
                Err(D3D12DecodeError::Fatal(msg)) => return Err(msg),
            }
        }

        if discontinuity {
            self.awaiting_idr = true;
            if let Some(mft) = self.mft.as_ref() {
                unsafe { let _ = mft.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0); }
            }
            if !idr {
                self.dropped_corrupt += 1;
                return Ok(Vec::new());
            }
        }
        if self.awaiting_idr {
            if !idr {
                self.dropped_corrupt += 1;
                return Ok(Vec::new());
            }
            self.awaiting_idr = false;
        }

        let pts_100ns = pts_ns / 100;

        unsafe {
            if self.input_sample.is_none() {
                let s: IMFSample = MFCreateSample()
                    .map_err(|e| format!("MFCreateSample failed: {e}"))?;
                self.input_sample = Some(s);
            }
            let sample = self.input_sample.as_ref().unwrap();
            if self.input_buffer.is_none() || self.input_capacity < payload.len() {
                let new_cap = payload.len().next_power_of_two().max(INITIAL_INPUT_CAPACITY);
                let b: IMFMediaBuffer = MFCreateMemoryBuffer(new_cap as u32)
                    .map_err(|e| format!("MFCreateMemoryBuffer failed: {e}"))?;
                let _ = sample.RemoveAllBuffers();
                sample
                    .AddBuffer(&b)
                    .map_err(|e| format!("AddBuffer failed: {e}"))?;
                self.input_buffer = Some(b);
                self.input_capacity = new_cap;
            }
            let buffer = self.input_buffer.as_ref().unwrap();
            let mut dst_ptr: *mut u8 = std::ptr::null_mut();
            buffer.Lock(&mut dst_ptr, None, None)
                .map_err(|e| format!("IMFMediaBuffer::Lock failed: {e}"))?;
            std::ptr::copy_nonoverlapping(payload.as_ptr(), dst_ptr, payload.len());
            let _ = buffer.Unlock();
            buffer.SetCurrentLength(payload.len() as u32)
                .map_err(|e| format!("SetCurrentLength failed: {e}"))?;
            let _ = sample.SetSampleTime(pts_100ns);

            if let Some(mft) = self.mft.as_ref() {
                if let Err(e) = mft.ProcessInput(0, sample, 0) {
                    return Err(format!("ProcessInput failed: {e}"));
                }
            } else {
                return Err("MFT missing".into());
            }
            self.access_units += 1;
            self.last_qpc = qpc_ticks;
        }
        self.drain_outputs(pts_ns, qpc_ticks)
    }

    pub fn flush(&mut self, qpc_ticks: i64) -> Result<Vec<DecodedFrame>, String> {
        if self.d3d12_video.is_some() {
            return Ok(Vec::new());
        }
        if let Some(mft) = self.mft.as_ref() {
            unsafe {
                let _ = mft.ProcessMessage(
                    windows::Win32::Media::MediaFoundation::MFT_MESSAGE_COMMAND_DRAIN,
                    0,
                );
            }
        }
        self.drain_outputs(0, qpc_ticks)
    }

    fn drain_outputs(&mut self, fallback_pts_ns: i64, qpc_ticks: i64) -> Result<Vec<DecodedFrame>, String> {
        let mut frames = Vec::new();
        for _ in 0..16 {
            let provided = if self.provides_samples {
                None
            } else {
                unsafe {
                    let s: IMFSample = MFCreateSample()
                        .map_err(|e| format!("MFCreateSample(out) failed: {e}"))?;
                    let alloc_size = self.output_sample_bytes.max(self.width * self.height * 3 / 2).max(1024);
                    let b: IMFMediaBuffer = MFCreateMemoryBuffer(alloc_size)
                        .map_err(|e| format!("MFCreateMemoryBuffer(out) failed: {e}"))?;
                    s.AddBuffer(&b)
                        .map_err(|e| format!("AddBuffer(out) failed: {e}"))?;
                    Some(s)
                }
            };

            let mut out_buf = [MFT_OUTPUT_DATA_BUFFER {
                dwStreamID: 0,
                pSample: std::mem::ManuallyDrop::new(provided),
                dwStatus: 0,
                pEvents: std::mem::ManuallyDrop::new(None),
            }];
            let mut status = 0u32;
            let mft = self.mft.as_ref().ok_or("MFT missing")?;
            let res = unsafe { mft.ProcessOutput(0, &mut out_buf, &mut status) };

            let sample_opt = unsafe { std::mem::ManuallyDrop::take(&mut out_buf[0].pSample) };
            let _events = unsafe { std::mem::ManuallyDrop::take(&mut out_buf[0].pEvents) };

            match res {
                Ok(()) => {
                    if let Some(sample) = sample_opt
                        && let Some(frame) = self.extract_frame(&sample, fallback_pts_ns, qpc_ticks)?
                    {
                        self.decoded_frames += 1;
                        frames.push(frame);
                    }
                }
                Err(e) if e.code() == MF_E_TRANSFORM_STREAM_CHANGE => {
                    self.select_nv12_output()?;
                    continue;
                }
                Err(e) if e.code() == MF_E_TRANSFORM_NEED_MORE_INPUT => break,
                Err(e) => return Err(format!("ProcessOutput failed: {e}")),
            }
        }
        Ok(frames)
    }

    fn extract_frame(
        &self,
        sample: &IMFSample,
        fallback_pts_ns: i64,
        qpc_ticks: i64,
    ) -> Result<Option<DecodedFrame>, String> {
        let w = self.width;
        let h = self.height;
        if w == 0 || h == 0 {
            return Ok(None);
        }
        let pts_ns = unsafe { sample.GetSampleTime() }
            .map(|t| t * 100)
            .unwrap_or(fallback_pts_ns);

        unsafe {
            let buf: IMFMediaBuffer = sample
                .GetBufferByIndex(0)
                .map_err(|e| format!("GetBufferByIndex(0) failed: {e}"))?;
            if let Ok(dxgi_buf) = buf.cast::<IMFDXGIBuffer>()
                && self.d3d11_device.is_some()
            {
                let mut tex_opt: Option<ID3D11Texture2D> = None;
                if dxgi_buf.GetResource(&ID3D11Texture2D::IID, &mut tex_opt as *mut _ as *mut _).is_ok()
                    && let Some(texture) = tex_opt
                {
                    let sub = dxgi_buf.GetSubresourceIndex()
                        .map_err(|e| format!("Missing DXVA array slice ({e})"))?;
                    return Ok(Some(DecodedFrame::D3D11Texture {
                        sample: sample.clone(),
                        texture,
                        subresource: sub,
                        width: w,
                        height: h,
                        pts_ns,
                        decoded_qpc: qpc_ticks,
                    }));
                }
            }

            let y_bytes = (w as usize) * (h as usize);
            let uv_h = (h as usize) / 2;
            let mut y = vec![0u8; y_bytes];
            let mut uv = vec![0u8; (w as usize) * uv_h];

            if let Ok(buf2d) = buf.cast::<IMF2DBuffer>() {
                let mut scan0: *mut u8 = std::ptr::null_mut();
                let mut pitch = 0i32;
                buf2d.Lock2D(&mut scan0, &mut pitch)
                    .map_err(|e| format!("Lock2D failed: {e}"))?;
                let stride = pitch as isize;
                let coded_h = if let Ok(len) = buf.GetCurrentLength() && stride > 0 {
                    ((len as usize) * 2 / (3 * stride as usize)).max(h as usize)
                } else {
                    h as usize
                };
                for row in 0..h as usize {
                    let src = scan0.offset(row as isize * stride);
                    std::ptr::copy_nonoverlapping(src, y.as_mut_ptr().add(row * w as usize), w as usize);
                }
                let uv_base = scan0.offset(coded_h as isize * stride);
                for row in 0..uv_h {
                    let src = uv_base.offset(row as isize * stride);
                    std::ptr::copy_nonoverlapping(src, uv.as_mut_ptr().add(row * w as usize), w as usize);
                }
                let _ = buf2d.Unlock2D();
            } else {
                let mut ptr: *mut u8 = std::ptr::null_mut();
                let mut cur_len = 0u32;
                buf.Lock(&mut ptr, None, Some(&mut cur_len))
                    .map_err(|e| format!("Lock(out) failed: {e}"))?;
                let needed = y_bytes + uv.len();
                if (cur_len as usize) >= needed {
                    std::ptr::copy_nonoverlapping(ptr, y.as_mut_ptr(), y_bytes);
                    std::ptr::copy_nonoverlapping(ptr.add(y_bytes), uv.as_mut_ptr(), uv.len());
                    let _ = buf.Unlock();
                } else {
                    let _ = buf.Unlock();
                    return Ok(None);
                }
            }
            Ok(Some(DecodedFrame::CpuNv12 {
                y,
                uv,
                width: w,
                height: h,
                pts_ns,
                decoded_qpc: qpc_ticks,
            }))
        }
    }
}

impl Drop for H264Decoder {
    fn drop(&mut self) {
        if let Some(vdec) = self.d3d12_video.take() {
            vdec.recycle();
        }
        // Release all Media Foundation and D3D11 COM references BEFORE MFShutdown / CoUninitialize.
        drop(self.input_buffer.take());
        drop(self.input_sample.take());
        drop(self.mft.take());
        drop(self.dxgi_manager.take());
        drop(self.d3d11_context.take());
        drop(self.d3d11_device.take());
        if self.mf_started {
            unsafe { let _ = MFShutdown(); }
        }
        if self.com_initialized {
            unsafe { CoUninitialize(); }
        }
    }
}

/// Splits an Annex B H.264 byte stream into `(access_unit_bytes, is_idr)` pairs,
/// keeping parameter sets (SPS=7, PPS=8, AUD=9) attached to the following slice.
pub fn split_annex_b_aus(stream: &[u8]) -> Vec<(Vec<u8>, bool)> {
    let mut starts: Vec<(usize, usize)> = Vec::new();
    let mut i = 0usize;
    while i + 3 < stream.len() {
        if stream[i] == 0 && stream[i + 1] == 0 {
            if stream[i + 2] == 1 {
                starts.push((i, i + 3));
                i += 3;
                continue;
            }
            if i + 4 < stream.len() && stream[i + 2] == 0 && stream[i + 3] == 1 {
                starts.push((i, i + 4));
                i += 4;
                continue;
            }
        }
        i += 1;
    }

    let mut aus = Vec::new();
    let mut pending = Vec::new();
    let mut has_vcl = false;
    let mut is_idr = false;

    for (idx, &(sc_start, nal_start)) in starts.iter().enumerate() {
        let end = starts.get(idx + 1).map(|&(s, _)| s).unwrap_or(stream.len());
        if nal_start >= end {
            continue;
        }
        let nal_type = stream[nal_start] & 0x1F;
        let is_new_au = matches!(nal_type, 7 | 8 | 9) || (has_vcl && matches!(nal_type, 1 | 5));
        if is_new_au && has_vcl {
            aus.push((std::mem::take(&mut pending), is_idr));
            has_vcl = false;
            is_idr = false;
        }
        pending.extend_from_slice(&stream[sc_start..end]);
        if nal_type == 5 {
            has_vcl = true;
            is_idr = true;
        } else if nal_type == 1 {
            has_vcl = true;
        }
    }
    if has_vcl && !pending.is_empty() {
        aus.push((pending, is_idr));
    }
    aus
}
