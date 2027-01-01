use std::{
    cell::RefCell,
    collections::VecDeque,
    ffi::c_void,
    panic::{AssertUnwindSafe, catch_unwind},
    slice,
    time::Duration,
};

use windows::core::Interface;

use crate::{
    d3d12::{self, D3D12Presenter},
    decode::{self, DecodedFrame, H264Decoder},
    session::MediaSession,
};

pub const AR_MEDIA_ABI_VERSION: u32 = 7;

pub const AR_OK: i32 = 0;
pub const AR_ERR_INVALID_ARG: i32 = -1;
pub const AR_ERR_ABI_MISMATCH: i32 = -2;
pub const AR_ERR_STATE: i32 = -3;
pub const AR_ERR_QUEUE_FULL: i32 = -4;
pub const AR_ERR_NOT_READY: i32 = -5;
pub const AR_ERR_NOT_IMPLEMENTED: i32 = -6;
pub const AR_ERR_TRANSPORT: i32 = -7;
pub const AR_ERR_GPU: i32 = -8;
pub const AR_ERR_PANIC: i32 = -99;

pub const AR_CHANNEL_CONTROL: u32 = 1;
pub const AR_CHANNEL_INPUT: u32 = 2;
pub const AR_CHANNEL_MESSAGE: u32 = 3;
/// Channel IDs are not bit flags. Message must never imply input and control readiness.
pub const AR_OPEN_MESSAGE: u32 = 1 << 2;

pub const AR_CAP_D3D12_AVAILABLE: u32 = 1 << 0;
pub const AR_CAP_D3D12_VIDEO_DECODE: u32 = 1 << 1;
pub const AR_CAP_WARP_AVAILABLE: u32 = 1 << 2;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct ArMediaAbiInfo {
    pub abi_version: u32,
    pub struct_size_config: u32,
    pub struct_size_callbacks: u32,
    pub struct_size_telemetry: u32,
    pub struct_size_frame: u32,
    pub qpc_frequency: i64,
    pub capabilities: u32,
    pub detected_decode_tier: u32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct ArVideoFrame {
    pub struct_size: u32,
    pub width: u32,
    pub height: u32,
    pub decode_tier: u32,
    pub pts_ns: i64,
    pub decoded_qpc: i64,
    pub fence_value: u64,
    /// `AddRef`'d `ID3D12Resource*` owned by caller (must `Release`).
    pub d3d12_resource: *mut c_void,
    /// `AddRef`'d `ID3D12Fence*` owned by caller (must `Release`).
    pub d3d12_fence: *mut c_void,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct ArSessionConfig {
    pub struct_size: u32,
    pub abi_version: u32,
    pub generation: u64,
    pub stream_buffer_ms: u32,
    pub audio_buffer_mode: u32,
    pub decoder_preference: u32,
    pub compose: u8,
    pub present: u8,
    pub low_latency_present: u8,
    pub loopback_only: u8,
    pub width: u32,
    pub height: u32,
    pub hwnd: u64,
}

pub type OnChannelMessageFn =
    Option<extern "C" fn(ctx: *mut c_void, generation: u64, channel_kind: u32, data: *const u8, len: usize)>;
pub type OnCompressedVideoFn = Option<
    extern "C" fn(
        ctx: *mut c_void,
        generation: u64,
        recording: u64,
        pts_ns: i64,
        qpc_ticks: i64,
        flags: u32,
        data: *const u8,
        len: usize,
    ),
>;
pub type OnTraceFn =
    Option<extern "C" fn(ctx: *mut c_void, generation: u64, data: *const u8, len: usize)>;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct ArSessionCallbacks {
    pub struct_size: u32,
    pub reserved: u32,
    pub ctx: *mut c_void,
    pub on_channel_message: OnChannelMessageFn,
    pub on_compressed_video: OnCompressedVideoFn,
    pub on_trace: OnTraceFn,
}

unsafe impl Send for ArSessionCallbacks {}
unsafe impl Sync for ArSessionCallbacks {}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct ArMediaTelemetry {
    pub struct_size: u32,
    pub peer_state: u32,
    pub generation: u64,
    pub timestamp_qpc: i64,
    pub qpc_frequency: i64,
    pub width: u32,
    pub height: u32,
    pub decode_tier: u32,
    pub channel_open_mask: u32,
    pub timing_flags: u32,
    pub video_packets: u64,
    pub video_access_units: u64,
    pub audio_packets: u64,
    pub accepted_writes: u64,
    pub rejected_writes: u64,
    pub nacks: u64,
    pub plis: u64,
    pub twcc_packets: u64,
    pub last_send_ns: u64,
    pub max_send_ns: u64,
    pub present_count: u32,
    pub decoded_frames: u32, // Former ABI-7 padding. Includes intentional headless decode.
    pub sync_qpc_time: i64,
    pub rendered_frames: u64,
    pub dropped_frames: u64,
    pub voice_frames_queued: u64,
    pub volume_percent: i32,
    pub muted: u8,
    pub voice_enabled: u8,
    pub _pad2: u16,
    pub voice_packets_sent: u64,
    pub jitter_budget_ms: u32,
    pub sps_patched: u8,
    pub _pad3: [u8; 3],
    pub packets_lost: u64,
    pub packets_late: u64,
    pub last_decode_us: u64,
    pub rtt_us: u64,
    pub jitter_us: u64,
    pub video_bytes_rx: u64,
    pub recording_lost: u64,
    pub stale_observations: u64,
    pub state_changes: u64,
    pub stale_reports: u64,
    pub controller_handoffs: u64,
    pub max_handoff_us: u64,
}

thread_local! {
    static LAST_ERROR: RefCell<String> = const { RefCell::new(String::new()) };
}

pub(crate) fn set_last_error(message: impl Into<String>) {
    let msg = message.into();
    LAST_ERROR.with(|cell| *cell.borrow_mut() = msg);
}

pub(crate) fn clear_last_error() {
    LAST_ERROR.with(|cell| cell.borrow_mut().clear());
}

pub(crate) fn ffi_guard<F>(f: F) -> i32
where
    F: FnOnce() -> Result<(), (i32, String)>,
{
    clear_last_error();
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(())) => AR_OK,
        Ok(Err((code, msg))) => {
            set_last_error(msg);
            code
        }
        Err(payload) => {
            let text = payload
                .downcast_ref::<&str>()
                .map(|s| (*s).to_string())
                .or_else(|| payload.downcast_ref::<String>().cloned())
                .unwrap_or_else(|| "unknown Rust panic".to_string());
            set_last_error(format!("panic caught across FFI boundary: {text}"));
            AR_ERR_PANIC
        }
    }
}

fn copy_out_bytes(src: &[u8], buf: *mut u8, cap: usize, out_len: *mut usize) -> Result<(), (i32, String)> {
    if out_len.is_null() {
        return Err((AR_ERR_INVALID_ARG, "out_len pointer is null".into()));
    }
    unsafe { *out_len = src.len() };
    if buf.is_null() || cap < src.len() {
        return Err((AR_ERR_INVALID_ARG, format!("output buffer too small (need {} bytes)", src.len())));
    }
    if !src.is_empty() {
        unsafe { std::ptr::copy_nonoverlapping(src.as_ptr(), buf, src.len()) };
    }
    Ok(())
}

unsafe fn session_ref<'a>(handle: *mut c_void) -> Result<&'a MediaSession, (i32, String)> {
    if handle.is_null() {
        return Err((AR_ERR_INVALID_ARG, "session handle is null".into()));
    }
    Ok(unsafe { &*(handle as *const MediaSession) })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_abi_info(out_info: *mut ArMediaAbiInfo) -> i32 {
    ffi_guard(|| {
        if out_info.is_null() {
            return Err((AR_ERR_INVALID_ARG, "out_info pointer is null".into()));
        }
        let (capabilities, detected_decode_tier) = d3d12::probe_capabilities();
        let info = ArMediaAbiInfo {
            abi_version: AR_MEDIA_ABI_VERSION,
            struct_size_config: size_of::<ArSessionConfig>() as u32,
            struct_size_callbacks: size_of::<ArSessionCallbacks>() as u32,
            struct_size_telemetry: size_of::<ArMediaTelemetry>() as u32,
            struct_size_frame: size_of::<ArVideoFrame>() as u32,
            qpc_frequency: d3d12::qpc_frequency(),
            capabilities,
            detected_decode_tier,
        };
        unsafe { *out_info = info };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_last_error(buf: *mut u8, cap: usize) -> usize {
    catch_unwind(AssertUnwindSafe(|| {
        LAST_ERROR.with(|cell| {
            let s = cell.borrow();
            let bytes = s.as_bytes();
            if buf.is_null() || cap == 0 {
                return bytes.len();
            }
            let n = bytes.len().min(cap);
            if n > 0 {
                unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), buf, n) };
            }
            bytes.len()
        })
    }))
    .unwrap_or(0)
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_create(
    config: *const ArSessionConfig,
    callbacks: *const ArSessionCallbacks,
    out_handle: *mut *mut c_void,
) -> i32 {
    ffi_guard(|| {
        if config.is_null() || out_handle.is_null() {
            return Err((AR_ERR_INVALID_ARG, "config or out_handle is null".into()));
        }
        let cfg = unsafe { *config };
        if cfg.abi_version != AR_MEDIA_ABI_VERSION
            || cfg.struct_size != size_of::<ArSessionConfig>() as u32
        {
            return Err((
                AR_ERR_ABI_MISMATCH,
                format!(
                    "ArSessionConfig ABI mismatch: got v{} size {}, expected v{} size {}",
                    cfg.abi_version,
                    cfg.struct_size,
                    AR_MEDIA_ABI_VERSION,
                    size_of::<ArSessionConfig>()
                ),
            ));
        }
        let cbs = if callbacks.is_null() {
            ArSessionCallbacks::default()
        } else {
            let c = unsafe { *callbacks };
            if c.struct_size != size_of::<ArSessionCallbacks>() as u32 {
                return Err((
                    AR_ERR_ABI_MISMATCH,
                    format!(
                        "ArSessionCallbacks size mismatch: got {}, expected {}",
                        c.struct_size,
                        size_of::<ArSessionCallbacks>()
                    ),
                ));
            }
            c
        };
        let session = MediaSession::create(cfg, cbs)?;
        unsafe { *out_handle = Box::into_raw(Box::new(session)) as *mut c_void };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_get_offer(
    handle: *mut c_void,
    buf: *mut u8,
    cap: usize,
    out_len: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        copy_out_bytes(session.offer_sdp().as_bytes(), buf, cap, out_len)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_get_local_candidates(
    handle: *mut c_void,
    buf: *mut u8,
    cap: usize,
    out_len: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        copy_out_bytes(session.local_candidates_text().as_bytes(), buf, cap, out_len)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_accept_answer(
    handle: *mut c_void,
    sdp: *const u8,
    len: usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if sdp.is_null() || len == 0 {
            return Err((AR_ERR_INVALID_ARG, "SDP answer is empty".into()));
        }
        let text = std::str::from_utf8(unsafe { slice::from_raw_parts(sdp, len) })
            .map_err(|e| (AR_ERR_INVALID_ARG, format!("invalid UTF-8 SDP answer: {e}")))?;
        session.accept_answer(text)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_add_remote_ice(
    handle: *mut c_void,
    lines: *const u8,
    len: usize,
    configured_csv: *const u8,
    cfg_len: usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        let ice_text = if lines.is_null() || len == 0 {
            ""
        } else {
            std::str::from_utf8(unsafe { slice::from_raw_parts(lines, len) })
                .map_err(|e| (AR_ERR_INVALID_ARG, format!("invalid UTF-8 ICE lines: {e}")))?
        };
        let cfg_text = if configured_csv.is_null() || cfg_len == 0 {
            ""
        } else {
            std::str::from_utf8(unsafe { slice::from_raw_parts(configured_csv, cfg_len) })
                .map_err(|e| (AR_ERR_INVALID_ARG, format!("invalid UTF-8 configured endpoints: {e}")))?
        };
        session.add_remote_ice(ice_text, cfg_text)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_send_channel_text(
    handle: *mut c_void,
    channel_kind: u32,
    text: *const u8,
    len: usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if text.is_null() || len == 0 {
            return Err((AR_ERR_INVALID_ARG, "channel text is empty".into()));
        }
        let body = std::str::from_utf8(unsafe { slice::from_raw_parts(text, len) })
            .map_err(|e| (AR_ERR_INVALID_ARG, format!("invalid UTF-8 channel text: {e}")))?;
        session.send_channel_text(channel_kind, body)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_send_controller(
    handle: *mut c_void,
    bytes: *const u8,
    len: usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if bytes.is_null() || !matches!(len, 15 | 38) {
            return Err((AR_ERR_INVALID_ARG, "invalid controller packet length".into()));
        }
        session.send_controller(unsafe { slice::from_raw_parts(bytes, len) })
    })
}

/// Experimental authorization (0) or one idle Guide click (1). The native
/// transport owns both reports, including the release during a handoff.
#[unsafe(no_mangle)]
pub extern "C" fn ar_media_controller_idle_v1(handle: *mut c_void, action: u32) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        let accepted = match action {
            0 => session.controller.prepare(),
            1 => session.controller.idle_guide(),
            _ => return Err((AR_ERR_INVALID_ARG, "invalid idle controller action".into())),
        };
        if !accepted {
            return Err((AR_ERR_NOT_READY, "controller unavailable or in use".into()));
        }
        session.wake();
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_controller_attach(handle: *mut c_void, out: *mut u64) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if out.is_null() || !out.is_aligned() { return Err((AR_ERR_INVALID_ARG, "missing lease".into())); }
        if session.telemetry().channel_open_mask & AR_CHANNEL_INPUT == 0 {
            return Err((AR_ERR_NOT_READY, "input channel closed".into()));
        }
        let id = session.controller.attach().ok_or((AR_ERR_STATE, "input already owned".into()))?;
        unsafe { *out = id; }
        session.wake();
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_controller_detach(handle: *mut c_void, id: u64) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        session.controller.detach(id);
        session.wake();
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_controller_current(handle: *mut c_void, id: u64) -> i32 {
    ffi_guard(|| {
        if unsafe { session_ref(handle)? }.controller.current(id) { Ok(()) }
        else { Err((AR_ERR_STATE, "input lease revoked".into())) }
    })
}

/// Success denotes a queue handoff. Transport acceptance is counted by the only SCTP writer.
#[unsafe(no_mangle)]
pub extern "C" fn ar_media_controller_write(handle: *mut c_void, id: u64, pad: crate::control::Pad, at: i64) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        let accepted = session.controller.submit(id, pad, at);
        session.wake();
        if accepted { Ok(()) } else { Err((AR_ERR_QUEUE_FULL, "controller queue unavailable".into())) }
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_get_swapchain(
    handle: *mut c_void,
    out_swapchain: *mut *mut c_void,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if out_swapchain.is_null() {
            return Err((AR_ERR_INVALID_ARG, "out_swapchain is null".into()));
        }
        unsafe { *out_swapchain = session.clone_swapchain_raw() };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_resize_swapchain(
    handle: *mut c_void,
    width: u32,
    height: u32,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        session.resize_swapchain(width, height)
    })
}

/// A zero token immediately revokes recording consent. A new token invalidates queued exports.
#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_recording(handle: *mut c_void, token: u64) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        session.video.recording.store(token, std::sync::atomic::Ordering::Release);
        if token != 0 {
            session.video.request_idr.store(true, std::sync::atomic::Ordering::Release);
        }
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_channel_v1(handle:*mut c_void,generation:u64,output:*mut u64)->i32{
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if generation!=session.generation || output.is_null() || !output.is_aligned() {
            return Err((AR_ERR_INVALID_ARG, "invalid channel snapshot".into()));
        }
        unsafe {output.write(session.messages.read());}
        Ok(())
    })
}

/// Read up to 240 frame timings after a sequence, or look up a single decoder output by QPC.
#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_timings(
    handle: *mut c_void, after: u64, ticks: i64, output: *mut crate::clock::FrameTiming,
    capacity: usize, stride: usize, written: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if written.is_null() || !written.is_aligned() || output.is_null() || !output.is_aligned()
            || stride != size_of::<crate::clock::FrameTiming>() || !(1..=240).contains(&capacity)
            || ticks < 0 {
            return Err((AR_ERR_INVALID_ARG, "invalid timing buffer".into()));
        }
        // Callers initialize the destination and lend it exclusively for this call.
        let dest = unsafe { slice::from_raw_parts_mut(output, capacity) };
        let history = session.video.history.lock().map_err(|_| (AR_ERR_STATE, "clock closed".into()))?;
        let count = if ticks == 0 { history.read(after, dest) }
            else if let Some(row) = history.find(ticks) { dest[0] = row; 1 }
            else { 0 };
        unsafe { *written = count; }
        Ok(())
    })
}

/// # Safety
/// Pass each non-null ticket returned by a successful pull exactly once, after GPU reads finish.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_media_release_picture(lease: *const c_void) {
    if !lease.is_null() {
        unsafe { drop(std::sync::Arc::<()>::from_raw(lease.cast())); }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_pull_frame(
    handle: *mut c_void,
    timeout_ms: u32,
    out_frame: *mut ArVideoFrame,
    lease: *mut *const c_void,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if out_frame.is_null() {
            return Err((AR_ERR_INVALID_ARG, "out_frame is null".into()));
        }
        if lease.is_null() || !lease.is_aligned() || !out_frame.is_aligned() ||
            unsafe { (*out_frame).struct_size as usize } != size_of::<ArVideoFrame>() {
            return Err((AR_ERR_INVALID_ARG, "invalid frame lease or layout".into()));
        }
        unsafe { lease.write(std::ptr::null()); }
        let Some((picture, tier)) = session.pull_frame(Duration::from_millis(u64::from(timeout_ms))) else {
            return Err((AR_ERR_NOT_READY, "no new decoded frame".into()));
        };
        let frame = picture.frame;
        unsafe { lease.write(std::sync::Arc::into_raw(picture.ticket).cast()); }
        let out = ArVideoFrame {
            struct_size: size_of::<ArVideoFrame>() as u32,
            width: frame.width,
            height: frame.height,
            decode_tier: tier,
            pts_ns: frame.pts_ns,
            decoded_qpc: frame.decoded_qpc,
            fence_value: frame.fence_value,
            d3d12_resource: frame.resource.into_raw(),
            d3d12_fence: frame.fence.into_raw(),
        };
        unsafe { *out_frame = out };
        Ok(())
    })
}

/// Decodes an Annex B H.264 stream (e.g. `bars-320x180.h264`) through the real
/// MediaEngine decoder + D3D12 NV12 bridge and returns an `AddRef`'d `ArVideoFrame`
/// for zero-copy C# Vision parity verification.
#[unsafe(no_mangle)]
pub extern "C" fn ar_media_decode_annex_b_test(
    annex_b: *const u8,
    len: usize,
    force_software: u8,
    out_frame: *mut ArVideoFrame,
) -> i32 {
    let mode = if force_software != 0 { 2 } else { 0 };
    ar_media_decode_annex_b_test_tier(annex_b, len, mode, out_frame)
}

/// `mode`: `0` = auto (Tier 1 native `ID3D12VideoDecoder`), `1` = force Tier 2 DXVA MFT, `2` = force Tier 3 SW MFT.
#[unsafe(no_mangle)]
pub extern "C" fn ar_media_decode_annex_b_test_tier(
    annex_b: *const u8,
    len: usize,
    mode: u32,
    out_frame: *mut ArVideoFrame,
) -> i32 {
    ffi_guard(|| {
        if annex_b.is_null() || len == 0 || out_frame.is_null() {
            return Err((AR_ERR_INVALID_ARG, "invalid annex_b or out_frame pointer".into()));
        }
        let stream = unsafe { slice::from_raw_parts(annex_b, len) };
        let aus = decode::split_annex_b_aus(stream);
        if aus.is_empty() {
            return Err((AR_ERR_INVALID_ARG, "no H.264 access units found".into()));
        }
        let mut decoder = H264Decoder::new_with_mode(mode, 320, 180)
            .map_err(|e| (AR_ERR_GPU, e))?;
        let use_warp = mode == 2;
        let mut presenter = D3D12Presenter::create(320, 180, false, false, use_warp)?;
        let mut last_exported = None;

        for (idx, (au, is_idr)) in aus.iter().enumerate() {
            let frames = decoder
                .decode_au(au, (idx as u32) * 1500, *is_idr, false, d3d12::qpc_now())
                .map_err(|e| (AR_ERR_GPU, e))?;
            for f in frames {
                last_exported = Some(export_frame(&decoder, &mut presenter, f)?);
            }
        }
        if last_exported.is_none() {
            for f in decoder.flush(d3d12::qpc_now()).map_err(|e| (AR_ERR_GPU, e))? {
                last_exported = Some(export_frame(&decoder, &mut presenter, f)?);
            }
        }
        let frame = last_exported
            .ok_or_else(|| (AR_ERR_NOT_READY, "decoder produced no NV12 output frames".into()))?;
        let out = ArVideoFrame {
            struct_size: size_of::<ArVideoFrame>() as u32,
            width: frame.width,
            height: frame.height,
            decode_tier: decoder.tier as u32,
            pts_ns: frame.pts_ns,
            decoded_qpc: frame.decoded_qpc,
            fence_value: frame.fence_value,
            d3d12_resource: frame.resource.into_raw(),
            d3d12_fence: frame.fence.into_raw(),
        };
        unsafe { *out_frame = out };
        Ok(())
    })
}

struct StandaloneDecoder {
    pending: VecDeque<DecodedFrame>,
    presenter: D3D12Presenter,
    decoder: H264Decoder,
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_warmup(hint_width: u32, hint_height: u32) -> i32 {
    ffi_guard(|| {
        let mut decoder = H264Decoder::new_with_hint(false, hint_width, hint_height)
            .map_err(|e| (AR_ERR_GPU, e))?;
        if hint_width > 0 && hint_height > 0 {
            let mut presenter = D3D12Presenter::acquire_headless(hint_width, hint_height, false)?;
            if decoder.tier == decode::DecodeTier::D3D11Mft
                && let (Some(dev), Some(ctx)) = (decoder.d3d11_device(), decoder.d3d11_context())
            {
                let _ = presenter.preallocate_shared_bridge(dev, ctx, hint_width, hint_height);
            }
            presenter.recycle_headless();
        }
        let _ = &mut decoder;
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_decoder_create(
    force_software: u8,
    out_decoder: *mut *mut c_void,
) -> i32 {
    ar_media_decoder_create_ex(force_software, 0, 0, 0, 0, out_decoder)
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_decoder_create_ex(
    force_software: u8,
    hint_width: u32,
    hint_height: u32,
    hwnd: u64,
    low_latency: u8,
    out_decoder: *mut *mut c_void,
) -> i32 {
    ffi_guard(|| {
        if out_decoder.is_null() {
            return Err((AR_ERR_INVALID_ARG, "out_decoder is null".into()));
        }
        let decoder = H264Decoder::new_with_hint(force_software != 0, hint_width, hint_height)
            .map_err(|e| (AR_ERR_GPU, e))?;
        let use_warp = force_software != 0;
        let w = if hint_width > 0 { hint_width } else { 320 };
        let h = if hint_height > 0 { hint_height } else { 180 };
        let mut presenter = if hwnd != 0 && !use_warp {
            D3D12Presenter::create_for_hwnd(hwnd as isize, w, h, low_latency != 0)?
        } else if !use_warp {
            D3D12Presenter::acquire_headless(w, h, low_latency != 0)?
        } else {
            D3D12Presenter::create(w, h, false, low_latency != 0, true)?
        };
        if hint_width > 0
            && hint_height > 0
            && decoder.tier == decode::DecodeTier::D3D11Mft
            && let (Some(dev), Some(ctx)) = (decoder.d3d11_device(), decoder.d3d11_context())
        {
            let _ = presenter.preallocate_shared_bridge(dev, ctx, hint_width, hint_height);
        }
        let boxed = Box::new(StandaloneDecoder {
            pending: VecDeque::new(),
            presenter,
            decoder,
        });
        unsafe { *out_decoder = Box::into_raw(boxed) as *mut c_void };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_decoder_present_stats(
    handle: *mut c_void,
    out_present_count: *mut u32,
    out_refresh_count: *mut u32,
    out_sync_qpc: *mut i64,
) -> i32 {
    ffi_guard(|| {
        if handle.is_null() {
            return Err((AR_ERR_INVALID_ARG, "decoder handle is null".into()));
        }
        let sd = unsafe { &*(handle as *const StandaloneDecoder) };
        let Some((present, refresh, qpc)) = sd.presenter.frame_statistics_full() else {
            return Err((AR_ERR_NOT_READY, "no DXGI frame statistics available".into()));
        };
        unsafe {
            if !out_present_count.is_null() { *out_present_count = present; }
            if !out_refresh_count.is_null() { *out_refresh_count = refresh; }
            if !out_sync_qpc.is_null() { *out_sync_qpc = qpc; }
        }
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_decoder_submit(
    handle: *mut c_void,
    annex_b: *const u8,
    len: usize,
    pts_ns: i64,
    idr: u8,
    discontinuity: u8,
    out_frame: *mut ArVideoFrame,
) -> i32 {
    ffi_guard(|| {
        if handle.is_null() || out_frame.is_null() {
            return Err((AR_ERR_INVALID_ARG, "handle or out_frame is null".into()));
        }
        let sd = unsafe { &mut *(handle as *mut StandaloneDecoder) };
        let qpc = d3d12::qpc_now();
        if !annex_b.is_null() && len > 0 {
            let bytes = unsafe { slice::from_raw_parts(annex_b, len) };
            let frames = sd
                .decoder
                .decode_au_ns(bytes, pts_ns, idr != 0, discontinuity != 0, qpc)
                .map_err(|e| (AR_ERR_GPU, e))?;
            sd.pending.extend(frames);
        } else {
            let frames = sd.decoder.flush(qpc).map_err(|e| (AR_ERR_GPU, e))?;
            sd.pending.extend(frames);
        }
        let Some(frame) = sd.pending.pop_front() else {
            return Err((AR_ERR_NOT_READY, "no decoded frame ready".into()));
        };
        let exported = export_frame(&sd.decoder, &mut sd.presenter, frame)?;
        if sd.presenter.has_swapchain() {
            sd.presenter.present_nv12(&exported)?;
            sd.presenter.finish_picture(&sd.decoder, &exported)?;
        }
        let out = ArVideoFrame {
            struct_size: size_of::<ArVideoFrame>() as u32,
            width: exported.width,
            height: exported.height,
            decode_tier: sd.decoder.tier as u32,
            pts_ns: exported.pts_ns,
            decoded_qpc: exported.decoded_qpc,
            fence_value: exported.fence_value,
            d3d12_resource: exported.resource.into_raw(),
            d3d12_fence: exported.fence.into_raw(),
        };
        unsafe { *out_frame = out };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_decoder_destroy(handle: *mut c_void) -> i32 {
    ffi_guard(|| {
        if handle.is_null() {
            return Ok(());
        }
        let mut sd = unsafe { Box::from_raw(handle as *mut StandaloneDecoder) };
        sd.pending.clear();
        drop(sd.decoder);
        sd.presenter.recycle_headless();
        Ok(())
    })
}

pub(crate) fn export_frame(
    decoder: &H264Decoder,
    presenter: &mut D3D12Presenter,
    frame: DecodedFrame,
) -> Result<d3d12::ExportedD3D12Frame, (i32, String)> {
    match frame {
        DecodedFrame::D3D12Texture(exported) => Ok(exported),
        DecodedFrame::D3D11Texture { sample, texture, subresource, width, height, pts_ns, decoded_qpc } => {
            let (Some(dev), Some(ctx)) = (decoder.d3d11_device(), decoder.d3d11_context()) else {
                return Err((AR_ERR_GPU, "missing D3D11 device for DXVA frame".into()));
            };
            let result = presenter.import_d3d11_nv12(dev, ctx, &texture, subresource, width, height, pts_ns, decoded_qpc);
            drop(sample);
            result
        }
        DecodedFrame::CpuNv12 { y, uv, width, height, pts_ns, decoded_qpc } => {
            presenter.upload_cpu_nv12(&y, &uv, width, height, pts_ns, decoded_qpc)
        }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_allow_voice(handle: *mut c_void, accepted: u8) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        session.allow_voice(accepted != 0)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_create_voice_offer(
    handle: *mut c_void,
    buf: *mut u8,
    cap: usize,
    out_len: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        let sdp = session.create_voice_offer()?;
        copy_out_bytes(sdp.as_bytes(), buf, cap, out_len)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_request_keyframe(handle: *mut c_void) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        session.request_keyframe()
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_get_decoder_sequence(
    handle: *mut c_void,
    buf: *mut u8,
    cap: usize,
    out_len: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        let seq = session.decoder_sequence();
        copy_out_bytes(seq.as_bytes(), buf, cap, out_len)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_set_caption_tap(
    handle: *mut c_void,
    callback: Option<crate::audio::CaptionCallback>,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        session.set_caption_tap(callback)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_set_volume(
    handle: *mut c_void,
    percent: i32,
    muted: u8,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        session.set_volume(percent, muted != 0)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_send_voice_pcm(
    handle: *mut c_void,
    samples: *const f32,
    count: usize,
    lead_ms: i32,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if samples.is_null() || count == 0 {
            return Err((AR_ERR_INVALID_ARG, "voice PCM buffer is empty".into()));
        }
        session.send_voice_pcm(unsafe { slice::from_raw_parts(samples, count) }, lead_ms)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_telemetry(
    handle: *mut c_void,
    out_telemetry: *mut ArMediaTelemetry,
) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        if out_telemetry.is_null() {
            return Err((AR_ERR_INVALID_ARG, "out_telemetry is null".into()));
        }
        let size = unsafe { (*out_telemetry).struct_size };
        if size != 0 && size != size_of::<ArMediaTelemetry>() as u32 {
            return Err((
                AR_ERR_ABI_MISMATCH,
                format!(
                    "ArMediaTelemetry size mismatch: got {size}, expected {}",
                    size_of::<ArMediaTelemetry>()
                ),
            ));
        }
        unsafe { *out_telemetry = session.telemetry() };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_stop(handle: *mut c_void) -> i32 {
    ffi_guard(|| {
        let session = unsafe { session_ref(handle)? };
        session.stop();
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_session_destroy(handle: *mut c_void) -> i32 {
    ffi_guard(|| {
        if handle.is_null() {
            return Ok(());
        }
        let mut session = unsafe { Box::from_raw(handle as *mut MediaSession) };
        session.shutdown_and_join();
        Ok(())
    })
}

// Timestamp the jitter-buffer input on the GStreamer thread before entering
// managed code. A stall at this boundary is distinguishable from an interval
// before this pad. This is not a wire-level timestamp.
type IngressCallback = extern "C" fn(usize, usize, i64) -> i32;

extern "C" fn ingress(pad: usize, info: usize, client: Option<IngressCallback>) -> i32 {
    match client {
        Some(cb) => cb(pad, info, crate::d3d12::qpc_now()),
        None => 1, // GST_PAD_PROBE_OK
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_media_ingress_probe() -> extern "C" fn(usize, usize, Option<IngressCallback>) -> i32 {
    ingress
}

#[test]
fn ingress_clock_precedes_callback() {
    extern "C" fn observe(pad: usize, info: usize, at: i64) -> i32 {
        i32::from(pad == 5 && info == 7 && at > 0 && at <= crate::d3d12::qpc_now())
    }
    assert_eq!(ar_media_ingress_probe()(5, 7, Some(observe)), 1);
}
