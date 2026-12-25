//! H.264 SPS / PPS / Slice Header parser and low-latency SPS VUI rewriter.
//! Used by both Tier 1 (`ID3D12VideoDecoder`) and Tier 2 (`MSH264DecoderMFT`).

use std::borrow::Cow;

// H.264 Table 7-3 / 7-4 default scaling lists in zigzag scan order (matching DXVA_Qmatrix_H264).
pub const DEFAULT_SCALING_4X4_FLAT: [u8; 16] = [16; 16];
pub const DEFAULT_SCALING_8X8_FLAT: [u8; 64] = [16; 64];

pub const DEFAULT_SCALING_4X4_INTRA: [u8; 16] = [
    6, 13, 13, 20, 20, 20, 28, 28, 28, 28, 32, 32, 32, 37, 37, 42,
];
pub const DEFAULT_SCALING_4X4_INTER: [u8; 16] = [
    10, 14, 14, 20, 20, 20, 24, 24, 24, 24, 27, 27, 27, 30, 30, 34,
];
pub const DEFAULT_SCALING_8X8_INTRA: [u8; 64] = [
    6, 10, 10, 13, 11, 13, 16, 16, 16, 16, 18, 18, 18, 18, 18, 23, 23, 23, 23, 23, 23, 25, 25, 25,
    25, 25, 25, 25, 27, 27, 27, 27, 27, 27, 27, 27, 29, 29, 29, 29, 29, 29, 29, 31, 31, 31, 31, 31,
    31, 33, 33, 33, 33, 33, 36, 36, 36, 36, 38, 38, 38, 40, 40, 42,
];
pub const DEFAULT_SCALING_8X8_INTER: [u8; 64] = [
    9, 13, 13, 15, 13, 15, 17, 17, 17, 17, 19, 19, 19, 19, 19, 21, 21, 21, 21, 21, 21, 22, 22, 22,
    22, 22, 22, 22, 24, 24, 24, 24, 24, 24, 24, 24, 25, 25, 25, 25, 25, 25, 25, 27, 27, 27, 27, 27,
    27, 28, 28, 28, 28, 28, 30, 30, 30, 30, 32, 32, 32, 33, 33, 35,
];

pub fn rbsp_from_ebsp(ebsp: &[u8]) -> Vec<u8> {
    let mut rbsp = Vec::with_capacity(ebsp.len());
    let mut zeros = 0usize;
    for &b in ebsp {
        if zeros >= 2 && b == 0x03 {
            zeros = 0;
            continue;
        }
        rbsp.push(b);
        if b == 0 {
            zeros += 1;
        } else {
            zeros = 0;
        }
    }
    rbsp
}

pub fn ebsp_from_rbsp(rbsp: &[u8]) -> Vec<u8> {
    let mut ebsp = Vec::with_capacity(rbsp.len() + 8);
    let mut zeros = 0usize;
    for &b in rbsp {
        if zeros >= 2 && b <= 0x03 {
            ebsp.push(0x03);
            zeros = 0;
        }
        ebsp.push(b);
        if b == 0 {
            zeros += 1;
        } else {
            zeros = 0;
        }
    }
    ebsp
}

pub struct BitReader<'a> {
    data: &'a [u8],
    bit_pos: usize,
}

impl<'a> BitReader<'a> {
    pub fn new(data: &'a [u8]) -> Self {
        Self { data, bit_pos: 0 }
    }

    pub fn bit_pos(&self) -> usize {
        self.bit_pos
    }

    pub fn bits_left(&self) -> usize {
        (self.data.len() * 8).saturating_sub(self.bit_pos)
    }

    pub fn read_bits(&mut self, n: u8) -> Option<u32> {
        let count = n as usize;
        if count == 0 {
            return Some(0);
        }
        if count > 32 || count > self.bits_left() {
            return None;
        }
        let mut val = 0u32;
        for _ in 0..count {
            let byte = self.data[self.bit_pos >> 3];
            let shift = 7 - (self.bit_pos & 7);
            val = (val << 1) | u32::from((byte >> shift) & 1);
            self.bit_pos += 1;
        }
        Some(val)
    }

    pub fn read_flag(&mut self) -> Option<bool> {
        self.read_bits(1).map(|v| v != 0)
    }

    pub fn skip_bits(&mut self, n: usize) -> Option<()> {
        if n > self.bits_left() {
            return None;
        }
        self.bit_pos += n;
        Some(())
    }

    pub fn read_ue(&mut self) -> Option<u32> {
        let mut zeros = 0u8;
        while !self.read_flag()? {
            zeros += 1;
            if zeros > 31 {
                return None;
            }
        }
        if zeros == 0 {
            return Some(0);
        }
        let tail = self.read_bits(zeros)?;
        Some(((1u32 << zeros) - 1).checked_add(tail)?)
    }

    pub fn read_se(&mut self) -> Option<i32> {
        let ue = self.read_ue()?;
        if ue == 0 {
            Some(0)
        } else if ue & 1 == 1 {
            Some(((ue + 1) / 2) as i32)
        } else {
            Some(-((ue / 2) as i32))
        }
    }

    pub fn read_scaling_list(&mut self, size: usize, out: &mut [u8]) -> Option<bool> {
        let mut last_scale = 8i32;
        let mut next_scale = 8i32;
        let mut use_default = false;
        for (j, slot) in out.iter_mut().take(size).enumerate() {
            if next_scale != 0 {
                let delta = self.read_se()?;
                next_scale = (last_scale + delta + 256) % 256;
                if j == 0 && next_scale == 0 {
                    use_default = true;
                }
            }
            let cur = if next_scale == 0 { last_scale } else { next_scale };
            *slot = cur as u8;
            last_scale = cur;
        }
        Some(use_default)
    }

    pub fn skip_hrd_params(&mut self) -> Option<()> {
        let cpb_cnt = self.read_ue()?.min(31) as usize + 1;
        self.skip_bits(8)?;
        for _ in 0..cpb_cnt {
            self.read_ue()?;
            self.read_ue()?;
            self.read_flag()?;
        }
        self.skip_bits(20)?;
        Some(())
    }
}

pub struct BitWriter {
    bytes: Vec<u8>,
    cur: u8,
    bits_in_cur: u8,
}

impl BitWriter {
    pub fn new() -> Self {
        Self { bytes: Vec::with_capacity(64), cur: 0, bits_in_cur: 0 }
    }

    pub fn write_flag(&mut self, bit: bool) {
        self.cur = (self.cur << 1) | u8::from(bit);
        self.bits_in_cur += 1;
        if self.bits_in_cur == 8 {
            self.bytes.push(self.cur);
            self.cur = 0;
            self.bits_in_cur = 0;
        }
    }

    pub fn write_bits(&mut self, val: u32, count: u8) {
        for i in (0..count).rev() {
            self.write_flag(((val >> i) & 1) != 0);
        }
    }

    pub fn copy_bits_from(&mut self, src: &[u8], start_bit: usize, bit_count: usize) {
        for pos in start_bit..(start_bit + bit_count) {
            let b = src[pos >> 3];
            let bit = ((b >> (7 - (pos & 7))) & 1) != 0;
            self.write_flag(bit);
        }
    }

    pub fn write_ue(&mut self, val: u32) {
        let code_num = u64::from(val) + 1;
        let bits = 64 - code_num.leading_zeros();
        let zeros = bits - 1;
        for _ in 0..zeros {
            self.write_flag(false);
        }
        for i in (0..bits).rev() {
            self.write_flag(((code_num >> i) & 1) != 0);
        }
    }

    pub fn finish_rbsp(mut self) -> Vec<u8> {
        self.write_flag(true);
        while self.bits_in_cur != 0 {
            self.write_flag(false);
        }
        self.bytes
    }
}

impl Default for BitWriter {
    fn default() -> Self {
        Self::new()
    }
}

#[derive(Clone, Debug)]
pub struct SpsInfo {
    pub profile_idc: u8,
    pub constraint_set_flags: u8,
    pub level_idc: u8,
    pub sps_id: u8,
    pub chroma_format_idc: u8,
    pub separate_colour_plane_flag: bool,
    pub bit_depth_luma_minus8: u8,
    pub bit_depth_chroma_minus8: u8,
    pub has_seq_scaling_matrix: bool,
    pub scaling_list_4x4: [[u8; 16]; 6],
    pub scaling_list_8x8: [[u8; 64]; 2],
    pub log2_max_frame_num_minus4: u8,
    pub pic_order_cnt_type: u8,
    pub log2_max_pic_order_cnt_lsb_minus4: u8,
    pub delta_pic_order_always_zero_flag: bool,
    pub max_num_ref_frames: u8,
    pub width_mbs: u32,
    pub height_mbs: u32,
    pub frame_mbs_only_flag: bool,
    pub mb_adaptive_frame_field_flag: bool,
    pub direct_8x8_inference_flag: bool,
    pub crop_left: u32,
    pub crop_right: u32,
    pub crop_top: u32,
    pub crop_bottom: u32,
    pub width: u32,
    pub height: u32,
    pub vui_present: bool,
    pub vui_bit_pos: usize,
    pub bitstream_restriction_flag_pos: Option<usize>,
    pub bitstream_restriction_present: bool,
    pub max_num_reorder_frames: u32,
    pub max_dec_frame_buffering: u32,
    pub patched: bool,
}

impl SpsInfo {
    pub fn description(&self) -> String {
        let base = format!(
            "H264 profile={}, level={}, poc={}, refs={}, frame_mbs_only={}",
            self.profile_idc,
            self.level_idc,
            self.pic_order_cnt_type,
            self.max_num_ref_frames,
            u8::from(self.frame_mbs_only_flag)
        );
        if self.bitstream_restriction_present {
            let suffix = if self.patched { ", low-latency SPS patched" } else { "" };
            format!(
                "{base}, max_num_reorder_frames={}, max_dec_frame_buffering={}{suffix}",
                self.max_num_reorder_frames, self.max_dec_frame_buffering
            )
        } else {
            format!("{base}, buffer and reorder limits unspecified")
        }
    }
}

#[derive(Clone, Debug)]
pub struct PpsInfo {
    pub pps_id: u8,
    pub sps_id: u8,
    pub entropy_coding_mode_flag: bool,
    pub bottom_field_pic_order_in_frame_present_flag: bool,
    pub num_slice_groups_minus1: u8,
    pub num_ref_idx_l0_default_active_minus1: u8,
    pub num_ref_idx_l1_default_active_minus1: u8,
    pub weighted_pred_flag: bool,
    pub weighted_bipred_idc: u8,
    pub pic_init_qp_minus26: i8,
    pub pic_init_qs_minus26: i8,
    pub chroma_qp_index_offset: i8,
    pub deblocking_filter_control_present_flag: bool,
    pub constrained_intra_pred_flag: bool,
    pub redundant_pic_cnt_present_flag: bool,
    pub transform_8x8_mode_flag: bool,
    pub pic_scaling_matrix_present_flag: bool,
    pub scaling_list_4x4: [[u8; 16]; 6],
    pub scaling_list_8x8: [[u8; 64]; 2],
    pub second_chroma_qp_index_offset: i8,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum MmcoOp {
    /// MMCO 1: Mark short-term picture unused for reference.
    UnmarkShortTerm { diff_pic_num_minus1: u32 },
    /// MMCO 2: Mark long-term picture unused for reference.
    UnmarkLongTerm { long_term_pic_num: u32 },
    /// MMCO 3: Mark short-term picture as long-term with given `long_term_frame_idx`.
    AssignLongTerm { diff_pic_num_minus1: u32, long_term_frame_idx: u32 },
    /// MMCO 4: Set `max_long_term_frame_idx = plus1 - 1` (none if 0).
    SetMaxLongTerm { max_long_term_frame_idx_plus1: u32 },
    /// MMCO 5: Mark all reference pictures unused for reference.
    ResetAll,
    /// MMCO 6: Mark current picture as long-term with given `long_term_frame_idx`.
    MarkCurrentLongTerm { long_term_frame_idx: u32 },
}

#[derive(Clone, Debug)]
pub struct SliceHeader {
    pub nal_ref_idc: u8,
    pub is_idr: bool,
    pub first_mb_in_slice: u32,
    pub slice_type: u8, // normalized 0..=4 (0=P, 1=B, 2=I, 3=SP, 4=SI)
    pub pps_id: u8,
    pub frame_num: u16,
    pub field_pic_flag: bool,
    pub bottom_field_flag: bool,
    pub idr_pic_id: u16,
    pub pic_order_cnt_lsb: u16,
    pub delta_pic_order_cnt_bottom: i32,
    pub delta_pic_order_cnt: [i32; 2],
    pub num_ref_idx_l0_active_minus1: u8,
    pub num_ref_idx_l1_active_minus1: u8,
    pub no_output_of_prior_pics_flag: bool,
    pub long_term_reference_flag: bool,
    pub adaptive_ref_pic_marking_mode_flag: bool,
    pub mmco_ops: Vec<MmcoOp>,
}

fn is_high_profile(profile_idc: u8) -> bool {
    matches!(profile_idc, 100 | 110 | 122 | 244 | 44 | 83 | 86 | 118 | 128 | 138 | 139 | 134 | 135)
}

fn fill_default_scaling_4x4(idx: usize) -> [u8; 16] {
    if idx < 3 { DEFAULT_SCALING_4X4_INTRA } else { DEFAULT_SCALING_4X4_INTER }
}

fn fill_default_scaling_8x8(idx: usize) -> [u8; 64] {
    if idx == 0 { DEFAULT_SCALING_8X8_INTRA } else { DEFAULT_SCALING_8X8_INTER }
}

pub fn parse_sps(nal_without_start_code: &[u8]) -> Option<(SpsInfo, Vec<u8>)> {
    if nal_without_start_code.len() < 4 || (nal_without_start_code[0] & 0x1F) != 7 {
        return None;
    }
    let rbsp = rbsp_from_ebsp(&nal_without_start_code[1..]);
    let mut r = BitReader::new(&rbsp);
    let profile_idc = r.read_bits(8)? as u8;
    let constraint_set_flags = r.read_bits(8)? as u8;
    let level_idc = r.read_bits(8)? as u8;
    let sps_id = r.read_ue()?.min(31) as u8;

    let mut chroma_format_idc = 1u8;
    let mut separate_colour_plane_flag = false;
    let mut bit_depth_luma_minus8 = 0u8;
    let mut bit_depth_chroma_minus8 = 0u8;
    let mut has_seq_scaling_matrix = false;
    let mut scaling_list_4x4 = [DEFAULT_SCALING_4X4_FLAT; 6];
    let mut scaling_list_8x8 = [DEFAULT_SCALING_8X8_FLAT; 2];

    if is_high_profile(profile_idc) {
        chroma_format_idc = r.read_ue()?.min(3) as u8;
        if chroma_format_idc == 3 {
            separate_colour_plane_flag = r.read_flag()?;
        }
        bit_depth_luma_minus8 = r.read_ue()?.min(6) as u8;
        bit_depth_chroma_minus8 = r.read_ue()?.min(6) as u8;
        let _qpprime_y_zero_transform_bypass_flag = r.read_flag()?;
        has_seq_scaling_matrix = r.read_flag()?;
        if has_seq_scaling_matrix {
            let count = if chroma_format_idc == 3 { 12 } else { 8 };
            for i in 0..count {
                if r.read_flag()? {
                    if i < 6 {
                        let use_def = r.read_scaling_list(16, &mut scaling_list_4x4[i])?;
                        if use_def {
                            scaling_list_4x4[i] = fill_default_scaling_4x4(i);
                        }
                    } else if i < 8 {
                        let use_def = r.read_scaling_list(64, &mut scaling_list_8x8[i - 6])?;
                        if use_def {
                            scaling_list_8x8[i - 6] = fill_default_scaling_8x8(i - 6);
                        }
                    } else {
                        let mut dummy = [0u8; 64];
                        let _ = r.read_scaling_list(64, &mut dummy)?;
                    }
                } else if i < 6 {
                    scaling_list_4x4[i] = match i {
                        0 | 3 => fill_default_scaling_4x4(i),
                        _ => scaling_list_4x4[i - 1],
                    };
                } else if i < 8 {
                    scaling_list_8x8[i - 6] = fill_default_scaling_8x8(i - 6);
                }
            }
        }
    } else if !matches!(profile_idc, 66 | 77 | 88) {
        return None;
    }

    let log2_max_frame_num_minus4 = r.read_ue()?.min(12) as u8;
    let pic_order_cnt_type = r.read_ue()?.min(2) as u8;
    let mut log2_max_pic_order_cnt_lsb_minus4 = 0u8;
    let mut delta_pic_order_always_zero_flag = false;
    if pic_order_cnt_type == 0 {
        log2_max_pic_order_cnt_lsb_minus4 = r.read_ue()?.min(12) as u8;
    } else if pic_order_cnt_type == 1 {
        delta_pic_order_always_zero_flag = r.read_flag()?;
        let _offset_for_non_ref_pic = r.read_se()?;
        let _offset_for_top_to_bottom_field = r.read_se()?;
        let num_ref_frames_in_poc = r.read_ue()?.min(255) as usize;
        for _ in 0..num_ref_frames_in_poc {
            let _ = r.read_se()?;
        }
    }

    let max_num_ref_frames = r.read_ue()?.min(16) as u8;
    let _gaps_in_frame_num_allowed = r.read_flag()?;
    let width_mbs = r.read_ue()?.checked_add(1)?;
    let height_mbs_raw = r.read_ue()?.checked_add(1)?;
    let frame_mbs_only_flag = r.read_flag()?;
    let mb_adaptive_frame_field_flag = if !frame_mbs_only_flag { r.read_flag()? } else { false };
    let direct_8x8_inference_flag = r.read_flag()?;
    let frame_cropping_flag = r.read_flag()?;
    let (crop_left, crop_right, crop_top, crop_bottom) = if frame_cropping_flag {
        (r.read_ue()?, r.read_ue()?, r.read_ue()?, r.read_ue()?)
    } else {
        (0, 0, 0, 0)
    };

    let height_mbs = height_mbs_raw * if frame_mbs_only_flag { 1 } else { 2 };
    let (sub_w, sub_h) = match chroma_format_idc {
        1 => (2u32, 2u32),
        2 => (2, 1),
        _ => (1, 1),
    };
    let crop_unit_x = if separate_colour_plane_flag { 1 } else { sub_w };
    let crop_unit_y = if separate_colour_plane_flag { 1 } else { sub_h } * if frame_mbs_only_flag { 1 } else { 2 };
    let width = (width_mbs * 16).saturating_sub((crop_left + crop_right) * crop_unit_x);
    let height = (height_mbs * 16).saturating_sub((crop_top + crop_bottom) * crop_unit_y);

    let vui_bit_pos = r.bit_pos();
    let vui_present = r.read_flag()?;
    let mut bitstream_restriction_flag_pos = None;
    let mut bitstream_restriction_present = false;
    let mut max_num_reorder_frames = 0u32;
    let mut max_dec_frame_buffering = 0u32;

    if vui_present {
        if r.read_flag()? && r.read_bits(8)? == 255 {
            r.skip_bits(32)?;
        }
        if r.read_flag()? {
            r.skip_bits(1)?;
        }
        if r.read_flag()? {
            r.skip_bits(4)?;
            if r.read_flag()? {
                r.skip_bits(24)?;
            }
        }
        if r.read_flag()? {
            r.read_ue()?;
            r.read_ue()?;
        }
        if r.read_flag()? {
            r.skip_bits(65)?;
        }
        let nal_hrd = r.read_flag()?;
        if nal_hrd {
            r.skip_hrd_params()?;
        }
        let vcl_hrd = r.read_flag()?;
        if vcl_hrd {
            r.skip_hrd_params()?;
        }
        if nal_hrd || vcl_hrd {
            r.skip_bits(1)?;
        }
        let _pic_struct_present_flag = r.read_flag()?;
        bitstream_restriction_flag_pos = Some(r.bit_pos());
        bitstream_restriction_present = r.read_flag()?;
        if bitstream_restriction_present {
            let _mv_over_boundaries = r.read_flag()?;
            let _max_bytes_per_pic_denom = r.read_ue()?;
            let _max_bits_per_mb_denom = r.read_ue()?;
            let _log2_max_mv_h = r.read_ue()?;
            let _log2_max_mv_v = r.read_ue()?;
            max_num_reorder_frames = r.read_ue()?;
            max_dec_frame_buffering = r.read_ue()?;
        }
    }

    let info = SpsInfo {
        profile_idc,
        constraint_set_flags,
        level_idc,
        sps_id,
        chroma_format_idc,
        separate_colour_plane_flag,
        bit_depth_luma_minus8,
        bit_depth_chroma_minus8,
        has_seq_scaling_matrix,
        scaling_list_4x4,
        scaling_list_8x8,
        log2_max_frame_num_minus4,
        pic_order_cnt_type,
        log2_max_pic_order_cnt_lsb_minus4,
        delta_pic_order_always_zero_flag,
        max_num_ref_frames,
        width_mbs,
        height_mbs,
        frame_mbs_only_flag,
        mb_adaptive_frame_field_flag,
        direct_8x8_inference_flag,
        crop_left,
        crop_right,
        crop_top,
        crop_bottom,
        width,
        height,
        vui_present,
        vui_bit_pos,
        bitstream_restriction_flag_pos,
        bitstream_restriction_present,
        max_num_reorder_frames,
        max_dec_frame_buffering,
        patched: false,
    };
    Some((info, rbsp))
}

pub fn parse_pps(nal_without_start_code: &[u8], sps: &SpsInfo) -> Option<PpsInfo> {
    if nal_without_start_code.len() < 2 || (nal_without_start_code[0] & 0x1F) != 8 {
        return None;
    }
    let rbsp = rbsp_from_ebsp(&nal_without_start_code[1..]);
    let mut r = BitReader::new(&rbsp);
    let pps_id = r.read_ue()?.min(255) as u8;
    let sps_id = r.read_ue()?.min(31) as u8;
    let entropy_coding_mode_flag = r.read_flag()?;
    let bottom_field_pic_order_in_frame_present_flag = r.read_flag()?;
    let num_slice_groups_minus1 = r.read_ue()?.min(7) as u8;
    if num_slice_groups_minus1 > 0 {
        let sg_type = r.read_ue()?;
        match sg_type {
            0 => {
                for _ in 0..=num_slice_groups_minus1 {
                    r.read_ue()?;
                }
            }
            2 => {
                for _ in 0..num_slice_groups_minus1 {
                    r.read_ue()?;
                    r.read_ue()?;
                }
            }
            3..=5 => {
                r.read_flag()?;
                r.read_ue()?;
            }
            6 => {
                let pic_size_mbs = r.read_ue()?.saturating_add(1) as usize;
                let bits = (usize::BITS - (usize::from(num_slice_groups_minus1) + 1 - 1).leading_zeros()) as u8;
                for _ in 0..pic_size_mbs {
                    r.read_bits(bits.max(1))?;
                }
            }
            _ => {}
        }
    }
    let num_ref_idx_l0_default_active_minus1 = r.read_ue()?.min(31) as u8;
    let num_ref_idx_l1_default_active_minus1 = r.read_ue()?.min(31) as u8;
    let weighted_pred_flag = r.read_flag()?;
    let weighted_bipred_idc = r.read_bits(2)? as u8;
    let pic_init_qp_minus26 = r.read_se()?.clamp(-26, 25) as i8;
    let pic_init_qs_minus26 = r.read_se()?.clamp(-26, 25) as i8;
    let chroma_qp_index_offset = r.read_se()?.clamp(-12, 12) as i8;
    let deblocking_filter_control_present_flag = r.read_flag()?;
    let constrained_intra_pred_flag = r.read_flag()?;
    let redundant_pic_cnt_present_flag = r.read_flag()?;

    let mut transform_8x8_mode_flag = false;
    let mut pic_scaling_matrix_present_flag = false;
    let mut scaling_list_4x4 = sps.scaling_list_4x4;
    let mut scaling_list_8x8 = sps.scaling_list_8x8;
    let mut second_chroma_qp_index_offset = chroma_qp_index_offset;

    if r.bits_left() > 8 {
        if let Some(t8) = r.read_flag() {
            transform_8x8_mode_flag = t8;
            if let Some(has_sm) = r.read_flag() {
                pic_scaling_matrix_present_flag = has_sm;
                if has_sm {
                    let count = 6 + if transform_8x8_mode_flag { 2 } else { 0 };
                    for i in 0..count {
                        if r.read_flag().unwrap_or(false) {
                            if i < 6 {
                                if r.read_scaling_list(16, &mut scaling_list_4x4[i])? {
                                    scaling_list_4x4[i] = fill_default_scaling_4x4(i);
                                }
                            } else if r.read_scaling_list(64, &mut scaling_list_8x8[i - 6])? {
                                scaling_list_8x8[i - 6] = fill_default_scaling_8x8(i - 6);
                            }
                        } else if i < 6 {
                            scaling_list_4x4[i] = match i {
                                0 | 3 => {
                                    if sps.has_seq_scaling_matrix {
                                        sps.scaling_list_4x4[i]
                                    } else {
                                        fill_default_scaling_4x4(i)
                                    }
                                }
                                _ => scaling_list_4x4[i - 1],
                            };
                        } else if sps.has_seq_scaling_matrix {
                            scaling_list_8x8[i - 6] = sps.scaling_list_8x8[i - 6];
                        } else {
                            scaling_list_8x8[i - 6] = fill_default_scaling_8x8(i - 6);
                        }
                    }
                }
            }
            if let Some(sc) = r.read_se() {
                second_chroma_qp_index_offset = sc.clamp(-12, 12) as i8;
            }
        }
    }

    Some(PpsInfo {
        pps_id,
        sps_id,
        entropy_coding_mode_flag,
        bottom_field_pic_order_in_frame_present_flag,
        num_slice_groups_minus1,
        num_ref_idx_l0_default_active_minus1,
        num_ref_idx_l1_default_active_minus1,
        weighted_pred_flag,
        weighted_bipred_idc,
        pic_init_qp_minus26,
        pic_init_qs_minus26,
        chroma_qp_index_offset,
        deblocking_filter_control_present_flag,
        constrained_intra_pred_flag,
        redundant_pic_cnt_present_flag,
        transform_8x8_mode_flag,
        pic_scaling_matrix_present_flag,
        scaling_list_4x4,
        scaling_list_8x8,
        second_chroma_qp_index_offset,
    })
}

pub fn parse_slice_header(
    nal_without_start_code: &[u8],
    sps: &SpsInfo,
    pps: &PpsInfo,
) -> Option<SliceHeader> {
    if nal_without_start_code.len() < 2 {
        return None;
    }
    let header_byte = nal_without_start_code[0];
    let nal_ref_idc = (header_byte >> 5) & 0x03;
    let nal_type = header_byte & 0x1F;
    if nal_type != 1 && nal_type != 5 {
        return None;
    }
    let is_idr = nal_type == 5;
    // Slice header fits in the first ~128 bytes of EBSP for standard streams.
    let prefix_len = nal_without_start_code.len().min(256);
    let rbsp = rbsp_from_ebsp(&nal_without_start_code[1..prefix_len]);
    let mut r = BitReader::new(&rbsp);

    let first_mb_in_slice = r.read_ue()?;
    let slice_type_raw = r.read_ue()?;
    let slice_type = (slice_type_raw % 5) as u8;
    let pps_id = r.read_ue()?.min(255) as u8;
    if sps.separate_colour_plane_flag {
        r.read_bits(2)?;
    }
    let frame_num_bits = sps.log2_max_frame_num_minus4 + 4;
    let frame_num = r.read_bits(frame_num_bits)? as u16;
    let mut field_pic_flag = false;
    let mut bottom_field_flag = false;
    if !sps.frame_mbs_only_flag {
        field_pic_flag = r.read_flag()?;
        if field_pic_flag {
            bottom_field_flag = r.read_flag()?;
        }
    }
    let idr_pic_id = if is_idr { r.read_ue()? as u16 } else { 0 };

    let mut pic_order_cnt_lsb = 0u16;
    let mut delta_pic_order_cnt_bottom = 0i32;
    let mut delta_pic_order_cnt = [0i32; 2];
    if sps.pic_order_cnt_type == 0 {
        let poc_bits = sps.log2_max_pic_order_cnt_lsb_minus4 + 4;
        pic_order_cnt_lsb = r.read_bits(poc_bits)? as u16;
        if pps.bottom_field_pic_order_in_frame_present_flag && !field_pic_flag {
            delta_pic_order_cnt_bottom = r.read_se()?;
        }
    } else if sps.pic_order_cnt_type == 1 && !sps.delta_pic_order_always_zero_flag {
        delta_pic_order_cnt[0] = r.read_se()?;
        if pps.bottom_field_pic_order_in_frame_present_flag && !field_pic_flag {
            delta_pic_order_cnt[1] = r.read_se()?;
        }
    }
    if pps.redundant_pic_cnt_present_flag {
        let _ = r.read_ue()?;
    }
    if slice_type == 1 {
        let _direct_spatial_mv_pred = r.read_flag()?;
    }
    let mut num_ref_idx_l0_active_minus1 = pps.num_ref_idx_l0_default_active_minus1;
    let mut num_ref_idx_l1_active_minus1 = pps.num_ref_idx_l1_default_active_minus1;
    if matches!(slice_type, 0 | 1 | 3) && r.read_flag()? {
        num_ref_idx_l0_active_minus1 = r.read_ue()?.min(31) as u8;
        if slice_type == 1 {
            num_ref_idx_l1_active_minus1 = r.read_ue()?.min(31) as u8;
        }
    }

    // Parse ref_pic_list_modification so we can accurately reach dec_ref_pic_marking.
    if !matches!(slice_type, 2 | 4) {
        if r.read_flag()? {
            loop {
                let op = r.read_ue()?;
                if op == 3 {
                    break;
                }
                let _ = r.read_ue()?;
            }
        }
        if slice_type == 1 && r.read_flag()? {
            loop {
                let op = r.read_ue()?;
                if op == 3 {
                    break;
                }
                let _ = r.read_ue()?;
            }
        }
    }

    // Skip pred_weight_table if present (for P/SP weighted_pred or B explicit weighted_bipred).
    if (pps.weighted_pred_flag && matches!(slice_type, 0 | 3))
        || (pps.weighted_bipred_idc == 1 && slice_type == 1)
    {
        let _luma_log2_wd = r.read_ue()?;
        let chroma_array_type = if sps.separate_colour_plane_flag { 0 } else { sps.chroma_format_idc };
        if chroma_array_type != 0 {
            let _chroma_log2_wd = r.read_ue()?;
        }
        let lists = if slice_type == 1 { 2 } else { 1 };
        for list in 0..lists {
            let active = if list == 0 {
                num_ref_idx_l0_active_minus1 as usize + 1
            } else {
                num_ref_idx_l1_active_minus1 as usize + 1
            };
            for _ in 0..active {
                if r.read_flag()? {
                    let _ = r.read_se()?;
                    let _ = r.read_se()?;
                }
                if chroma_array_type != 0 && r.read_flag()? {
                    let _ = r.read_se()?;
                    let _ = r.read_se()?;
                    let _ = r.read_se()?;
                    let _ = r.read_se()?;
                }
            }
        }
    }

    let mut no_output_of_prior_pics_flag = false;
    let mut long_term_reference_flag = false;
    let mut adaptive_ref_pic_marking_mode_flag = false;
    let mut mmco_ops = Vec::new();
    if nal_ref_idc != 0 {
        if is_idr {
            no_output_of_prior_pics_flag = r.read_flag()?;
            long_term_reference_flag = r.read_flag()?;
        } else {
            adaptive_ref_pic_marking_mode_flag = r.read_flag()?;
            if adaptive_ref_pic_marking_mode_flag {
                for _ in 0..32 {
                    let op = r.read_ue()?;
                    match op {
                        0 => break,
                        1 => mmco_ops.push(MmcoOp::UnmarkShortTerm {
                            diff_pic_num_minus1: r.read_ue()?,
                        }),
                        2 => mmco_ops.push(MmcoOp::UnmarkLongTerm {
                            long_term_pic_num: r.read_ue()?,
                        }),
                        3 => mmco_ops.push(MmcoOp::AssignLongTerm {
                            diff_pic_num_minus1: r.read_ue()?,
                            long_term_frame_idx: r.read_ue()?,
                        }),
                        4 => mmco_ops.push(MmcoOp::SetMaxLongTerm {
                            max_long_term_frame_idx_plus1: r.read_ue()?,
                        }),
                        5 => mmco_ops.push(MmcoOp::ResetAll),
                        6 => mmco_ops.push(MmcoOp::MarkCurrentLongTerm {
                            long_term_frame_idx: r.read_ue()?,
                        }),
                        _ => break,
                    }
                }
            }
        }
    }

    Some(SliceHeader {
        nal_ref_idc,
        is_idr,
        first_mb_in_slice,
        slice_type,
        pps_id,
        frame_num,
        field_pic_flag,
        bottom_field_flag,
        idr_pic_id,
        pic_order_cnt_lsb,
        delta_pic_order_cnt_bottom,
        delta_pic_order_cnt,
        num_ref_idx_l0_active_minus1,
        num_ref_idx_l1_active_minus1,
        no_output_of_prior_pics_flag,
        long_term_reference_flag,
        adaptive_ref_pic_marking_mode_flag,
        mmco_ops,
    })
}

/// Iterates Annex B NALUs, returning `(start_code_offset, nal_start, nal_end)` tuples.
pub fn find_annex_b_nalus(stream: &[u8]) -> Vec<(usize, usize, usize)> {
    let mut starts: Vec<(usize, usize)> = Vec::new();
    let mut i = 0usize;
    while i + 3 <= stream.len() {
        if stream[i] == 0 && stream[i + 1] == 0 {
            if i + 3 <= stream.len() && stream[i + 2] == 1 {
                starts.push((i, i + 3));
                i += 3;
                continue;
            }
            if i + 4 <= stream.len() && stream[i + 2] == 0 && stream[i + 3] == 1 {
                starts.push((i, i + 4));
                i += 4;
                continue;
            }
        }
        i += 1;
    }
    let mut out = Vec::with_capacity(starts.len());
    for (idx, &(sc_start, nal_start)) in starts.iter().enumerate() {
        let end = starts.get(idx + 1).map(|&(s, _)| s).unwrap_or(stream.len());
        if nal_start < end {
            out.push((sc_start, nal_start, end));
        }
    }
    out
}

/// Rewrites H.264 SPS VUI `bitstream_restriction` in-place (into a new owned buffer
/// only when a patch is needed) to force `max_num_reorder_frames=0` and
/// `max_dec_frame_buffering=max(max_num_ref_frames, 2)` for low-latency decoding.
pub fn rewrite_sps_low_latency(annex_b: &[u8]) -> (Cow<'_, [u8]>, Option<SpsInfo>) {
    let nalus = find_annex_b_nalus(annex_b);
    let mut sps_info: Option<SpsInfo> = None;
    let mut patched_buf: Option<Vec<u8>> = None;

    for (idx, &(sc_start, nal_start, nal_end)) in nalus.iter().enumerate() {
        let nal = &annex_b[nal_start..nal_end];
        if (nal[0] & 0x1F) != 7 {
            continue;
        }
        let Some((mut info, rbsp)) = parse_sps(nal) else {
            continue;
        };

        let eligible = info.frame_mbs_only_flag
            && info.chroma_format_idc == 1
            && info.bit_depth_luma_minus8 == 0
            && info.bit_depth_chroma_minus8 == 0;
        let target_capacity = u32::from(info.max_num_ref_frames).max(2).min(16);
        let needs_patch = eligible
            && (!info.bitstream_restriction_present
                || info.max_num_reorder_frames > 0
                || info.max_dec_frame_buffering < target_capacity);

        if needs_patch {
            let mut w = BitWriter::new();
            if info.vui_present {
                if let Some(br_pos) = info.bitstream_restriction_flag_pos {
                    w.copy_bits_from(&rbsp, 0, br_pos);
                } else {
                    w.copy_bits_from(&rbsp, 0, info.vui_bit_pos);
                    w.write_flag(true); // vui_parameters_present_flag
                    w.write_flag(false); // aspect_ratio_info_present_flag
                    w.write_flag(false); // overscan_info_present_flag
                    w.write_flag(false); // video_signal_type_present_flag
                    w.write_flag(false); // chroma_loc_info_present_flag
                    w.write_flag(false); // timing_info_present_flag
                    w.write_flag(false); // nal_hrd_parameters_present_flag
                    w.write_flag(false); // vcl_hrd_parameters_present_flag
                    w.write_flag(false); // pic_struct_present_flag
                }
            } else {
                w.copy_bits_from(&rbsp, 0, info.vui_bit_pos);
                w.write_flag(true); // vui_parameters_present_flag
                w.write_flag(false); // aspect_ratio_info_present_flag
                w.write_flag(false); // overscan_info_present_flag
                w.write_flag(false); // video_signal_type_present_flag
                w.write_flag(false); // chroma_loc_info_present_flag
                w.write_flag(false); // timing_info_present_flag
                w.write_flag(false); // nal_hrd_parameters_present_flag
                w.write_flag(false); // vcl_hrd_parameters_present_flag
                w.write_flag(false); // pic_struct_present_flag
            }
            // Write bitstream_restriction_flag=1 with zero reorder and >=2 DPB slots.
            w.write_flag(true); // bitstream_restriction_flag
            w.write_flag(true); // motion_vectors_over_pic_boundaries_flag
            w.write_ue(0); // max_bytes_per_pic_denom
            w.write_ue(0); // max_bits_per_mb_denom
            w.write_ue(16); // log2_max_mv_length_horizontal
            w.write_ue(16); // log2_max_mv_length_vertical
            w.write_ue(0); // max_num_reorder_frames = 0
            w.write_ue(target_capacity); // max_dec_frame_buffering

            let new_rbsp = w.finish_rbsp();
            let new_ebsp = ebsp_from_rbsp(&new_rbsp);

            let out = patched_buf.get_or_insert_with(|| {
                let mut v = Vec::with_capacity(annex_b.len() + 16);
                v.extend_from_slice(&annex_b[..sc_start]);
                v
            });
            // Keep prior NALUs unchanged if we already had an earlier rewrite.
            let _ = idx;
            out.extend_from_slice(&annex_b[sc_start..nal_start]);
            out.push(nal[0]); // preserve forbidden_zero_bit, nal_ref_idc, nal_unit_type=7
            out.extend_from_slice(&new_ebsp);

            info.vui_present = true;
            info.bitstream_restriction_present = true;
            info.max_num_reorder_frames = 0;
            info.max_dec_frame_buffering = target_capacity;
            info.patched = true;
        } else if let Some(out) = patched_buf.as_mut() {
            out.extend_from_slice(&annex_b[sc_start..nal_end]);
        }

        if sps_info.is_none() {
            sps_info = Some(info);
        }
        continue;
    }

    // If a rewrite occurred, append any trailing non-SPS NALUs that followed the last SPS.
    if let Some(mut out) = patched_buf {
        // Rebuild cleanly so multiple NALUs before/between/after SPS are never duplicated or dropped.
        out.clear();
        for &(sc_start, nal_start, nal_end) in &nalus {
            let nal = &annex_b[nal_start..nal_end];
            if (nal[0] & 0x1F) == 7
                && let Some((info, rbsp)) = parse_sps(nal)
                && info.frame_mbs_only_flag
                && info.chroma_format_idc == 1
                && info.bit_depth_luma_minus8 == 0
                && info.bit_depth_chroma_minus8 == 0
            {
                let target_capacity = u32::from(info.max_num_ref_frames).max(2).min(16);
                if !info.bitstream_restriction_present
                    || info.max_num_reorder_frames > 0
                    || info.max_dec_frame_buffering < target_capacity
                {
                    let mut w = BitWriter::new();
                    if info.vui_present && let Some(br_pos) = info.bitstream_restriction_flag_pos {
                        w.copy_bits_from(&rbsp, 0, br_pos);
                    } else {
                        w.copy_bits_from(&rbsp, 0, info.vui_bit_pos);
                        w.write_flag(true); // vui_parameters_present_flag
                        for _ in 0..8 {
                            w.write_flag(false);
                        }
                    }
                    w.write_flag(true); // bitstream_restriction_flag
                    w.write_flag(true); // motion_vectors_over_pic_boundaries_flag
                    w.write_ue(0); // max_bytes_per_pic_denom
                    w.write_ue(0); // max_bits_per_mb_denom
                    w.write_ue(16); // log2_max_mv_length_horizontal
                    w.write_ue(16); // log2_max_mv_length_vertical
                    w.write_ue(0); // max_num_reorder_frames = 0
                    w.write_ue(target_capacity); // max_dec_frame_buffering
                    let new_ebsp = ebsp_from_rbsp(&w.finish_rbsp());
                    out.extend_from_slice(&annex_b[sc_start..nal_start]);
                    out.push(nal[0]);
                    out.extend_from_slice(&new_ebsp);
                    continue;
                }
            }
            out.extend_from_slice(&annex_b[sc_start..nal_end]);
        }
        (Cow::Owned(out), sps_info)
    } else {
        (Cow::Borrowed(annex_b), sps_info)
    }
}
