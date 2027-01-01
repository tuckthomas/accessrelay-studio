//! Reusable sampling tables. Live thumbnails use nearest pixel centers.
//! Release tensors use the same virtual 256-pixel crop as the training set.
use super::Result;
use crate::{engine::invalid, live_v3::Region, vision::frame::Frame};

#[derive(Clone, Copy)]
pub(super) struct Image<'a> {
    pub pixels: &'a [u8],
    pub w: usize,
    pub h: usize,
}
impl<'a> From<&'a Frame> for Image<'a> {
    fn from(f: &'a Frame) -> Self {
        Self {
            pixels: &f.pixels,
            w: f.meta.width,
            h: f.meta.height,
        }
    }
}
impl Image<'_> {
    pub(super) fn valid(self) -> bool {
        (1..=16384).contains(&self.w)
            && (1..=16384).contains(&self.h)
            && self.pixels.len() == self.w * self.h * 4
    }
    pub fn fit(self, crop: Region, w: usize, h: usize) -> [usize; 2] {
        let (x, y) = (self.w as f64 * crop.width, self.h as f64 * crop.height);
        let ratio = (w as f64 / x).min(h as f64 / y);
        [
            ((x * ratio).round_ties_even() as usize).clamp(1, w),
            ((y * ratio).round_ties_even() as usize).clamp(1, h),
        ]
    }
}
#[derive(Default)]
pub(super) struct Thumbnail {
    pixels: Vec<u8>,
    columns: Vec<usize>,
    w: usize,
    h: usize,
}
impl Thumbnail {
    pub fn copy(&mut self, src: Image<'_>, crop: Region, [w, h]: [usize; 2]) -> Result<()> {
        if !src.valid() || !crop.valid() || !(1..=2048).contains(&w) || !(1..=2048).contains(&h) {
            return Err(invalid("analysis thumbnail"));
        }
        self.w = w;
        self.h = h;
        self.pixels.resize(w * h * 4, 0);
        self.columns.resize(w, 0);
        let (sx, sy) = (src.w as f64, src.h as f64);
        for (x, out) in self.columns.iter_mut().enumerate() {
            *out = ((crop.left * sx + (x as f64 + 0.5) * (sx * crop.width) / w as f64) as usize)
                .min(src.w - 1)
                * 4;
        }
        for (y, row) in self.pixels.chunks_exact_mut(w * 4).enumerate() {
            let iy = ((crop.top * sy + (y as f64 + 0.5) * (sy * crop.height) / h as f64) as usize)
                .min(src.h - 1);
            let from = &src.pixels[iy * src.w * 4..];
            for (px, &x) in row.chunks_exact_mut(4).zip(&self.columns) {
                px.copy_from_slice(&from[x..x + 4]);
            }
        }
        Ok(())
    }
    pub fn image(&self) -> Image<'_> {
        Image {
            pixels: &self.pixels,
            w: self.w,
            h: self.h,
        }
    }
}
#[derive(Clone, Copy)]
pub(super) enum Normalize {
    Bgr(f32, f32),
    Rgb(f32, f32),
    Temporal([f32; 3], [f32; 3]),
}

impl Normalize {
    // Bounding the endpoints of this affine transform catches overflow
    // without rescanning the entire tensor on every frame.
    pub(super) fn finite(self) -> bool {
        match self {
            Self::Temporal(mean, dev) => (0..3).all(|i| {
                let d = dev[i];
                d.is_finite()
                    && d > 0.
                    && (-mean[i] / d).is_finite()
                    && ((1. - mean[i]) / d).is_finite()
            }),
            Self::Bgr(s, o) | Self::Rgb(s, o) => o.is_finite() && (255. * s + o).is_finite(),
        }
    }
}

#[derive(Default)]
struct Axis {
    low: Vec<i32>,
    high: Vec<i32>,
    weight: Vec<f32>,
}
impl Axis {
    fn build(&mut self, n: usize, src: usize, start: f64, span: f64, grid: bool) {
        self.low.resize(n, 0);
        self.high.resize(n, 0);
        self.weight.resize(n, 0.);
        for i in 0..n {
            let coord = if grid {
                ((i as f64 + 0.5) * 256. / n as f64 - 0.5).clamp(0., 255.)
            } else {
                (start + (i as f64 + 0.5) / n as f64 * span) * src as f64 - 0.5
            };
            let lo = coord.floor();
            let map = |x: f64| {
                let pos = if grid {
                    (start + (x.min(255.) + 0.5) / 256. * span) * src as f64
                } else {
                    x
                };
                (pos as i32).clamp(0, src as i32 - 1)
            };
            self.low[i] = map(lo);
            self.high[i] = map(lo + 1.);
            self.weight[i] = (coord - lo) as f32;
        }
    }
}
#[derive(Default)]
pub(super) struct Sampler {
    x: Axis,
    y: Axis,
    plan: Option<(usize, usize, Region, usize, usize, bool)>,
}
impl Sampler {
    pub fn fill(
        &mut self,
        src: Image<'_>,
        crop: Region,
        content: [usize; 2],
        target: [usize; 2],
        norm: Normalize,
        dst: &mut [f32],
    ) -> Result<()> {
        self.sample::<true>(src, crop, content, target, norm, dst)
    }

    fn sample<const VECTOR: bool>(
        &mut self,
        src: Image<'_>,
        crop: Region,
        [rw, rh]: [usize; 2],
        [w, h]: [usize; 2],
        norm: Normalize,
        dst: &mut [f32],
    ) -> Result<()> {
        if !src.valid()
            || !crop.valid()
            || w > 2048
            || h > 2048
            || !(1..=w).contains(&rw)
            || !(1..=h).contains(&rh)
            || dst.len() != w * h * 3
            || !norm.finite()
        {
            return Err(invalid("RGB plane dimensions"));
        }
        let grid = matches!(norm, Normalize::Temporal(..));
        let key = (src.w, src.h, crop, rw, rh, grid);
        if self.plan != Some(key) {
            self.x.build(rw, src.w, crop.left, crop.width, grid);
            self.y.build(rh, src.h, crop.top, crop.height, grid);
            self.plan = Some(key);
        }
        #[cfg(target_arch = "x86_64")]
        let vector = VECTOR && std::arch::is_x86_feature_detected!("avx2");
        for y in 0..rh {
            let top = &src.pixels[self.y.low[y] as usize * src.w * 4..];
            let bottom = &src.pixels[self.y.high[y] as usize * src.w * 4..];
            let dy = self.y.weight[y];
            let mut start = 0;
            #[cfg(target_arch = "x86_64")]
            if vector {
                // Safety: table entries are clamped to whole pixels, and full eight-wide
                // stores fit within the content width of each plane.
                start =
                    unsafe { vector_row(&self.x, top, bottom, dy, norm, &mut dst[y * w..], w * h) };
            }
            for x in start..rw {
                let l = self.x.low[x] as usize * 4;
                let r = self.x.high[x] as usize * 4;
                let dx = self.x.weight[x];
                for c in 0..3 {
                    let k = if matches!(norm, Normalize::Bgr(..)) {
                        c
                    } else {
                        2 - c
                    };
                    let sample = |row: &[u8]| {
                        let (a, b) = (row[l + k] as f32, row[r + k] as f32);
                        if grid {
                            a + (b - a) * dx
                        } else {
                            a * (1. - dx) + b * dx
                        }
                    };
                    let (a, b) = (sample(top), sample(bottom));
                    dst[c * w * h + y * w + x] = match norm {
                        Normalize::Temporal(mean, dev) => {
                            ((a + (b - a) * dy) / 255. - mean[c]) / dev[c]
                        }
                        Normalize::Bgr(scale, offset) | Normalize::Rgb(scale, offset) => {
                            (a * (1. - dy) + b * dy) * scale + offset
                        }
                    }
                }
            }
        }
        Ok(())
    }
}
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn vector_row(
    axis: &Axis,
    top: &[u8],
    bottom: &[u8],
    dy: f32,
    norm: Normalize,
    dst: &mut [f32],
    plane: usize,
) -> usize {
    use std::arch::x86_64::*;
    let end = axis.low.len() / 8 * 8;
    unsafe {
        let ones = _mm256_set1_ps(1.);
        let vertical = _mm256_set1_ps(dy);
        let mask = _mm256_set1_epi32(255);
        for x in (0..end).step_by(8) {
            let left = _mm256_loadu_si256(axis.low.as_ptr().add(x).cast());
            let right = _mm256_loadu_si256(axis.high.as_ptr().add(x).cast());
            let dx = _mm256_loadu_ps(axis.weight.as_ptr().add(x));
            let tl = _mm256_i32gather_epi32::<4>(top.as_ptr().cast(), left);
            let tr = _mm256_i32gather_epi32::<4>(top.as_ptr().cast(), right);
            let bl = _mm256_i32gather_epi32::<4>(bottom.as_ptr().cast(), left);
            let br = _mm256_i32gather_epi32::<4>(bottom.as_ptr().cast(), right);
            let blend = |a, b, f| {
                if matches!(norm, Normalize::Temporal(..)) {
                    _mm256_add_ps(a, _mm256_mul_ps(_mm256_sub_ps(b, a), f))
                } else {
                    _mm256_add_ps(
                        _mm256_mul_ps(a, _mm256_sub_ps(ones, f)),
                        _mm256_mul_ps(b, f),
                    )
                }
            };
            for c in 0..3 {
                let channel = if matches!(norm, Normalize::Bgr(..)) {
                    c
                } else {
                    2 - c
                };
                let shift = _mm_cvtsi32_si128((channel * 8) as i32);
                let extract =
                    |p| _mm256_cvtepi32_ps(_mm256_and_si256(_mm256_srl_epi32(p, shift), mask));
                let p = blend(
                    blend(extract(tl), extract(tr), dx),
                    blend(extract(bl), extract(br), dx),
                    vertical,
                );
                let v = match norm {
                    Normalize::Temporal(mean, dev) => _mm256_div_ps(
                        _mm256_sub_ps(
                            _mm256_div_ps(p, _mm256_set1_ps(255.)),
                            _mm256_set1_ps(mean[c]),
                        ),
                        _mm256_set1_ps(dev[c]),
                    ),
                    Normalize::Bgr(s, o) | Normalize::Rgb(s, o) => {
                        _mm256_add_ps(_mm256_mul_ps(p, _mm256_set1_ps(s)), _mm256_set1_ps(o))
                    }
                };
                _mm256_storeu_ps(dst.as_mut_ptr().add(c * plane + x), v);
            }
        }
    }
    end
}
pub(super) fn iou(a: Region, b: Region, min_union: f64) -> f64 {
    let area = ((a.left + a.width).min(b.left + b.width) - a.left.max(b.left)).max(0.)
        * ((a.top + a.height).min(b.top + b.height) - a.top.max(b.top)).max(0.);
    area / (a.width * a.height + b.width * b.height - area).max(min_union)
}

#[cfg(test)]
mod reference;

#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn planar_order_padding_and_tail() {
        let bytes = [2, 8, 14, 255].repeat(11 * 3);
        let src = Image {
            pixels: &bytes,
            w: 11,
            h: 3,
        };
        let mut output = [-1.; 3 * 12 * 3];
        Sampler::default()
            .fill(
                src,
                Region::FULL,
                [11, 3],
                [12, 3],
                Normalize::Bgr(1., 0.),
                &mut output,
            )
            .unwrap();
        for (plane, color) in output.chunks_exact(36).zip([2., 8., 14.]) {
            assert!(
                plane
                    .chunks_exact(12)
                    .all(|row| row[..11] == [color; 11] && row[11] == -1.)
            );
        }
        Sampler::default()
            .fill(
                src,
                Region::FULL,
                [12, 3],
                [12, 3],
                Normalize::Temporal([0.; 3], [1.; 3]),
                &mut output,
            )
            .unwrap();
        assert_eq!(output[0], 14. / 255.);
        assert_eq!(output[72], 2. / 255.);
    }
}
