//! OCR and heading edge persistence use reusable, owner-local storage.
use super::{
    Result,
    image::{Image, Normalize, Sampler, Thumbnail},
    ort::Runner,
};
use crate::{
    engine::invalid,
    live_v3::{Line, Region, Text},
};

// Match VisionSession.SliceCrop. Rounding the span alone can lose the last
// row or column and shift narrow text when the source origin is fractional.
fn pixel_bounds(src: Image<'_>, r: Region) -> Option<[usize; 4]> {
    if !r.valid() || src.w == 0 || src.h == 0 {
        return None;
    }
    let axis = |start: f64, span: f64, n: usize| {
        let lo = ((start * n as f64).floor() as usize).min(n - 1);
        let hi = (((start + span) * n as f64).ceil() as usize).clamp(lo + 1, n);
        (lo, hi - lo)
    };
    let (x, w) = axis(r.left, r.width, src.w);
    let (y, h) = axis(r.top, r.height, src.h);
    Some([x, y, w, h])
}
fn crop_geometry(src: Image<'_>, r: Region) -> Result<(Region, [usize; 2])> {
    let [x, y, w, h] = pixel_bounds(src, r).ok_or_else(|| invalid("OCR crop"))?;
    let aligned = Region {
        left: x as f64 / src.w as f64,
        top: y as f64 / src.h as f64,
        width: w as f64 / src.w as f64,
        height: h as f64 / src.h as f64,
    };
    let dims = if w.max(h) > 2048 {
        src.fit(aligned, 2048, 2048)
    } else {
        [w, h]
    };
    Ok((aligned, dims))
}
pub(super) fn crop(src: Image<'_>, r: Region, scratch: &mut Thumbnail) -> Result<()> {
    let (aligned, dims) = crop_geometry(src, r)?;
    scratch.copy(src, aligned, dims)
}

#[derive(Default)]
struct Components {
    visited: Vec<u8>,
    queue: Vec<u32>,
    boxes: Vec<(Region, usize)>,
}
impl Components {
    fn find(&mut self, scores: &[f32], w: usize, h: usize) -> Result<()> {
        self.boxes.clear();
        if !(1..=1536).contains(&w) || !(1..=1536).contains(&h) || scores.len() != w * h {
            return Err(invalid("OCR detector map"));
        }
        self.visited.resize(scores.len(), 0);
        self.visited.fill(0);
        for start in 0..scores.len() {
            if self.visited[start] != 0
                || !scores[start].is_finite()
                || (scores[start] as f64) < 0.3
            {
                continue;
            }
            self.queue.clear();
            self.queue.push(start as u32);
            self.visited[start] = 1;
            let (mut x0, mut x1, mut y0, mut y1) = (start % w, start % w, start / w, start / w);
            let (mut head, mut sum) = (0, 0.);
            while head < self.queue.len() {
                let at = self.queue[head] as usize;
                head += 1;
                let (x, y) = (at % w, at / w);
                sum += scores[at] as f64;
                x0 = x0.min(x);
                x1 = x1.max(x);
                y0 = y0.min(y);
                y1 = y1.max(y);
                for i in [
                    if x > 0 { at - 1 } else { at },
                    if x + 1 < w { at + 1 } else { at },
                    at.wrapping_sub(w),
                    at + w,
                ] {
                    if i < scores.len()
                        && self.visited[i] == 0
                        && scores[i].is_finite()
                        && scores[i] as f64 >= 0.3
                    {
                        self.visited[i] = 1;
                        self.queue.push(i as u32);
                    }
                }
            }
            if head < 8 || sum / (head as f64) < 0.55 || x1 - x0 < 4 || y1 - y0 < 2 {
                continue;
            }
            let margin = ((y1 - y0) as f64 * 0.55).max(2.);
            let left = (x0 as f64 - margin).max(0.) / w as f64;
            let top = (y0 as f64 - margin).max(0.) / h as f64;
            let width = ((x1 + 1) as f64 + margin).min(w as f64) / w as f64 - left;
            let height = ((y1 + 1) as f64 + margin).min(h as f64) / h as f64 - top;
            if width < height * 0.7 || height > 0.12 {
                continue;
            }
            let item = Region {
                left,
                top,
                width,
                height,
            };
            let rank = self.boxes.partition_point(|(r, _)| r.width >= width);
            if rank < 64 {
                if self.boxes.len() == 64 {
                    self.boxes.pop();
                }
                self.boxes.insert(rank, (item, start));
            }
        }
        Ok(())
    }
}
fn alphabet(metadata: &str) -> Result<Vec<String>> {
    let mut characters = vec![String::new()];
    for s in metadata.trim_end_matches(['\r', '\n']).split('\n') {
        let s = s.trim_end_matches('\r');
        if s.len() > 64 || characters.len() >= 65535 {
            return Err(invalid("OCR alphabet size"));
        }
        characters.push(s.into());
    }
    characters.push(" ".into());
    Ok(characters)
}

// Keep the winning class from every step, including blanks. Consecutive
// repeats collapse, but the same character after a blank is emitted again.
fn decode_line(
    characters: &[String],
    dims: &[i64],
    values: &[f32],
    bounds: Region,
    buffer: &mut String,
) -> Result<Option<Line>> {
    buffer.clear();
    let n = characters.len();
    if dims.len() != 3
        || dims[0] != 1
        || dims[2] != n as i64
        || !(0..=4096).contains(&dims[1])
        || n == 0
        || values.len() != dims[1] as usize * n
    {
        return Err(invalid("OCR recognition dimensions"));
    }
    let (mut previous, mut count, mut sum) = (usize::MAX, 0, 0.);
    for p in values.chunks_exact(n) {
        let mut best = 0;
        for k in 1..n {
            if p[k] > p[best] {
                best = k;
            }
        }
        if best != 0 && best != previous {
            if buffer.len() + characters[best].len() > 512 || !(0.0..=1.).contains(&p[best]) {
                return Ok(None);
            }
            buffer.push_str(&characters[best]);
            sum += p[best] as f64;
            count += 1;
        }
        previous = best;
    }
    if count == 0 || sum / (count as f64) < 0.65 {
        return Ok(None);
    }
    let mut text = Text::default();
    text.put(buffer.trim())
        .map_err(|_| invalid("OCR text length"))?;
    Ok(Some(Line {
        bounds,
        confidence: sum / count as f64,
        text,
    }))
}

pub(crate) struct Ocr {
    pub(super) detector: Runner,
    pub(super) recognizer: Runner,
    components: Components,
    sampler: Sampler,
    characters: Vec<String>,
    text: String,
}
impl Ocr {
    pub(super) fn new(detector: Runner, mut recognizer: Runner) -> Result<Self> {
        let characters = alphabet(&recognizer.metadata(c"character")?)?;
        recognizer.prepare(&[1, 3, 48, 320])?;
        Ok(Self {
            detector,
            recognizer,
            components: Components::default(),
            sampler: Sampler::default(),
            characters,
            text: String::with_capacity(512),
        })
    }
    pub(super) fn read(
        &mut self,
        image: Image<'_>,
        lines: &mut Vec<Line>,
        cancel: impl Fn() -> bool,
    ) -> Result<bool> {
        lines.clear();
        if cancel() {
            return Ok(false);
        }
        let scale = (1536. / image.w.max(image.h) as f64).min(1.);
        let dimension =
            |n: usize| ((n as f64 * scale / 32.).round_ties_even() as usize * 32).clamp(32, 1536);
        let (w, h) = (dimension(image.w), dimension(image.h));
        let input = self.detector.prepare(&[1, 3, h as i64, w as i64])?;
        let norm = Normalize::Bgr(1. / 127.5, -1.);
        self.sampler
            .fill(image, Region::FULL, [w, h], [w, h], norm, input)?;
        self.detector.run()?;
        let (shape, values) = self.detector.output(0)?;
        let [1, 1, mh, mw] = shape else {
            return Err(invalid("OCR detector shape"));
        };
        self.components.find(values, *mw as usize, *mh as usize)?;
        for &(bounds, _) in &self.components.boxes {
            if cancel() {
                lines.clear();
                return Ok(false);
            }
            let rw = ((48. * bounds.width * image.w as f64 / (bounds.height * image.h as f64))
                .ceil() as usize)
                .clamp(1, 320);
            let input = self.recognizer.prepare(&[1, 3, 48, 320])?;
            input.fill(0.);
            self.sampler
                .fill(image, bounds, [rw, 48], [320, 48], norm, input)?;
            self.recognizer.run()?;
            let (dims, values) = self.recognizer.output(0)?;
            if let Some(line) = decode_line(&self.characters, dims, values, bounds, &mut self.text)?
            {
                lines.push(line);
            }
        }
        Ok(true)
    }
}

#[derive(Default)]
pub(crate) struct Heading {
    region: Region,
    edges: Vec<(f64, f64, f64, f64, i32)>,
    seen: bool,
    missing: u32,
    last: i64,
}
impl Heading {
    fn light(src: Image<'_>, u: usize, v: usize) -> i32 {
        let p = &src.pixels[4 * (v * src.w + u)..];
        (p[0] as i32 + 2 * p[1] as i32 + p[2] as i32) / 4
    }
    pub(super) fn set(&mut self, src: Image<'_>, parent: Region, b: Region) {
        self.edges.clear();
        self.seen = false;
        self.missing = 0;
        self.last = 0;
        let left = parent.left + b.left * parent.width;
        let top = parent.top + b.top * parent.height;
        self.region = Region {
            left,
            top,
            width: (parent.width * b.width).min(1. - left),
            height: (parent.height * b.height).min(1. - top),
        };
        if !self.region.valid() || !b.valid() || !parent.valid() || !src.valid() {
            return;
        }
        let light = |x: f64, y: f64| {
            let u = (((b.left + x * b.width) * src.w as f64) as usize).min(src.w - 1);
            let v = (((b.top + y * b.height) * src.h as f64) as usize).min(src.h - 1);
            Self::light(src, u, v)
        };
        for y in 1..12 {
            for x in 1..39 {
                let (u, v) = (x as f64 / 40., y as f64 / 13.);
                for (dx, dy) in [(1. / 40., 0.), (0., 1. / 13.)] {
                    let c = light(u, v) - light(u + dx, v + dy);
                    if c.abs() >= 85 {
                        self.edges.push((u, v, dx, dy, c.signum()));
                    }
                }
            }
        }
        if self.edges.len() < 24 {
            self.edges.clear();
        }
    }
    pub fn active(&self) -> bool {
        !self.edges.is_empty()
    }
    pub(super) fn cleared(&mut self, src: Image<'_>, at: i64) -> bool {
        if at <= self.last || !self.active() || !src.valid() {
            return false;
        }
        // Sample the integer-aligned heading rectangle in place, just as if
        // the host had supplied a separate cropped frame.
        let Some([x, y, w, h]) = pixel_bounds(src, self.region) else {
            return false;
        };
        let light = |u: f64, v: f64| {
            let u = x + ((u * w as f64) as usize).min(w - 1);
            let v = y + ((v * h as f64) as usize).min(h - 1);
            Self::light(src, u, v)
        };
        self.last = at;
        let present = self
            .edges
            .iter()
            .filter(|&&(u, v, dx, dy, sign)| sign * (light(u, v) - light(u + dx, v + dy)) >= 35)
            .count();
        let agreement = present as f64 / self.edges.len() as f64;
        if agreement >= 0.5 {
            self.seen = true;
        }
        if agreement >= 0.18 {
            self.missing = 0;
        } else if self.seen {
            self.missing += 1;
            if self.missing >= 2 {
                self.seen = false;
                return true;
            }
        }
        false
    }
}
#[cfg(test)]
#[path = "ocr/checks.rs"]
mod paired;
#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn fractional_crop_and_heading_use_the_same_source_pixels() {
        let parent = Region {
            left: 0.21875,
            top: 0.125,
            width: 0.5,
            height: 0.5,
        };
        let mut pixels = vec![0; 81 * 31 * 4];
        for (i, pixel) in pixels.chunks_exact_mut(4).enumerate() {
            let x = (i % 81) as u8;
            pixel.copy_from_slice(&[x, (x % 2) * 255, (i / 81) as u8, 255]);
        }
        let src = Image {
            pixels: &pixels,
            w: 81,
            h: 31,
        };
        let mut scratch = Thumbnail::default();
        crop(src, parent, &mut scratch).unwrap();
        let local = scratch.image();
        assert_eq!((local.w, local.h), (42, 17));
        assert_eq!(&local.pixels[..4], &[17, 255, 3, 255]);
        assert_eq!(&local.pixels[local.pixels.len() - 4..], &[58, 0, 19, 255]);
        let mut heading = Heading::default();
        heading.set(local, parent, Region::FULL);
        assert!(heading.active());
        assert!(!heading.cleared(src, 10));
        assert!(heading.seen);
        // A GPU-only frame or short buffer carries no evidence that text disappeared.
        assert!(!heading.cleared(Image { pixels: &[], ..src }, 11));
        assert!(!heading.cleared(
            Image {
                pixels: &pixels[..4],
                ..src
            },
            12
        ));
        assert_eq!(heading.last, 10);
        pixels.fill(0);
        let blank = Image {
            pixels: &pixels,
            w: 81,
            h: 31,
        };
        assert!(!heading.cleared(blank, 11));
        assert!(!heading.cleared(blank, 11)); // a repeated frame is not a second wipe
        assert!(heading.cleared(blank, 12));
        assert!(!heading.cleared(blank, 13));
        // Geometry only. No allocation for a 4K capture.
        let large = Image {
            pixels: &[],
            w: 3840,
            h: 2160,
        };
        assert_eq!(crop_geometry(large, Region::FULL).unwrap().1, [2048, 1152]);
        assert!(crop_geometry(large, Region::default()).is_err());
    }

    #[test]
    fn component_thresholds_margins_and_stable_widest_sixty_four() {
        let mut cc = Components::default();
        let mut map = vec![0.; 256 * 256];
        // Two fragments each too narrow until the bridge reaches 0.3.
        for y in 5..8 {
            map[y * 256 + 5..y * 256 + 8].fill(0.9);
            map[y * 256 + 9..y * 256 + 12].fill(0.9);
            map[y * 256 + 30..y * 256 + 45].fill(0.54); // below the mean floor
        }
        map[6 * 256 + 8] = 0.299;
        cc.find(&map, 256, 256).unwrap();
        assert!(cc.boxes.is_empty());
        map[6 * 256 + 8] = 0.3;
        cc.find(&map, 256, 256).unwrap();
        assert_eq!(cc.boxes.len(), 1);
        let b = cc.boxes[0].0;
        assert_eq!((b.left, b.top), (3. / 256., 3. / 256.));
        assert_eq!((b.width, b.height), (11. / 256., 7. / 256.));
        map.fill(0.);
        for i in 0..65 {
            let x = 4 + i % 8 * 20;
            let y = 4 + i / 8 * 20;
            let width = if i == 64 { 14 } else { 5 };
            for row in y..y + 3 {
                map[row * 256 + x..row * 256 + x + width].fill(0.55);
            }
        }
        cc.find(&map, 256, 256).unwrap();
        assert_eq!(cc.boxes.len(), 64);
        assert_eq!(cc.boxes[0].1, 164 * 256 + 4);
        for (i, &(_, start)) in cc.boxes[1..].iter().enumerate() {
            assert_eq!(start, (4 + i / 8 * 20) * 256 + 4 + i % 8 * 20);
        }
        assert!(cc.find(&map[..100], 256, 256).is_err());
        assert!(cc.boxes.is_empty());
        assert!(cc.find(&[], 1537, 0).is_err());
    }

    #[test]
    fn ctc_blanks_break_repeats_and_only_emitted_scores_count() {
        let chars = alphabet("A\r\né\r\n").unwrap();
        let rows = [
            [0., 0.875, 0., 0.],
            [0., 0.375, 0., 0.], // duplicate ignored
            [0.75, 0., 0., 0.],
            [0., 0.75, 0.75, 0.], // first winner on a tie
            [0., 0., 0.875, 0.],
            [0., 0., 0., 0.5], // trim whitespace after scoring
        ];
        let mut text = String::new();
        let line = decode_line(
            &chars,
            &[1, 6, 4],
            rows.as_flattened(),
            Region::FULL,
            &mut text,
        )
        .unwrap()
        .unwrap();
        assert_eq!(line.text.read().unwrap(), "AAé");
        assert_eq!(line.confidence, 0.75);
        for row in [
            [1., 0., 0., 0.],
            [0., 0.64, 0., 0.],
            [0., f32::INFINITY, 0., 0.],
        ] {
            assert!(
                decode_line(&chars, &[1, 1, 4], &row, Region::FULL, &mut text)
                    .unwrap()
                    .is_none()
            );
        }
        assert!(decode_line(&chars, &[1, 1, 5], &rows[0], Region::FULL, &mut text).is_err());
        assert!(decode_line(&chars, &[1, 2, 4], &rows[0], Region::FULL, &mut text).is_err());
        let long = [0., 0., 1., 0., 1., 0., 0., 0.].repeat(257);
        let line = decode_line(&chars, &[1, 512, 4], &long[..2048], Region::FULL, &mut text)
            .unwrap()
            .unwrap();
        assert_eq!(line.text.read().unwrap().len(), 512);
        assert!(
            decode_line(&chars, &[1, 514, 4], &long, Region::FULL, &mut text)
                .unwrap()
                .is_none()
        );
    }

    #[test]
    #[ignore = "Opt-in OCR components and CTC workload without model inference"]
    fn measure_ocr_postprocessing() {
        use std::hint::black_box;
        let mut map = vec![0.; 512 * 288];
        for i in 0..36 {
            let x = 4 + i % 6 * 80;
            let y = 8 + i / 6 * 42;
            for row in y..y + 5 {
                map[row * 512 + x..row * 512 + x + 40].fill(0.9);
            }
        }
        let chars = alphabet("A\nB").unwrap();
        let scores = [0., 0.9, 0., 0., 0., 0., 0.9, 0.].repeat(40);
        let mut text = String::with_capacity(512);
        let mut cc = Components::default();
        super::super::pose::measure_decode("ocr 512x288 lines=36 steps=80 classes=4", || {
            cc.find(black_box(&map), 512, 288).unwrap();
            for &(b, _) in &cc.boxes {
                let line = decode_line(&chars, &[1, 80, 4], black_box(&scores), b, &mut text)
                    .unwrap()
                    .unwrap();
                black_box(line);
            }
        });
        assert_eq!(cc.boxes.len(), 36);
    }

    #[test]
    fn cannot_connect_across_row_edges() {
        let mut map = vec![0.; 128 * 128];
        for y in 36..40 {
            map[128 * y..128 * y + 4].fill(0.9);
            map[128 * y + 124..128 * y + 128].fill(0.9);
        }
        let mut cc = Components::default();
        cc.find(&map, 128, 128).unwrap();
        assert!(cc.boxes.is_empty());
        for y in 40..45 {
            map[128 * y + 45..128 * y + 75].fill(0.9);
        }
        cc.find(&map, 128, 128).unwrap();
        assert_eq!(cc.boxes.len(), 1);
    }
}
