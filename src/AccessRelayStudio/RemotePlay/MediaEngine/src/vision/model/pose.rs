use super::{
    Result,
    image::{Image, Normalize, Sampler, Thumbnail, iou},
    ort::Runner,
};
use crate::{
    engine::invalid,
    live_v3::{Joint, Person, Region, unit},
};

pub(crate) struct Pose {
    pub(super) runner: Runner,
    pub(super) backups: std::collections::VecDeque<super::fallback::Backup>,
    pub(super) pace: super::fallback::Pace,
    pub(super) size: usize,
    pub(super) thumb: Thumbnail,
    sample: Sampler,
    candidates: Vec<usize>,
    scratch: Vec<Person>,
}
fn map(crop: Region, b: Region) -> Region {
    Region {
        left: crop.left + b.left * crop.width,
        top: crop.top + b.top * crop.height,
        width: b.width * crop.width,
        height: b.height * crop.height,
    }
}
fn duplicate(a: &Person, b: &Person, aspect: f64) -> bool {
    let scale = a.bounds.height.min(b.bounds.height);
    if scale <= 0. {
        return false;
    }
    let (mut shared, mut torso, mut sum) = (0, 0, 0.);
    for (i, (a, b)) in a.keypoints.iter().zip(b.keypoints.iter()).enumerate() {
        if a.confidence < 0.35 || b.confidence < 0.35 {
            continue;
        }
        let distance = ((a.x - b.x) * aspect).hypot(a.y - b.y) / scale;
        if !distance.is_finite() || distance > 0.1 {
            return false;
        }
        if matches!(i, 5 | 6 | 11 | 12) {
            if distance > 0.03 {
                return false;
            }
            torso += 1;
        }
        sum += distance;
        shared += 1;
    }
    shared >= 12 && torso == 4 && sum / shared as f64 <= 0.025
}
impl Pose {
    pub(super) fn new(mut runner: Runner, size: usize) -> Result<Self> {
        if !matches!(size, 416 | 640) || runner.output_count() != 2 {
            return Err(invalid("body model signature"));
        }
        runner.prepare(&[1, 3, size as i64, size as i64])?;
        let mut model = Self {
            runner,
            backups: Default::default(),
            pace: Default::default(),
            size,
            thumb: Thumbnail::default(),
            sample: Sampler::default(),
            candidates: Vec::with_capacity(256),
            scratch: Vec::with_capacity(40),
        };
        // Compile kernels and exercise dynamic output sizes before publishing this candidate.
        let blank = vec![0; size * size * 4];
        model.acquire(
            Image {
                pixels: &blank,
                w: size,
                h: size,
            },
            Some(Region::FULL),
        )?;
        model.scratch.clear();
        Ok(model)
    }
    pub(super) fn step_down(&mut self, cuda: bool) -> Option<u32> {
        while let Some(asset) = self.backups.pop_front() {
            if let Ok(mut next) = asset
                .open(&self.runner, cuda)
                .and_then(|runner| Self::new(runner, asset.size))
            {
                next.backups = std::mem::take(&mut self.backups);
                next.pace.interval = self.pace.interval;
                *self = next;
                return Some(asset.rank);
            }
        }
        None
    }
    pub(super) fn live(
        &mut self,
        src: Image<'_>,
        crop: Region,
        output: &mut Vec<Person>,
    ) -> Result<()> {
        self.thumb
            .copy(src, crop, src.fit(crop, self.size, self.size))?;
        Self::detect(
            &mut self.runner,
            &mut self.sample,
            &mut self.candidates,
            self.size,
            self.thumb.image(),
            Some(Region::FULL),
            &mut self.scratch,
        )?;
        output.clear();
        for person in &self.scratch {
            let mut p = *person;
            p.bounds = map(crop, p.bounds);
            for k in &mut p.keypoints {
                k.x = crop.left + k.x * crop.width;
                k.y = crop.top + k.y * crop.height;
            }
            if p.valid() {
                output.push(p);
            }
        }
        Ok(())
    }
    pub(super) fn acquired(&self) -> &[Person] {
        &self.scratch
    }
    pub(super) fn acquire(&mut self, src: Image<'_>, crop: Option<Region>) -> Result<&[Person]> {
        Self::detect(
            &mut self.runner,
            &mut self.sample,
            &mut self.candidates,
            self.size,
            src,
            crop,
            &mut self.scratch,
        )?;
        Ok(&self.scratch)
    }
    fn detect(
        runner: &mut Runner,
        sampler: &mut Sampler,
        candidates: &mut Vec<usize>,
        size: usize,
        src: Image<'_>,
        search: Option<Region>,
        output: &mut Vec<Person>,
    ) -> Result<()> {
        let region = search.unwrap_or(Region::FULL);
        let (w, h) = (src.w as f64, src.h as f64);
        let ratio = (size as f64 / (w * region.width)).min(size as f64 / (h * region.height));
        let rw = ((w * region.width * ratio) as usize).clamp(1, size);
        let rh = ((h * region.height * ratio) as usize).clamp(1, size);
        let input = runner.prepare(&[1, 3, size as i64, size as i64])?;
        input.fill(114.);
        sampler.fill(
            src,
            region,
            [rw, rh],
            [size, size],
            Normalize::Bgr(1., 0.),
            input,
        )?;
        runner.run()?;
        let det = runner.output(0)?.1;
        let joints = runner.output(1)?.1;
        let n = det.len() / 5;
        if n > 65536 || n * 5 != det.len() || n * 51 != joints.len() {
            return Err(invalid("17-joint pose output"));
        }
        let floor = if search.is_some() { 0.25 } else { 0.45 };
        candidates.clear();
        for i in 0..n {
            let v = &det[5 * i..][..5];
            if (floor..=1.).contains(&(v[4] as f64)) && v[..4].iter().all(|x| x.is_finite()) {
                candidates.push(i);
            }
        }
        candidates
            .sort_unstable_by(|&a, &b| det[b * 5 + 4].total_cmp(&det[a * 5 + 4]).then(a.cmp(&b)));
        let x = |v: f32| region.left + v as f64 / (ratio * w);
        let y = |v: f32| region.top + v as f64 / (ratio * h);
        output.clear();
        for &i in candidates.iter() {
            let v = &det[5 * i..][..5];
            let (left, top) = (x(v[0]).clamp(0., 1.), y(v[1]).clamp(0., 1.));
            let width = x(v[2]).clamp(0., 1.) - left;
            let height = y(v[3]).clamp(0., 1.) - top;
            if width < 0.01 || height < 0.025 {
                continue;
            }
            let mut p = Person {
                bounds: Region {
                    left,
                    top,
                    width,
                    height,
                },
                confidence: v[4] as f64,
                ..Default::default()
            };
            for (k, j) in p.keypoints.iter_mut().zip(joints[i * 51..].chunks_exact(3)) {
                *k = Joint {
                    x: x(j[0]),
                    y: y(j[1]),
                    confidence: j[2] as f64,
                    z: 0.,
                };
            }
            if p.valid()
                && output
                    .iter()
                    .all(|q| iou(q.bounds, p.bounds) < 0.45 && !duplicate(&p, q, w / h))
            {
                output.push(p);
                if output.len() == 40 {
                    break;
                }
            }
        }
        Ok(())
    }
}

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub(crate) struct Hand {
    pub region: Region,
    pub side: u32,
    pub flags: u32,
    pub score: f64,
    pub handedness: f64,
    pub joints: [Joint; 21],
    pub center_x: f64,
    pub center_y: f64,
    pub radius: f64,
    pub confidence: f64,
    pub palm_distance: f64,
    pub tip_distance: f64,
}
pub(super) struct Hands {
    pub runner: Runner,
    sample: Sampler,
}
impl Hands {
    pub fn new(mut runner: Runner) -> Result<Self> {
        if runner.output_count() < 3 {
            return Err(invalid("hand output count"));
        }
        runner.prepare(&[1, 3, 224, 224])?;
        Ok(Self {
            runner,
            sample: Sampler::default(),
        })
    }
}

#[derive(Default)]
pub(super) struct HandPatch {
    image: Thumbnail,
    crop: Region,
    region: Region,
    local: Region,
    side: u32,
}
impl HandPatch {
    pub fn subject(crop: Region, people: &[Person]) -> Option<&Person> {
        let metric = |p: &Person| {
            if crop.width < 0.99 || crop.height < 0.99 {
                (p.bounds.left + 0.5 * p.bounds.width - crop.left - 0.5 * crop.width).powi(2)
                    + (p.bounds.top + 0.5 * p.bounds.height - crop.top - 0.5 * crop.height).powi(2)
            } else {
                1. - p.confidence
            }
        };
        people.iter().min_by(|a, b| metric(a).total_cmp(&metric(b)))
    }
    pub fn prepare(&mut self, src: Image<'_>, crop: Region, people: &[Person]) -> Result<bool> {
        let Some(p) = Self::subject(crop, people) else {
            return Ok(false);
        };
        let (r, l) = (p.keypoints[10], p.keypoints[9]);
        let (wrist, side) = if r.confidence >= 0.25 && (l.confidence < 0.25 || r.y <= l.y) {
            (r, 2)
        } else if l.confidence >= 0.25 {
            (l, 1)
        } else {
            return Ok(false);
        };
        let width = (p.bounds.height * 0.44).clamp(0.14, 0.24).min(crop.width);
        let height = (width * src.w as f64 / src.h as f64).min(crop.height);
        let left = (wrist.x - width * 0.5).clamp(crop.left, crop.left + (crop.width - width));
        let top = (wrist.y - height * 0.58).clamp(crop.top, crop.top + (crop.height - height));
        let region = Region {
            left,
            top,
            width,
            height,
        };
        let x = ((left - crop.left) / crop.width).clamp(0., 0.99);
        let y = ((top - crop.top) / crop.height).clamp(0., 0.99);
        let local = Region {
            left: x,
            top: y,
            width: (width / crop.width).clamp(0.01, 1. - x),
            height: (height / crop.height).clamp(0.01, 1. - y),
        };
        let (pw, ph) = (crop.width * src.w as f64, crop.height * src.h as f64);
        let scale = (1024. / pw.max(ph)).min(1.);
        self.image.copy(
            src,
            crop,
            [
                ((pw * scale).round_ties_even() as usize).clamp(1, 1024),
                ((ph * scale).round_ties_even() as usize).clamp(1, 1024),
            ],
        )?;
        self.crop = crop;
        self.region = region;
        self.local = local;
        self.side = side;
        Ok(true)
    }
}
impl Hands {
    pub fn detect(&mut self, input: &HandPatch) -> Result<Option<Hand>> {
        let patch = input.image.image();
        let region = input.region;
        let Region {
            left,
            top,
            width,
            height,
        } = region;
        let data = self.runner.prepare(&[1, 3, 224, 224])?;
        self.sample.fill(
            patch,
            input.local,
            [224; 2],
            [224; 2],
            Normalize::Rgb(1. / 255., 0.),
            data,
        )?;
        self.runner.run()?;
        let xyz = self.runner.output(0)?.1;
        let score = self
            .runner
            .output(1)?
            .1
            .first()
            .copied()
            .unwrap_or(f32::NAN) as f64;
        let handedness = self
            .runner
            .output(2)?
            .1
            .first()
            .copied()
            .unwrap_or(f32::NAN) as f64;
        if xyz.len() < 63 || !unit(score) || !handedness.is_finite() {
            return Ok(None);
        }
        let mut hand = Hand {
            region,
            side: input.side,
            score,
            handedness,
            ..Default::default()
        };
        for (k, j) in hand.joints.iter_mut().zip(xyz.chunks_exact(3)) {
            if !j[0].is_finite() || !j[1].is_finite() {
                return Ok(None);
            }
            *k = Joint {
                x: (left + (j[0] / 224.) as f64 * width).clamp(0., 1.),
                y: (top + (j[1] / 224.) as f64 * height).clamp(0., 1.),
                confidence: score,
                z: if j[2].is_finite() {
                    (j[2] / 224.) as f64
                } else {
                    0.
                },
            };
        }
        hand.held_object(patch, input.crop, input.local);
        Ok(Some(hand))
    }
}
impl Hand {
    fn held_object(&mut self, image: Image<'_>, crop: Region, local: Region) {
        let (w, h) = (image.w as f64, image.h as f64);
        let (x, y) = ((local.left * w) as usize, (local.top * h) as usize);
        let end_x = (((local.left + local.width) * w).ceil() as usize).min(image.w);
        let end_y = (((local.top + local.height) * h).ceil() as usize).min(image.h);
        let (cw, ch) = (end_x.saturating_sub(x), end_y.saturating_sub(y));
        if cw < 16 || ch < 16 {
            return;
        }
        let step = if cw > 140 { 2 } else { 1 };
        let (mut count, mut sx, mut sy, mut total) = (0usize, 0usize, 0usize, 0usize);
        for row in (y..end_y).step_by(step) {
            for col in (x..end_x).step_by(step) {
                total += 1;
                let rgb = &image.pixels[4 * (row * image.w + col)..];
                let (b, g, r) = (rgb[0] as i32, rgb[1] as i32, rgb[2] as i32);
                if r >= 95
                    && b <= 95
                    && g >= 22
                    && g <= r - 12
                    && r - b >= 36
                    && (r - g.min(b)) * 100 >= 35 * r
                {
                    count += 1;
                    sx += col;
                    sy += row;
                }
            }
        }
        if total < 64 || count < 8.max(total / 60) {
            return;
        }
        self.flags = 1;
        self.center_x = crop.left + sx as f64 / count as f64 / w * crop.width;
        self.center_y = crop.top + sy as f64 / count as f64 / h * crop.height;
        let area = (count * step * step) as f64 / (cw * ch) as f64;
        self.radius = (area / std::f64::consts::PI).sqrt() * self.region.width;
        self.confidence = (area * 6.5).clamp(0.05, 1.);
        let distance = |x: f64, y: f64| {
            ((x - self.center_x) / self.region.width)
                .hypot((y - self.center_y) / self.region.height)
        };
        let (x, y) = [0usize, 5, 9, 13, 17]
            .into_iter()
            .map(|i| self.joints[i])
            .fold((0., 0.), |(x, y), j| (x + j.x, y + j.y));
        self.palm_distance = distance(x * 0.2, y * 0.2);
        self.tip_distance = [4usize, 8, 12, 16]
            .into_iter()
            .map(|i| {
                let p = self.joints[i];
                distance(p.x, p.y)
            })
            .fold(f64::INFINITY, f64::min);
    }
}

#[cfg(test)]
mod hand_checks {
    use super::*;

    #[test]
    fn localized_hand_patch_prefers_nearest_player_and_higher_wrist() {
        let bytes = [7, 13, 21, 255].repeat(100 * 60);
        let image = Image {
            pixels: &bytes,
            w: 100,
            h: 60,
        };
        let crop = Region {
            left: 0.2,
            top: 0.1,
            width: 0.4,
            height: 0.6,
        };
        let mut player = Person {
            bounds: Region {
                left: 0.3,
                top: 0.2,
                width: 0.2,
                height: 0.4,
            },
            confidence: 0.7,
            ..Default::default()
        };
        let mut other = player;
        other.confidence = 0.99;
        other.bounds.left = 0.75;
        player.keypoints[9] = Joint {
            x: 0.35,
            y: 0.3,
            confidence: 0.9,
            z: 0.,
        };
        player.keypoints[10] = Joint {
            x: 0.59,
            y: 0.11,
            confidence: 0.7,
            z: 0.,
        };
        let mut patch = HandPatch::default();
        assert!(patch.prepare(image, crop, &[other, player]).unwrap());
        assert_eq!(patch.side, 2);
        assert!(patch.local.valid());
        assert!((patch.region.top - crop.top).abs() < 1e-9);
        assert!((patch.region.left + patch.region.width - crop.left - crop.width).abs() < 1e-9);
        assert_eq!((patch.image.image().w, patch.image.image().h), (40, 36));
        player.keypoints[10].confidence = 0.1;
        assert!(patch.prepare(image, crop, &[player]).unwrap());
        assert_eq!(patch.side, 1);
        player.keypoints[9].confidence = 0.1;
        assert!(!patch.prepare(image, crop, &[player]).unwrap());
    }
}
