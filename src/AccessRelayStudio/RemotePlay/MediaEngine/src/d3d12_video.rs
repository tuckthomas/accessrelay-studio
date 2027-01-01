//! Tier 1 native `ID3D12VideoDecoder` H.264 hardware decoder.
//! Eliminates Media Foundation negotiation and the D3D11→D3D12 cross-API bridge
//! copy by decoding Annex B access units directly into D3D12 `NV12` textures on
//! the process-wide shared `ID3D12Device`.

use std::{
    collections::HashMap,
    ffi::c_void,
    mem::size_of,
    sync::Mutex,
};

use windows::Win32::{
    Graphics::{
        Direct3D12::{
            D3D12_COMMAND_LIST_TYPE, D3D12_COMMAND_LIST_TYPE_VIDEO_DECODE,
            D3D12_COMMAND_QUEUE_DESC, D3D12_FENCE_FLAG_NONE, D3D12_HEAP_FLAG_NONE,
            D3D12_HEAP_PROPERTIES, D3D12_HEAP_TYPE_DEFAULT, D3D12_HEAP_TYPE_UPLOAD,
            D3D12_RESOURCE_BARRIER, D3D12_RESOURCE_BARRIER_0,
            D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_BARRIER_FLAG_NONE,
            D3D12_RESOURCE_BARRIER_TYPE_TRANSITION, D3D12_RESOURCE_DESC,
            D3D12_RESOURCE_DIMENSION_BUFFER, D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS, D3D12_RESOURCE_FLAG_NONE,
            D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_GENERIC_READ,
            D3D12_RESOURCE_STATES, D3D12_RESOURCE_TRANSITION_BARRIER,
            D3D12_TEXTURE_LAYOUT_ROW_MAJOR, D3D12_TEXTURE_LAYOUT_UNKNOWN,
            ID3D12CommandAllocator, ID3D12CommandList, ID3D12CommandQueue, ID3D12Device,
            ID3D12Fence, ID3D12Resource,
        },
        Dxgi::Common::{DXGI_FORMAT, DXGI_FORMAT_NV12, DXGI_RATIONAL, DXGI_SAMPLE_DESC},
    },
};
use windows::core::{GUID, HRESULT, IUnknown, Interface};

use crate::{
    d3d12::{self, ExportedD3D12Frame},
    sps::{self, MmcoOp, PpsInfo, SliceHeader, SpsInfo},
};

const IID_ID3D12_VIDEO_DEVICE: GUID = GUID::from_u128(0x1f052807_0b46_4acc_8a89_364f793718a4);
const IID_ID3D12_VIDEO_DECODER: GUID = GUID::from_u128(0xc59b6bdc_7720_4074_a136_17a156037470);
const IID_ID3D12_VIDEO_DECODER_HEAP: GUID = GUID::from_u128(0x0946b7c9_ebf6_4047_bb73_8683e27dbb1f);
const IID_ID3D12_VIDEO_DECODE_COMMAND_LIST: GUID =
    GUID::from_u128(0x3b60536e_ad29_4e64_a269_f853837e5e53);

// D3D12_VIDEO_DECODE_PROFILE_H264 (DXVA2_ModeH264_E / VLD_NoFGT)
const D3D12_VIDEO_DECODE_PROFILE_H264: GUID =
    GUID::from_u128(0x1b81be68_a0c7_11d3_b984_00c04f2e73c5);

const D3D12_FEATURE_VIDEO_DECODE_SUPPORT: u32 = 0;
const D3D12_VIDEO_DECODE_SUPPORT_FLAG_SUPPORTED: u32 = 0x1;
const D3D12_VIDEO_DECODE_CONFIG_HEIGHT_ALIGN_32: u32 = 0x1;
const D3D12_VIDEO_DECODE_CONFIG_REF_ONLY_REQUIRED: u32 = 0x4;

const D3D12_VIDEO_DECODE_ARG_PIC_PARAMS: u32 = 0;
const D3D12_VIDEO_DECODE_ARG_QMATRIX: u32 = 1;
const D3D12_VIDEO_DECODE_ARG_SLICE_CONTROL: u32 = 2;

const STATE_VIDEO_DECODE_READ: D3D12_RESOURCE_STATES = D3D12_RESOURCE_STATES(0x1_0000);
const STATE_VIDEO_DECODE_WRITE: D3D12_RESOURCE_STATES = D3D12_RESOURCE_STATES(0x2_0000);

const RING_SLOTS: usize = 4;
const MAX_DPB_SLOTS: usize = 16 + RING_SLOTS;
const INITIAL_BITSTREAM_CAP: usize = 512 * 1024;

#[repr(C, packed(1))]
#[derive(Clone, Copy)]
struct DxvaPicParamsH264 {
    w_frame_width_in_mbs_minus1: u16,
    w_frame_height_in_mbs_minus1: u16,
    curr_pic: u8,
    num_ref_frames: u8,
    w_bit_fields: u16,
    bit_depth_luma_minus8: u8,
    bit_depth_chroma_minus8: u8,
    reserved_16bits: u16,
    status_report_feedback_number: u32,
    ref_frame_list: [u8; 16],
    curr_field_order_cnt: [i32; 2],
    field_order_cnt_list: [[i32; 2]; 16],
    pic_init_qs_minus26: i8,
    chroma_qp_index_offset: i8,
    second_chroma_qp_index_offset: i8,
    continuation_flag: u8,
    pic_init_qp_minus26: i8,
    num_ref_idx_l0_active_minus1: u8,
    num_ref_idx_l1_active_minus1: u8,
    reserved_8bits_a: u8,
    frame_num_list: [u16; 16],
    used_for_reference_flags: u32,
    non_existing_frame_flags: u16,
    frame_num: u16,
    log2_max_frame_num_minus4: u8,
    pic_order_cnt_type: u8,
    log2_max_pic_order_cnt_lsb_minus4: u8,
    delta_pic_order_always_zero_flag: u8,
    direct_8x8_inference_flag: u8,
    entropy_coding_mode_flag: u8,
    pic_order_present_flag: u8,
    num_slice_groups_minus1: u8,
    slice_group_map_type: u8,
    deblocking_filter_control_present_flag: u8,
    redundant_pic_cnt_present_flag: u8,
    reserved_8bits_b: u8,
    slice_group_change_rate_minus1: u16,
    slice_group_map: [u8; 810],
}

#[repr(C, packed(1))]
#[derive(Clone, Copy)]
struct DxvaQmatrixH264 {
    b_scaling_lists_4x4: [[u8; 16]; 6],
    b_scaling_lists_8x8: [[u8; 64]; 2],
}

#[repr(C, packed(1))]
#[derive(Clone, Copy)]
struct DxvaSliceH264Short {
    bs_nal_unit_data_location: u32,
    slice_bytes_in_buffer: u32,
    w_bad_slice_chopping: u16,
}

const _: () = assert!(size_of::<DxvaPicParamsH264>() == 1040);
const _: () = assert!(size_of::<DxvaQmatrixH264>() == 224);
const _: () = assert!(size_of::<DxvaSliceH264Short>() == 10);

impl Default for DxvaPicParamsH264 {
    fn default() -> Self {
        Self {
            w_frame_width_in_mbs_minus1: 0,
            w_frame_height_in_mbs_minus1: 0,
            curr_pic: 0,
            num_ref_frames: 0,
            w_bit_fields: 0,
            bit_depth_luma_minus8: 0,
            bit_depth_chroma_minus8: 0,
            reserved_16bits: 0,
            status_report_feedback_number: 0,
            ref_frame_list: [0xFF; 16],
            curr_field_order_cnt: [0; 2],
            field_order_cnt_list: [[0; 2]; 16],
            pic_init_qs_minus26: 0,
            chroma_qp_index_offset: 0,
            second_chroma_qp_index_offset: 0,
            continuation_flag: 1,
            pic_init_qp_minus26: 0,
            num_ref_idx_l0_active_minus1: 0,
            num_ref_idx_l1_active_minus1: 0,
            reserved_8bits_a: 0,
            frame_num_list: [0xFFFF; 16],
            used_for_reference_flags: 0,
            non_existing_frame_flags: 0,
            frame_num: 0,
            log2_max_frame_num_minus4: 0,
            pic_order_cnt_type: 0,
            log2_max_pic_order_cnt_lsb_minus4: 0,
            delta_pic_order_always_zero_flag: 0,
            direct_8x8_inference_flag: 0,
            entropy_coding_mode_flag: 0,
            pic_order_present_flag: 0,
            num_slice_groups_minus1: 0,
            slice_group_map_type: 0,
            deblocking_filter_control_present_flag: 0,
            redundant_pic_cnt_present_flag: 0,
            reserved_8bits_b: 0,
            slice_group_change_rate_minus1: 0,
            slice_group_map: [0; 810],
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecodeConfiguration {
    decode_profile: GUID,
    bitstream_encryption: u32,
    interlace_type: u32,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecoderDesc {
    node_mask: u32,
    configuration: D3D12VideoDecodeConfiguration,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecoderHeapDesc {
    node_mask: u32,
    configuration: D3D12VideoDecodeConfiguration,
    decode_width: u32,
    decode_height: u32,
    format: DXGI_FORMAT,
    frame_rate: DXGI_RATIONAL,
    bit_rate: u32,
    max_decode_picture_buffer_count: u32,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12FeatureDataVideoDecodeSupport {
    node_index: u32,
    configuration: D3D12VideoDecodeConfiguration,
    width: u32,
    height: u32,
    decode_format: DXGI_FORMAT,
    frame_rate: DXGI_RATIONAL,
    bit_rate: u32,
    support_flags: u32,
    configuration_flags: u32,
    decode_tier: u32,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecodeFrameArgument {
    arg_type: u32,
    size: u32,
    data: *mut c_void,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecodeReferenceFrames {
    num_texture_2ds: u32,
    pp_texture_2ds: *mut *mut c_void,
    p_subresources: *mut u32,
    pp_heaps: *mut *mut c_void,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecodeCompressedBitstream {
    p_buffer: *mut c_void,
    offset: u64,
    size: u64,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecodeConversionArguments {
    enable: i32,
    p_reference_texture_2d: *mut c_void,
    reference_subresource: u32,
    output_color_space: u32,
    decode_color_space: u32,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecodeInputStreamArguments {
    num_frame_arguments: u32,
    frame_arguments: [D3D12VideoDecodeFrameArgument; 10],
    reference_frames: D3D12VideoDecodeReferenceFrames,
    compressed_bitstream: D3D12VideoDecodeCompressedBitstream,
    p_heap: *mut c_void,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct D3D12VideoDecodeOutputStreamArguments {
    p_output_texture_2d: *mut c_void,
    output_subresource: u32,
    conversion_arguments: D3D12VideoDecodeConversionArguments,
}

// Raw vtable dispatch wrappers matching Windows SDK `d3d12video.h`.
unsafe fn video_device_check_feature_support(
    vdev: *mut c_void,
    feature: u32,
    data: *mut c_void,
    size: u32,
) -> HRESULT {
    type Fn = unsafe extern "system" fn(*mut c_void, u32, *mut c_void, u32) -> HRESULT;
    unsafe {
        let vtbl = *(vdev as *const *const *const c_void);
        let f: Fn = std::mem::transmute(*vtbl.add(3));
        f(vdev, feature, data, size)
    }
}

unsafe fn video_device_create_decoder(
    vdev: *mut c_void,
    desc: *const D3D12VideoDecoderDesc,
    riid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    type Fn = unsafe extern "system" fn(
        *mut c_void,
        *const D3D12VideoDecoderDesc,
        *const GUID,
        *mut *mut c_void,
    ) -> HRESULT;
    unsafe {
        let vtbl = *(vdev as *const *const *const c_void);
        let f: Fn = std::mem::transmute(*vtbl.add(4));
        f(vdev, desc, riid, out)
    }
}

unsafe fn video_device_create_decoder_heap(
    vdev: *mut c_void,
    desc: *const D3D12VideoDecoderHeapDesc,
    riid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    type Fn = unsafe extern "system" fn(
        *mut c_void,
        *const D3D12VideoDecoderHeapDesc,
        *const GUID,
        *mut *mut c_void,
    ) -> HRESULT;
    unsafe {
        let vtbl = *(vdev as *const *const *const c_void);
        let f: Fn = std::mem::transmute(*vtbl.add(5));
        f(vdev, desc, riid, out)
    }
}

unsafe fn video_cmd_close(cl: *mut c_void) -> HRESULT {
    type Fn = unsafe extern "system" fn(*mut c_void) -> HRESULT;
    unsafe {
        let vtbl = *(cl as *const *const *const c_void);
        let f: Fn = std::mem::transmute(*vtbl.add(9));
        f(cl)
    }
}

unsafe fn video_cmd_reset(cl: *mut c_void, alloc: *mut c_void) -> HRESULT {
    type Fn = unsafe extern "system" fn(*mut c_void, *mut c_void) -> HRESULT;
    unsafe {
        let vtbl = *(cl as *const *const *const c_void);
        let f: Fn = std::mem::transmute(*vtbl.add(10));
        f(cl, alloc)
    }
}

unsafe fn video_cmd_barrier(cl: *mut c_void, num: u32, barriers: *const D3D12_RESOURCE_BARRIER) {
    type Fn = unsafe extern "system" fn(*mut c_void, u32, *const D3D12_RESOURCE_BARRIER);
    unsafe {
        let vtbl = *(cl as *const *const *const c_void);
        let f: Fn = std::mem::transmute(*vtbl.add(12));
        f(cl, num, barriers);
    }
}

unsafe fn video_cmd_decode_frame(
    cl: *mut c_void,
    decoder: *mut c_void,
    out_args: *const D3D12VideoDecodeOutputStreamArguments,
    in_args: *const D3D12VideoDecodeInputStreamArguments,
) {
    type Fn = unsafe extern "system" fn(
        *mut c_void,
        *mut c_void,
        *const D3D12VideoDecodeOutputStreamArguments,
        *const D3D12VideoDecodeInputStreamArguments,
    );
    unsafe {
        let vtbl = *(cl as *const *const *const c_void);
        let f: Fn = std::mem::transmute(*vtbl.add(21));
        f(cl, decoder, out_args, in_args);
    }
}

pub enum D3D12DecodeError {
    /// Stream uses a feature not handled by the fast Tier 1 path (e.g. B-slices,
    /// interlaced fields, or unsupported driver config); caller should fall back to Tier 2 MFT.
    UnsupportedBitstream(String),
    Fatal(String),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum RefKind {
    Unused,
    ShortTerm,
    LongTerm(u32),
}

#[derive(Clone, Copy, Debug)]
struct DpbEntry {
    ref_kind: RefKind,
    frame_num: u16,
    poc: i32,
    order: u64,
}

impl Default for DpbEntry {
    fn default() -> Self {
        Self { ref_kind: RefKind::Unused, frame_num: 0, poc: 0, order: 0 }
    }
}

// DXVA RefFrameList is compact, but each PicEntry's low seven bits index
// D3D12_VIDEO_DECODE_REFERENCE_FRAMES directly. CurrPic uses that same slot
// numbering. Holes must stay null when old references leave the DPB.
struct ReferenceTable {
    textures: [*mut c_void; MAX_DPB_SLOTS],
    subresources: [u32; MAX_DPB_SLOTS],
    heaps: [*mut c_void; MAX_DPB_SLOTS],
    slots: usize,
    reads: [usize; 16],
    read_count: usize,
}

impl ReferenceTable {
    fn build(
        pic: &mut DxvaPicParamsH264,
        entries: &[DpbEntry],
        current: usize,
        heap: *mut c_void,
        texture: impl Fn(usize) -> *mut c_void,
    ) -> Result<Self, D3D12DecodeError> {
        if entries.len() > MAX_DPB_SLOTS || current >= entries.len() {
            return Err(D3D12DecodeError::Fatal("Invalid H.264 DPB slot".into()));
        }
        let mut table = Self {
            textures: [std::ptr::null_mut(); MAX_DPB_SLOTS],
            subresources: [0; MAX_DPB_SLOTS],
            heaps: [std::ptr::null_mut(); MAX_DPB_SLOTS],
            slots: entries.len(),
            reads: [0; 16],
            read_count: 0,
        };
        pic.curr_pic = current as u8;
        table.textures[current] = texture(current);
        table.heaps[current] = heap;
        for (slot, entry) in entries.iter().enumerate() {
            if slot == current || entry.ref_kind == RefKind::Unused {
                continue;
            }
            let i = table.read_count;
            if i == table.reads.len() {
                return Err(D3D12DecodeError::UnsupportedBitstream(
                    "More than 16 active H.264 reference pictures".into(),
                ));
            }
            let long_term = matches!(entry.ref_kind, RefKind::LongTerm(_));
            pic.ref_frame_list[i] = slot as u8 | (u8::from(long_term) << 7);
            pic.frame_num_list[i] = match entry.ref_kind {
                RefKind::LongTerm(index) => index as u16,
                _ => entry.frame_num,
            };
            pic.field_order_cnt_list[i] = [entry.poc, entry.poc];
            pic.used_for_reference_flags |= 0b11u32 << (2 * i);
            table.textures[slot] = texture(slot);
            table.heaps[slot] = heap;
            table.reads[i] = slot;
            table.read_count += 1;
        }
        Ok(table)
    }

    fn read_slots(&self) -> &[usize] {
        &self.reads[..self.read_count]
    }

    // The arrays stay on this submission's stack through DecodeFrame. The
    // heap state owns the underlying resources through fence retirement.
    fn arguments(&mut self) -> D3D12VideoDecodeReferenceFrames {
        D3D12VideoDecodeReferenceFrames {
            num_texture_2ds: self.slots as u32,
            pp_texture_2ds: self.textures.as_mut_ptr(),
            p_subresources: self.subresources.as_mut_ptr(),
            pp_heaps: self.heaps.as_mut_ptr(),
        }
    }
}

struct VideoHeapState {
    coded_width: u32,
    coded_height: u32,
    max_refs: u32,
    heap: IUnknown,
    dpb_textures: Vec<ID3D12Resource>,
    dpb_meta: Vec<DpbEntry>,
    next_slot: usize,
}

struct RingSlot {
    allocator: ID3D12CommandAllocator,
    bitstream: ID3D12Resource,
    bitstream_cap: usize,
    fence_value: u64,
}

pub struct D3D12VideoDecoder {
    device: ID3D12Device,
    video_device: IUnknown,
    decoder: IUnknown,
    queue: ID3D12CommandQueue,
    cmd_list: IUnknown,
    cmd_list_exec: ID3D12CommandList,
    fence: ID3D12Fence,
    completion: d3d12::QueueFence,
    fence_value: u64,
    ring: Vec<RingSlot>,
    ring_idx: usize,
    heap_state: Option<VideoHeapState>,
    sps_map: HashMap<u8, SpsInfo>,
    pps_map: HashMap<u8, PpsInfo>,
    feedback_num: u32,
    pic_order_counter: u64,
    prev_poc_msb: i32,
    prev_poc_lsb: i32,
    prev_frame_num_offset: i32,
    prev_frame_num: u32,
    pub display_width: u32,
    pub display_height: u32,
    awaiting_idr: bool,
    pub access_units: u64,
    pub decoded_frames: u64,
    pub dropped_corrupt: u64,
}

unsafe impl Send for D3D12VideoDecoder {}

static VIDEO_DECODER_POOL: Mutex<Option<D3D12VideoDecoder>> = Mutex::new(None);

impl D3D12VideoDecoder {
    pub(crate) fn after_present(&self, fence: &ID3D12Fence, value: u64) -> Result<(), (i32, String)> {
        self.completion.check().map_err(|e| (crate::abi::AR_ERR_GPU, e))?;
        if value != 0 {
            unsafe { self.queue.Wait(fence, value) }
                .map_err(|e| (crate::abi::AR_ERR_GPU, self.completion.fail(format!("Decoder queue wait failed: {e}"))))?;
        }
        Ok(())
    }

    /// Reuses a pooled `ID3D12VideoDecoder` + heap + DPB textures across sessions to avoid
    /// paying the ~140-160 ms NVDEC heap allocation on every reconnect or benchmark pass.
    pub fn acquire(hint_width: u32, hint_height: u32) -> Result<Self, String> {
        d3d12::check_retirement()?;
        let pooled = VIDEO_DECODER_POOL.lock().ok().and_then(|mut g| g.take());
        if let Some(mut vdec) = pooled && unsafe { vdec.device.GetDeviceRemovedReason() }.is_ok() {
            if hint_width > 0 && hint_height > 0 {
                if let Err(D3D12DecodeError::Fatal(msg)) = vdec.ensure_heap(hint_width, hint_height, 4) {
                    return Err(msg);
                }
                vdec.display_width = hint_width;
                vdec.display_height = hint_height;
            }
            return Ok(vdec);
        }
        Self::new(hint_width, hint_height)
    }

    pub fn recycle(mut self) {
        if unsafe { self.device.GetDeviceRemovedReason() }.is_err() { return; }
        if self.wait_for_fence(self.fence_value).is_err() { return; }
        self.reset_dpb();
        self.sps_map.clear();
        self.pps_map.clear();
        self.awaiting_idr = true;
        self.access_units = 0;
        self.decoded_frames = 0;
        self.dropped_corrupt = 0;
        if let Ok(mut pool) = VIDEO_DECODER_POOL.lock()
            && pool.is_none()
        {
            *pool = Some(self);
        }
    }

    pub fn new(hint_width: u32, hint_height: u32) -> Result<Self, String> {
        d3d12::check_retirement()?;
        let device = d3d12::shared_hw_d3d12_device().map_err(|(_, m)| m)?;
        unsafe {
            let mut vdev_ptr: *mut c_void = std::ptr::null_mut();
            let hr = device.query(&IID_ID3D12_VIDEO_DEVICE, &mut vdev_ptr);
            if hr.is_err() || vdev_ptr.is_null() {
                return Err("ID3D12VideoDevice unavailable on adapter".into());
            }
            let video_device = IUnknown::from_raw(vdev_ptr);

            let config = D3D12VideoDecodeConfiguration {
                decode_profile: D3D12_VIDEO_DECODE_PROFILE_H264,
                bitstream_encryption: 0,
                interlace_type: 0,
            };
            let check_w = hint_width.max(320);
            let check_h = hint_height.max(180);
            let mut support = D3D12FeatureDataVideoDecodeSupport {
                node_index: 0,
                configuration: config,
                width: check_w,
                height: check_h,
                decode_format: DXGI_FORMAT_NV12,
                frame_rate: DXGI_RATIONAL { Numerator: 60, Denominator: 1 },
                bit_rate: 0,
                support_flags: 0,
                configuration_flags: 0,
                decode_tier: 0,
            };
            let hr = video_device_check_feature_support(
                video_device.as_raw(),
                D3D12_FEATURE_VIDEO_DECODE_SUPPORT,
                &mut support as *mut _ as *mut c_void,
                size_of::<D3D12FeatureDataVideoDecodeSupport>() as u32,
            );
            if hr.is_err() || (support.support_flags & D3D12_VIDEO_DECODE_SUPPORT_FLAG_SUPPORTED) == 0 {
                return Err("H.264 D3D12 video decode not supported".into());
            }
            if (support.configuration_flags & D3D12_VIDEO_DECODE_CONFIG_REF_ONLY_REQUIRED) != 0 {
                return Err("D3D12 video decoder requires reference-only allocations".into());
            }

            let dec_desc = D3D12VideoDecoderDesc { node_mask: 0, configuration: config };
            let mut dec_ptr: *mut c_void = std::ptr::null_mut();
            let hr = video_device_create_decoder(
                video_device.as_raw(),
                &dec_desc,
                &IID_ID3D12_VIDEO_DECODER,
                &mut dec_ptr,
            );
            if hr.is_err() || dec_ptr.is_null() {
                return Err(format!("CreateVideoDecoder failed: {hr:?}"));
            }
            let decoder = IUnknown::from_raw(dec_ptr);

            let q_desc = D3D12_COMMAND_QUEUE_DESC {
                Type: D3D12_COMMAND_LIST_TYPE(D3D12_COMMAND_LIST_TYPE_VIDEO_DECODE.0),
                ..Default::default()
            };
            let queue: ID3D12CommandQueue = device
                .CreateCommandQueue(&q_desc)
                .map_err(|e| format!("CreateCommandQueue(VIDEO_DECODE) failed: {e}"))?;

            let mut ring = Vec::with_capacity(RING_SLOTS);
            for _ in 0..RING_SLOTS {
                let allocator: ID3D12CommandAllocator = device
                    .CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_VIDEO_DECODE)
                    .map_err(|e| format!("CreateCommandAllocator(VIDEO_DECODE) failed: {e}"))?;
                let bitstream = create_upload_buffer(&device, INITIAL_BITSTREAM_CAP as u64)?;
                ring.push(RingSlot {
                    allocator,
                    bitstream,
                    bitstream_cap: INITIAL_BITSTREAM_CAP,
                    fence_value: 0,
                });
            }

            let cmd_list_exec: ID3D12CommandList = device
                .CreateCommandList(
                    0,
                    D3D12_COMMAND_LIST_TYPE_VIDEO_DECODE,
                    &ring[0].allocator,
                    None,
                )
                .map_err(|e| format!("CreateCommandList(VIDEO_DECODE) failed: {e}"))?;
            let mut cl_ptr: *mut c_void = std::ptr::null_mut();
            let hr = cmd_list_exec.query(&IID_ID3D12_VIDEO_DECODE_COMMAND_LIST, &mut cl_ptr);
            if hr.is_err() || cl_ptr.is_null() {
                return Err(format!("ID3D12VideoDecodeCommandList query failed: {hr:?}"));
            }
            let cmd_list = IUnknown::from_raw(cl_ptr);
            let _ = video_cmd_close(cmd_list.as_raw());

            let fence: ID3D12Fence = device
                .CreateFence(0, D3D12_FENCE_FLAG_NONE)
                .map_err(|e| format!("CreateFence(VIDEO_DECODE) failed: {e}"))?;
            let completion = d3d12::QueueFence::new()?;

            let mut this = Self {
                device,
                video_device,
                decoder,
                queue,
                cmd_list,
                cmd_list_exec,
                fence,
                completion,
                fence_value: 0,
                ring,
                ring_idx: 0,
                heap_state: None,
                sps_map: HashMap::new(),
                pps_map: HashMap::new(),
                feedback_num: 1,
                pic_order_counter: 0,
                prev_poc_msb: 0,
                prev_poc_lsb: 0,
                prev_frame_num_offset: 0,
                prev_frame_num: 0,
                display_width: hint_width,
                display_height: hint_height,
                awaiting_idr: true,
                access_units: 0,
                decoded_frames: 0,
                dropped_corrupt: 0,
            };

            if hint_width > 0 && hint_height > 0 {
                let _ = this.ensure_heap(hint_width, hint_height, 4);
            }
            Ok(this)
        }
    }

    fn wait_for_fence(&self, value: u64) -> Result<(), D3D12DecodeError> {
        self.completion.wait(&self.fence, value).map_err(D3D12DecodeError::Fatal)
    }

    fn ensure_heap(&mut self, width: u32, height: u32, max_refs: u32) -> Result<(), D3D12DecodeError> {
        let refs = max_refs.max(2).min(16);
        let config = D3D12VideoDecodeConfiguration {
            decode_profile: D3D12_VIDEO_DECODE_PROFILE_H264,
            bitstream_encryption: 0,
            interlace_type: 0,
        };
        let mut support = D3D12FeatureDataVideoDecodeSupport {
            node_index: 0,
            configuration: config,
            width,
            height,
            decode_format: DXGI_FORMAT_NV12,
            frame_rate: DXGI_RATIONAL { Numerator: 60, Denominator: 1 },
            bit_rate: 0,
            support_flags: 0,
            configuration_flags: 0,
            decode_tier: 0,
        };
        unsafe {
            let hr = video_device_check_feature_support(
                self.video_device.as_raw(),
                D3D12_FEATURE_VIDEO_DECODE_SUPPORT,
                &mut support as *mut _ as *mut c_void,
                size_of::<D3D12FeatureDataVideoDecodeSupport>() as u32,
            );
            if hr.is_err() || (support.support_flags & D3D12_VIDEO_DECODE_SUPPORT_FLAG_SUPPORTED) == 0 {
                return Err(D3D12DecodeError::UnsupportedBitstream(
                    format!("D3D12 video decode unsupported for {width}x{height}"),
                ));
            }
            if (support.configuration_flags & D3D12_VIDEO_DECODE_CONFIG_REF_ONLY_REQUIRED) != 0 {
                return Err(D3D12DecodeError::UnsupportedBitstream(
                    "D3D12 reference-only allocations required".into(),
                ));
            }
        }
        let h_align = if (support.configuration_flags & D3D12_VIDEO_DECODE_CONFIG_HEIGHT_ALIGN_32) != 0 {
            32
        } else {
            16
        };
        let coded_w = align_up(width, 16);
        let coded_h = align_up(height, h_align);

        if let Some(hs) = &self.heap_state
            && hs.coded_width == coded_w
            && hs.coded_height == coded_h
            && hs.max_refs >= refs
        {
            return Ok(());
        }

        self.wait_for_fence(self.fence_value)?;
        let pool_size = (refs as usize + RING_SLOTS).clamp(6, MAX_DPB_SLOTS);
        let heap_desc = D3D12VideoDecoderHeapDesc {
            node_mask: 0,
            configuration: config,
            decode_width: coded_w,
            decode_height: coded_h,
            format: DXGI_FORMAT_NV12,
            frame_rate: DXGI_RATIONAL { Numerator: 60, Denominator: 1 },
            bit_rate: 0,
            max_decode_picture_buffer_count: pool_size as u32,
        };
        let heap = unsafe {
            let mut heap_ptr: *mut c_void = std::ptr::null_mut();
            let hr = video_device_create_decoder_heap(
                self.video_device.as_raw(),
                &heap_desc,
                &IID_ID3D12_VIDEO_DECODER_HEAP,
                &mut heap_ptr,
            );
            if hr.is_err() || heap_ptr.is_null() {
                return Err(D3D12DecodeError::Fatal(format!("CreateVideoDecoderHeap failed: {hr:?}")));
            }
            IUnknown::from_raw(heap_ptr)
        };

        let mut dpb_textures = Vec::with_capacity(pool_size);
        for _ in 0..pool_size {
            let tex = create_nv12_texture(&self.device, coded_w, coded_h)
                .map_err(D3D12DecodeError::Fatal)?;
            dpb_textures.push(tex);
        }

        self.heap_state = Some(VideoHeapState {
            coded_width: coded_w,
            coded_height: coded_h,
            max_refs: refs,
            heap,
            dpb_textures,
            dpb_meta: vec![DpbEntry::default(); pool_size],
            next_slot: 0,
        });
        Ok(())
    }

    pub fn decode_au(
        &mut self,
        annex_b: &[u8],
        pts_ns: i64,
        idr: bool,
        discontinuity: bool,
        qpc_ticks: i64,
    ) -> Result<Option<ExportedD3D12Frame>, D3D12DecodeError> {
        self.completion.check().map_err(D3D12DecodeError::Fatal)?;
        if annex_b.is_empty() {
            return Ok(None);
        }
        if discontinuity {
            self.awaiting_idr = true;
            self.reset_dpb();
            if !idr {
                self.dropped_corrupt += 1;
                return Ok(None);
            }
        }

        let nalus = sps::find_annex_b_nalus(annex_b);
        let mut slices: Vec<(&[u8], SliceHeader)> = Vec::new();
        let mut active_sps: Option<SpsInfo> = None;
        let mut active_pps: Option<PpsInfo> = None;
        let mut is_idr = idr;

        for &(_, nal_start, nal_end) in &nalus {
            let nal = &annex_b[nal_start..nal_end];
            if nal.is_empty() {
                continue;
            }
            match nal[0] & 0x1F {
                7 => {
                    if let Some((info, _)) = sps::parse_sps(nal) {
                        if !info.frame_mbs_only_flag
                            || info.chroma_format_idc != 1
                            || info.bit_depth_luma_minus8 != 0
                            || info.bit_depth_chroma_minus8 != 0
                        {
                            return Err(D3D12DecodeError::UnsupportedBitstream(
                                "Non-progressive or non-8-bit 4:2:0 SPS".into(),
                            ));
                        }
                        self.sps_map.insert(info.sps_id, info);
                    }
                }
                8 => {
                    // Find any matching SPS (try id=0 first or scan sps_map).
                    if let Some(sps_ref) = self.sps_map.values().next()
                        && let Some(pps) = sps::parse_pps(nal, sps_ref)
                    {
                        if let Some(exact_sps) = self.sps_map.get(&pps.sps_id)
                            && let Some(exact_pps) = sps::parse_pps(nal, exact_sps)
                        {
                            self.pps_map.insert(exact_pps.pps_id, exact_pps);
                        } else {
                            self.pps_map.insert(pps.pps_id, pps);
                        }
                    }
                }
                1 | 5 => {
                    if (nal[0] & 0x1F) == 5 {
                        is_idr = true;
                    }
                    let (Some(pps), Some(sps)) = (
                        self.pps_map.values().next().cloned(),
                        self.pps_map
                            .values()
                            .next()
                            .and_then(|p| self.sps_map.get(&p.sps_id))
                            .cloned(),
                    ) else {
                        continue;
                    };
                    // Re-read PPS id from slice header if multiple PPS exist.
                    let hdr = sps::parse_slice_header(nal, &sps, &pps).ok_or_else(|| {
                        D3D12DecodeError::UnsupportedBitstream("Failed to parse slice header".into())
                    })?;
                    let (pps, sps) = if hdr.pps_id != pps.pps_id
                        && let Some(p2) = self.pps_map.get(&hdr.pps_id).cloned()
                        && let Some(s2) = self.sps_map.get(&p2.sps_id).cloned()
                    {
                        (p2, s2)
                    } else {
                        (pps, sps)
                    };
                    if hdr.field_pic_flag || hdr.slice_type == 1 {
                        return Err(D3D12DecodeError::UnsupportedBitstream(
                            "Interlaced or B-slice not supported in Tier 1 fast path".into(),
                        ));
                    }
                    if active_sps.is_none() {
                        active_sps = Some(sps);
                        active_pps = Some(pps);
                    }
                    slices.push((nal, hdr));
                }
                _ => {}
            }
        }

        if slices.is_empty() {
            return Ok(None);
        }
        if self.awaiting_idr {
            if !is_idr {
                self.dropped_corrupt += 1;
                return Ok(None);
            }
            self.awaiting_idr = false;
        }

        let sps = active_sps.unwrap();
        let pps = active_pps.unwrap();
        let first_hdr = &slices[0].1;

        self.display_width = sps.width.max(2);
        self.display_height = sps.height.max(2);
        self.ensure_heap(sps.width_mbs * 16, sps.height_mbs * 16, u32::from(sps.max_num_ref_frames))?;

        if is_idr {
            self.reset_dpb();
        }

        let poc = self.compute_poc(&sps, first_hdr, is_idr);
        let curr_slot = self.allocate_dpb_slot();

        // Build bitstream buffer with 00 00 01 start codes before every slice.
        let mut bitstream_bytes = Vec::with_capacity(annex_b.len() + 256);
        let mut slice_args = Vec::with_capacity(slices.len());
        for (nal, _) in &slices {
            let offset = bitstream_bytes.len() as u32;
            bitstream_bytes.extend_from_slice(&[0, 0, 1]);
            bitstream_bytes.extend_from_slice(nal);
            let slice_len = 3 + nal.len() as u32;
            slice_args.push(DxvaSliceH264Short {
                bs_nal_unit_data_location: offset,
                slice_bytes_in_buffer: slice_len,
                w_bad_slice_chopping: 0,
            });
        }
        let unpadded = bitstream_bytes.len();
        let aligned_len = align_up(unpadded.max(1) as u32, 128) as usize;
        let pad_len = aligned_len - unpadded;
        bitstream_bytes.resize(aligned_len + if pad_len < 128 { 128 } else { 0 }, 0);
        let submit_size = bitstream_bytes.len() as u64;

        // Build DXVA picture parameters and scaling matrices.
        let mut pic = DxvaPicParamsH264::default();
        pic.w_frame_width_in_mbs_minus1 = (sps.width_mbs.saturating_sub(1)) as u16;
        pic.w_frame_height_in_mbs_minus1 = (sps.height_mbs.saturating_sub(1)) as u16;
        pic.num_ref_frames = sps.max_num_ref_frames.max(1);
        let is_ref = first_hdr.nal_ref_idc != 0;
        let is_intra = first_hdr.slice_type == 2 || is_idr;
        let min_luma_bipred_8x8 = sps.level_idc >= 31;
        pic.w_bit_fields = (u16::from(sps.chroma_format_idc & 3) << 4)
            | (u16::from(is_ref) << 6)
            | (u16::from(pps.constrained_intra_pred_flag) << 7)
            | (u16::from(pps.weighted_pred_flag) << 8)
            | (u16::from(pps.weighted_bipred_idc & 3) << 9)
            | (1u16 << 11) // MbsConsecutiveFlag = 1
            | (u16::from(sps.frame_mbs_only_flag) << 12)
            | (u16::from(pps.transform_8x8_mode_flag) << 13)
            | (u16::from(min_luma_bipred_8x8) << 14)
            | (u16::from(is_intra) << 15);
        pic.bit_depth_luma_minus8 = sps.bit_depth_luma_minus8;
        pic.bit_depth_chroma_minus8 = sps.bit_depth_chroma_minus8;
        pic.status_report_feedback_number = self.feedback_num;
        self.feedback_num = self.feedback_num.wrapping_add(1).max(1);
        pic.curr_field_order_cnt = [poc, poc];
        pic.pic_init_qs_minus26 = pps.pic_init_qs_minus26;
        pic.chroma_qp_index_offset = pps.chroma_qp_index_offset;
        pic.second_chroma_qp_index_offset = pps.second_chroma_qp_index_offset;
        pic.continuation_flag = 1;
        pic.pic_init_qp_minus26 = pps.pic_init_qp_minus26;
        pic.num_ref_idx_l0_active_minus1 = first_hdr.num_ref_idx_l0_active_minus1;
        pic.num_ref_idx_l1_active_minus1 = first_hdr.num_ref_idx_l1_active_minus1;
        pic.frame_num = first_hdr.frame_num;
        pic.log2_max_frame_num_minus4 = sps.log2_max_frame_num_minus4;
        pic.pic_order_cnt_type = sps.pic_order_cnt_type;
        pic.log2_max_pic_order_cnt_lsb_minus4 = sps.log2_max_pic_order_cnt_lsb_minus4;
        pic.delta_pic_order_always_zero_flag = u8::from(sps.delta_pic_order_always_zero_flag);
        pic.direct_8x8_inference_flag = u8::from(sps.direct_8x8_inference_flag);
        pic.entropy_coding_mode_flag = u8::from(pps.entropy_coding_mode_flag);
        pic.pic_order_present_flag = u8::from(pps.bottom_field_pic_order_in_frame_present_flag);
        pic.num_slice_groups_minus1 = pps.num_slice_groups_minus1;
        pic.deblocking_filter_control_present_flag = u8::from(pps.deblocking_filter_control_present_flag);
        pic.redundant_pic_cnt_present_flag = u8::from(pps.redundant_pic_cnt_present_flag);

        let hs = self.heap_state.as_ref().unwrap();
        let mut references = ReferenceTable::build(
            &mut pic, &hs.dpb_meta, curr_slot, hs.heap.as_raw(),
            |slot| hs.dpb_textures[slot].as_raw(),
        )?;

        let qmatrix = DxvaQmatrixH264 {
            b_scaling_lists_4x4: pps.scaling_list_4x4,
            b_scaling_lists_8x8: pps.scaling_list_8x8,
        };

        // Pick next ring slot and wait only if its prior submission is still in flight.
        let r_idx = self.ring_idx % self.ring.len();
        self.ring_idx = self.ring_idx.wrapping_add(1);
        let wait_val = self.ring[r_idx].fence_value;
        self.wait_for_fence(wait_val)?;

        if self.ring[r_idx].bitstream_cap < bitstream_bytes.len() {
            let new_cap = bitstream_bytes.len().next_power_of_two().max(INITIAL_BITSTREAM_CAP);
            let new_buf = create_upload_buffer(&self.device, new_cap as u64)
                .map_err(D3D12DecodeError::Fatal)?;
            self.ring[r_idx].bitstream = new_buf;
            self.ring[r_idx].bitstream_cap = new_cap;
        }

        let out_tex = hs.dpb_textures[curr_slot].clone();
        let heap_raw = hs.heap.as_raw();
        let slot = &mut self.ring[r_idx];
        unsafe {
            let mut dst: *mut u8 = std::ptr::null_mut();
            slot.bitstream
                .Map(0, None, Some(&mut dst as *mut _ as *mut _))
                .map_err(|e| D3D12DecodeError::Fatal(format!("bitstream Map failed: {e}")))?;
            std::ptr::copy_nonoverlapping(bitstream_bytes.as_ptr(), dst, bitstream_bytes.len());
            slot.bitstream.Unmap(0, None);

            slot.allocator
                .Reset()
                .map_err(|e| D3D12DecodeError::Fatal(format!("video allocator Reset failed: {e}")))?;
            let hr = video_cmd_reset(self.cmd_list.as_raw(), slot.allocator.as_raw());
            if hr.is_err() {
                return Err(D3D12DecodeError::Fatal(format!("video cmd_list Reset failed: {hr:?}")));
            }

            let mut barriers = Vec::with_capacity(1 + references.read_count);
            barriers.push(transition_barrier(&out_tex, D3D12_RESOURCE_STATE_COMMON, STATE_VIDEO_DECODE_WRITE));
            for &s_idx in references.read_slots() {
                barriers.push(transition_barrier(
                    &hs.dpb_textures[s_idx],
                    D3D12_RESOURCE_STATE_COMMON,
                    STATE_VIDEO_DECODE_READ,
                ));
            }
            video_cmd_barrier(self.cmd_list.as_raw(), barriers.len() as u32, barriers.as_ptr());
            drop_barriers(barriers);

            let mut frame_args = [D3D12VideoDecodeFrameArgument {
                arg_type: 0,
                size: 0,
                data: std::ptr::null_mut(),
            }; 10];
            frame_args[0] = D3D12VideoDecodeFrameArgument {
                arg_type: D3D12_VIDEO_DECODE_ARG_PIC_PARAMS,
                size: size_of::<DxvaPicParamsH264>() as u32,
                data: &pic as *const _ as *mut c_void,
            };
            frame_args[1] = D3D12VideoDecodeFrameArgument {
                arg_type: D3D12_VIDEO_DECODE_ARG_QMATRIX,
                size: size_of::<DxvaQmatrixH264>() as u32,
                data: &qmatrix as *const _ as *mut c_void,
            };
            frame_args[2] = D3D12VideoDecodeFrameArgument {
                arg_type: D3D12_VIDEO_DECODE_ARG_SLICE_CONTROL,
                size: (slice_args.len() * size_of::<DxvaSliceH264Short>()) as u32,
                data: slice_args.as_ptr() as *mut c_void,
            };

            let in_args = D3D12VideoDecodeInputStreamArguments {
                num_frame_arguments: 3,
                frame_arguments: frame_args,
                reference_frames: references.arguments(),
                compressed_bitstream: D3D12VideoDecodeCompressedBitstream {
                    p_buffer: slot.bitstream.as_raw(),
                    offset: 0,
                    size: submit_size,
                },
                p_heap: heap_raw,
            };
            let out_args = D3D12VideoDecodeOutputStreamArguments {
                p_output_texture_2d: out_tex.as_raw(),
                output_subresource: 0,
                conversion_arguments: D3D12VideoDecodeConversionArguments {
                    enable: 0,
                    p_reference_texture_2d: std::ptr::null_mut(),
                    reference_subresource: 0,
                    output_color_space: 0,
                    decode_color_space: 0,
                },
            };
            video_cmd_decode_frame(self.cmd_list.as_raw(), self.decoder.as_raw(), &out_args, &in_args);

            let mut back = Vec::with_capacity(1 + references.read_count);
            back.push(transition_barrier(&out_tex, STATE_VIDEO_DECODE_WRITE, D3D12_RESOURCE_STATE_COMMON));
            for &s_idx in references.read_slots() {
                back.push(transition_barrier(
                    &hs.dpb_textures[s_idx],
                    STATE_VIDEO_DECODE_READ,
                    D3D12_RESOURCE_STATE_COMMON,
                ));
            }
            video_cmd_barrier(self.cmd_list.as_raw(), back.len() as u32, back.as_ptr());
            drop_barriers(back);

            let hr = video_cmd_close(self.cmd_list.as_raw());
            if hr.is_err() {
                return Err(D3D12DecodeError::Fatal(format!("video cmd_list Close failed: {hr:?}")));
            }
            self.completion.execute(
                &self.queue, &self.fence, &mut self.fence_value, self.cmd_list_exec.clone(),
            ).map_err(D3D12DecodeError::Fatal)?;
            slot.fence_value = self.fence_value;
        }

        self.update_dpb_after_decode(curr_slot, &sps, first_hdr, is_idr, poc);
        self.access_units += 1;
        self.decoded_frames += 1;

        Ok(Some(ExportedD3D12Frame {
            producer: Some(self.completion.failed.clone()),
            resource: out_tex,
            fence: self.fence.clone(),
            fence_value: self.fence_value,
            width: self.display_width,
            height: self.display_height,
            pts_ns,
            decoded_qpc: qpc_ticks,
        }))
    }

    fn reset_dpb(&mut self) {
        if let Some(hs) = self.heap_state.as_mut() {
            for e in &mut hs.dpb_meta {
                *e = DpbEntry::default();
            }
        }
        self.prev_poc_msb = 0;
        self.prev_poc_lsb = 0;
        self.prev_frame_num_offset = 0;
        self.prev_frame_num = 0;
    }

    fn allocate_dpb_slot(&mut self) -> usize {
        let hs = self.heap_state.as_mut().unwrap();
        let len = hs.dpb_meta.len();
        for i in 0..len {
            let idx = (hs.next_slot + i) % len;
            if hs.dpb_meta[idx].ref_kind == RefKind::Unused {
                hs.next_slot = (idx + 1) % len;
                return idx;
            }
        }
        // Evict oldest reference if every slot is occupied.
        let mut oldest = 0usize;
        let mut oldest_order = u64::MAX;
        for (i, e) in hs.dpb_meta.iter().enumerate() {
            if e.order < oldest_order {
                oldest_order = e.order;
                oldest = i;
            }
        }
        hs.dpb_meta[oldest].ref_kind = RefKind::Unused;
        hs.next_slot = (oldest + 1) % len;
        oldest
    }

    fn compute_poc(&mut self, sps: &SpsInfo, hdr: &SliceHeader, is_idr: bool) -> i32 {
        let max_frame_num = 1i32 << (sps.log2_max_frame_num_minus4 + 4);
        match sps.pic_order_cnt_type {
            0 => {
                let max_poc_lsb = 1i32 << (sps.log2_max_pic_order_cnt_lsb_minus4 + 4);
                let lsb = i32::from(hdr.pic_order_cnt_lsb);
                let msb = if is_idr {
                    0
                } else if lsb < self.prev_poc_lsb && (self.prev_poc_lsb - lsb) >= max_poc_lsb / 2 {
                    self.prev_poc_msb + max_poc_lsb
                } else if lsb > self.prev_poc_lsb && (lsb - self.prev_poc_lsb) > max_poc_lsb / 2 {
                    self.prev_poc_msb - max_poc_lsb
                } else {
                    self.prev_poc_msb
                };
                if hdr.nal_ref_idc != 0 {
                    self.prev_poc_msb = msb;
                    self.prev_poc_lsb = lsb;
                }
                msb + lsb
            }
            _ => {
                let offset = if is_idr {
                    0
                } else if u32::from(hdr.frame_num) < self.prev_frame_num {
                    self.prev_frame_num_offset + max_frame_num
                } else {
                    self.prev_frame_num_offset
                };
                let temp = if is_idr {
                    0
                } else if hdr.nal_ref_idc != 0 {
                    2 * (offset + i32::from(hdr.frame_num))
                } else {
                    2 * (offset + i32::from(hdr.frame_num)) - 1
                };
                if hdr.nal_ref_idc != 0 {
                    self.prev_frame_num_offset = offset;
                    self.prev_frame_num = u32::from(hdr.frame_num);
                }
                temp
            }
        }
    }

    fn update_dpb_after_decode(
        &mut self,
        curr_slot: usize,
        sps: &SpsInfo,
        hdr: &SliceHeader,
        is_idr: bool,
        poc: i32,
    ) {
        if hdr.nal_ref_idc == 0 {
            return;
        }
        let max_refs = sps.max_num_ref_frames.max(1) as usize;
        let max_frame_num = 1i32 << (sps.log2_max_frame_num_minus4 + 4);
        let hs = self.heap_state.as_mut().unwrap();
        let mut mark_kind = RefKind::ShortTerm;

        if is_idr {
            if hdr.long_term_reference_flag {
                mark_kind = RefKind::LongTerm(0);
            }
        } else if hdr.adaptive_ref_pic_marking_mode_flag {
            for op in &hdr.mmco_ops {
                match *op {
                    MmcoOp::UnmarkShortTerm { diff_pic_num_minus1 } => {
                        let target = (i32::from(hdr.frame_num) - (diff_pic_num_minus1 as i32 + 1))
                            .rem_euclid(max_frame_num) as u16;
                        for e in &mut hs.dpb_meta {
                            if e.ref_kind == RefKind::ShortTerm && e.frame_num == target {
                                e.ref_kind = RefKind::Unused;
                            }
                        }
                    }
                    MmcoOp::UnmarkLongTerm { long_term_pic_num } => {
                        for e in &mut hs.dpb_meta {
                            if e.ref_kind == RefKind::LongTerm(long_term_pic_num) {
                                e.ref_kind = RefKind::Unused;
                            }
                        }
                    }
                    MmcoOp::AssignLongTerm { diff_pic_num_minus1, long_term_frame_idx } => {
                        let target = (i32::from(hdr.frame_num) - (diff_pic_num_minus1 as i32 + 1))
                            .rem_euclid(max_frame_num) as u16;
                        for e in &mut hs.dpb_meta {
                            if e.ref_kind == RefKind::LongTerm(long_term_frame_idx) {
                                e.ref_kind = RefKind::Unused;
                            }
                        }
                        for e in &mut hs.dpb_meta {
                            if e.ref_kind == RefKind::ShortTerm && e.frame_num == target {
                                e.ref_kind = RefKind::LongTerm(long_term_frame_idx);
                            }
                        }
                    }
                    MmcoOp::SetMaxLongTerm { max_long_term_frame_idx_plus1 } => {
                        for e in &mut hs.dpb_meta {
                            if let RefKind::LongTerm(idx) = e.ref_kind
                                && (max_long_term_frame_idx_plus1 == 0
                                    || idx >= max_long_term_frame_idx_plus1)
                            {
                                e.ref_kind = RefKind::Unused;
                            }
                        }
                    }
                    MmcoOp::ResetAll => {
                        for e in &mut hs.dpb_meta {
                            e.ref_kind = RefKind::Unused;
                        }
                    }
                    MmcoOp::MarkCurrentLongTerm { long_term_frame_idx } => {
                        for e in &mut hs.dpb_meta {
                            if e.ref_kind == RefKind::LongTerm(long_term_frame_idx) {
                                e.ref_kind = RefKind::Unused;
                            }
                        }
                        mark_kind = RefKind::LongTerm(long_term_frame_idx);
                    }
                }
            }
        } else {
            // Sliding window marking: evict oldest short-term ref when DPB is full.
            let ref_count = hs.dpb_meta.iter().filter(|e| e.ref_kind != RefKind::Unused).count();
            if ref_count >= max_refs {
                let mut oldest_idx = None;
                let mut oldest_order = u64::MAX;
                for (i, e) in hs.dpb_meta.iter().enumerate() {
                    if e.ref_kind == RefKind::ShortTerm && e.order < oldest_order {
                        oldest_order = e.order;
                        oldest_idx = Some(i);
                    }
                }
                if let Some(i) = oldest_idx {
                    hs.dpb_meta[i].ref_kind = RefKind::Unused;
                }
            }
        }

        self.pic_order_counter += 1;
        hs.dpb_meta[curr_slot] = DpbEntry {
            ref_kind: mark_kind,
            frame_num: hdr.frame_num,
            poc,
            order: self.pic_order_counter,
        };
    }
}

// Only retain free-threaded D3D12 objects. The worker releases them after
// retirement and never calls the decoder or resets an allocator.
struct DecodeWork {
    _decoder: IUnknown,
    _list: ID3D12CommandList,
    _ring: Vec<RingSlot>,
    _heap: Option<VideoHeapState>,
}
unsafe impl Send for DecodeWork {}

impl Drop for D3D12VideoDecoder {
    fn drop(&mut self) {
        self.completion.retire(&self.queue, &self.fence, self.fence_value, || {
            Box::new(DecodeWork {
                _decoder: self.decoder.clone(),
                _list: self.cmd_list_exec.clone(),
                _ring: std::mem::take(&mut self.ring),
                _heap: self.heap_state.take(),
            })
        });
    }
}

fn align_up(value: u32, align: u32) -> u32 {
    (value + align - 1) & !(align - 1)
}

fn create_upload_buffer(device: &ID3D12Device, size: u64) -> Result<ID3D12Resource, String> {
    let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_UPLOAD, ..Default::default() };
    let desc = D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Width: size,
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        Flags: D3D12_RESOURCE_FLAG_NONE,
        ..Default::default()
    };
    let mut res: Option<ID3D12Resource> = None;
    unsafe {
        device.CreateCommittedResource(
            &heap,
            D3D12_HEAP_FLAG_NONE,
            &desc,
            D3D12_RESOURCE_STATE_GENERIC_READ,
            None,
            &mut res,
        )
    }
    .map_err(|e| format!("CreateCommittedResource(bitstream) failed: {e}"))?;
    res.ok_or_else(|| "CreateCommittedResource(bitstream) returned null".into())
}

fn create_nv12_texture(device: &ID3D12Device, width: u32, height: u32) -> Result<ID3D12Resource, String> {
    let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() };
    let desc = D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
        Width: u64::from(width),
        Height: height,
        DepthOrArraySize: 1,
        MipLevels: 1,
        Format: DXGI_FORMAT_NV12,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_UNKNOWN,
        Flags: D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS,
        ..Default::default()
    };
    let mut res: Option<ID3D12Resource> = None;
    unsafe {
        device.CreateCommittedResource(
            &heap,
            D3D12_HEAP_FLAG_NONE,
            &desc,
            D3D12_RESOURCE_STATE_COMMON,
            None,
            &mut res,
        )
    }
    .map_err(|e| format!("CreateCommittedResource(DPB NV12) failed: {e}"))?;
    res.ok_or_else(|| "CreateCommittedResource(DPB NV12) returned null".into())
}

fn transition_barrier(
    resource: &ID3D12Resource,
    before: D3D12_RESOURCE_STATES,
    after: D3D12_RESOURCE_STATES,
) -> D3D12_RESOURCE_BARRIER {
    D3D12_RESOURCE_BARRIER {
        Type: D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
        Anonymous: D3D12_RESOURCE_BARRIER_0 {
            Transition: std::mem::ManuallyDrop::new(D3D12_RESOURCE_TRANSITION_BARRIER {
                pResource: std::mem::ManuallyDrop::new(Some(resource.clone())),
                Subresource: D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                StateBefore: before,
                StateAfter: after,
            }),
        },
    }
}

unsafe fn drop_barriers(mut barriers: Vec<D3D12_RESOURCE_BARRIER>) {
    for b in barriers.drain(..) {
        let mut t = unsafe { std::mem::ManuallyDrop::into_inner(b.Anonymous.Transition) };
        let _ = unsafe { std::mem::ManuallyDrop::take(&mut t.pResource) };
    }
}

#[cfg(test)]
mod reference_tests {
    use super::*;

    fn check(entries: &[DpbEntry], current: usize, reads: &[usize]) -> DxvaPicParamsH264 {
        // Distinct addresses represent texture identities. No COM calls or
        // pointer dereferences are required to inspect the submitted table.
        let textures = [0u8; MAX_DPB_SLOTS];
        let texture = |i: usize| std::ptr::from_ref(&textures[i]).cast_mut().cast::<c_void>();
        let heap_token = 0u8;
        let heap = std::ptr::from_ref(&heap_token).cast_mut().cast::<c_void>();
        let mut pic = DxvaPicParamsH264::default();
        let mut table = ReferenceTable::build(&mut pic, entries, current, heap, texture)
            .ok()
            .expect("valid DPB");
        let args = table.arguments();
        assert_eq!(args.num_texture_2ds as usize, entries.len());
        assert_eq!(args.pp_texture_2ds, table.textures.as_mut_ptr());
        assert_eq!(args.pp_heaps, table.heaps.as_mut_ptr());
        assert_eq!(args.p_subresources, table.subresources.as_mut_ptr());
        assert_eq!(pic.curr_pic as usize, current);
        assert_eq!(table.read_slots(), reads);
        assert!(!table.read_slots().contains(&current));
        for slot in 0..entries.len() {
            assert_eq!(table.subresources[slot], 0);
            if slot == current || reads.contains(&slot) {
                assert_eq!(table.textures[slot], texture(slot));
                assert_eq!(table.heaps[slot], heap);
            } else {
                assert!(table.textures[slot].is_null());
                assert!(table.heaps[slot].is_null());
            }
        }
        for (i, &slot) in reads.iter().enumerate() {
            let index = usize::from(pic.ref_frame_list[i] & 0x7f);
            assert!(index < args.num_texture_2ds as usize);
            assert_eq!(table.textures[index], texture(slot));
        }
        assert!(pic.ref_frame_list[reads.len()..].iter().all(|&v| v == 0xff));
        pic
    }

    #[test]
    fn one_reference_keeps_its_slot_across_wraparound_and_idr() {
        let mut entries = [DpbEntry::default(); 6];
        for frame in 0..24 {
            let current = (frame + 3) % entries.len();
            if frame == 0 || frame == 13 {
                entries.fill(DpbEntry::default());
                check(&entries, current, &[]);
            } else {
                let previous = (current + entries.len() - 1) % entries.len();
                check(&entries, current, &[previous]);
            }
            entries.fill(DpbEntry::default());
            entries[current].ref_kind = RefKind::ShortTerm;
        }
    }

    #[test]
    fn sparse_short_and_long_term_pictures_keep_compact_metadata() {
        let mut entries = [DpbEntry::default(); MAX_DPB_SLOTS];
        entries[4] = DpbEntry {
            ref_kind: RefKind::ShortTerm,
            frame_num: 9,
            poc: 18,
            order: 5,
        };
        entries[19] = DpbEntry {
            ref_kind: RefKind::LongTerm(3),
            frame_num: 2,
            poc: 4,
            order: 1,
        };
        let pic = check(&entries, 2, &[4, 19]);
        // Copy packed multi-byte fields before taking references to them.
        let numbers = pic.frame_num_list;
        let order = pic.field_order_cnt_list;
        let flags = pic.used_for_reference_flags;
        assert_eq!(&pic.ref_frame_list[..2], &[4, 0x80 | 19]);
        assert_eq!(&numbers[..2], &[9, 3]);
        assert_eq!(&order[..2], &[[18, 18], [4, 4]]);
        assert_eq!(flags, 0b1111);
    }

    #[test]
    fn sixteen_references_fit_even_when_surface_indices_exceed_fifteen() {
        let mut entries = [DpbEntry::default(); MAX_DPB_SLOTS];
        for entry in &mut entries[4..] {
            entry.ref_kind = RefKind::ShortTerm;
        }
        let slots = (4..MAX_DPB_SLOTS).collect::<Vec<_>>();
        let pic = check(&entries, 0, &slots);
        let flags = pic.used_for_reference_flags;
        assert_eq!(flags, u32::MAX);
        entries[1].ref_kind = RefKind::ShortTerm;
        let result = ReferenceTable::build(
            &mut DxvaPicParamsH264::default(),
            &entries,
            0,
            std::ptr::null_mut(),
            |_| std::ptr::null_mut(),
        );
        assert!(matches!(result, Err(D3D12DecodeError::UnsupportedBitstream(_))));
    }
}
