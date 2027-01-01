use super::{
    Result,
    image::{Image, Thumbnail, iou},
    ort::Runner,
    workers::object_metrics::Counters,
};
use crate::{
    control::elapsed_ms,
    d3d12::qpc_now,
    engine::invalid,
    live_v3::{Detection, Region, Text},
};
use serde::Deserialize;
use std::{collections::VecDeque, sync::Arc};

#[derive(Clone, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Contract {
    model_id: String,
    #[serde(default)]
    metrics_id: u64,
    classes: Vec<String>,
    width: usize,
    height: usize,
    frames: usize,
    spacing_ms: f64,
    tolerance_ms: f64,
    scale: f64,
    mean: [f64; 3],
    deviation: [f64; 3],
    color: String,
    padding: usize,
    region: [f64; 4],
    layout: String,
    score_threshold: f64,
    iou_threshold: f64,
    maximum_objects: usize,
    suppress: bool,
    interval_ms: f64,
    maximum_skew_ms: f64,
    maximum_age_ms: f64,
    modes: Vec<u8>,
}
// Two game consumers and one independent choice for each script provider.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) struct Modes([u8; 34]);
impl Default for Modes {
    fn default() -> Self {
        Self([0; 34])
    }
}
impl Modes {
    pub fn parse(bytes: &[u8]) -> Option<Self> {
        if !(2..=34).contains(&bytes.len()) || bytes.iter().any(|&n| n > 2) {
            return None;
        }
        let mut modes = Self::default();
        modes.0[..bytes.len()].copy_from_slice(bytes);
        Some(modes)
    }
    pub fn mode(self, role: usize) -> u32 {
        u32::from(self.0.get(role).copied().unwrap_or_default())
    }
    pub fn first(self) -> Option<usize> {
        self.0.iter().position(|&v| v != 0)
    }
    pub fn active(self, movement: bool, signals: bool) -> bool {
        self.0[0] != 0
            || movement && self.0[1] != 0
            || signals && self.0[2..].iter().any(|&v| v != 0)
    }
}
#[derive(Clone, Copy, Default)]
pub(crate) struct Policy {
    pub id: Text<128>,
    pub modes: Modes,
    pub interval: f64,
    pub skew: f64,
    pub age: f64,
}
struct Sample {
    thumb: Thumbnail,
    stamp: [u8; 144],
    capture: i64,
}
impl Default for Sample {
    fn default() -> Self {
        Self {
            thumb: Thumbnail::default(),
            stamp: [0; 144],
            capture: 0,
        }
    }
}
fn fingerprint(src: Image<'_>) -> [u8; 144] {
    std::array::from_fn(|i| {
        let mut sum = 0;
        for j in 0..16 {
            let x = (((i % 16) as f64 + ((j % 4) as f64 + 0.5) / 4.) * src.w as f64 / 16.) as usize;
            let y = (((i / 16) as f64 + ((j / 4) as f64 + 0.5) / 4.) * src.h as f64 / 9.) as usize;
            let p = &src.pixels[(y * src.w + x) * 4..];
            sum += p[0] as u32 + 2 * p[1] as u32 + p[2] as u32;
        }
        (sum / 64) as u8
    })
}
fn cut(a: &[u8; 144], b: &[u8; 144]) -> bool {
    a.iter()
        .zip(b)
        .map(|(&x, &y)| x.abs_diff(y) as usize)
        .sum::<usize>()
        > 38 * 144
}
#[derive(Clone, Copy)]
struct Candidate {
    bounds: Region,
    score: f32,
    id: usize,
    index: usize,
}
// Hold at most eight predecessors, three queued frames, three in inference
// and the current thumbnail. No queued inference owns a full capture surface.
pub(super) struct Batch {
    items: [Option<Arc<Sample>>; 3],
    size: [usize; 2],
}
pub(super) struct Sampler {
    metrics: Arc<Counters>,
    region: Region,
    width: usize,
    height: usize,
    count: usize,
    spacing: f64,
    tolerance: f64,
    revision: (u64, i64),
    pool: [Arc<Sample>; 15],
    history: VecDeque<Arc<Sample>>,
}
impl Sampler {
    fn new(
        region: Region,
        width: usize,
        height: usize,
        count: usize,
        spacing: f64,
        tolerance: f64,
        metrics: Arc<Counters>,
    ) -> Self {
        Self {
            metrics,
            region,
            width,
            height,
            count,
            spacing,
            tolerance,
            revision: (0, 0),
            pool: std::array::from_fn(|_| Arc::default()),
            history: VecDeque::with_capacity(8),
        }
    }
    pub fn select(
        &mut self,
        src: Image<'_>,
        capture: i64,
        hz: i64,
        revision: (u64, i64),
    ) -> Result<Option<Batch>> {
        if self.revision != revision {
            self.history.clear();
            self.revision = revision;
        }
        if self.history.back().is_some_and(|s| s.capture >= capture) {
            self.metrics.out_of_order();
            return Ok(None);
        }
        let Some(slot) = self.pool.iter_mut().find(|v| Arc::strong_count(v) == 1) else {
            self.metrics.thumbnail_drop();
            return Ok(None);
        };
        let current = Arc::get_mut(slot).ok_or_else(|| invalid("detector sample lease"))?;
        let start = qpc_now();
        let size = src.fit(self.region, self.width, self.height);
        current.thumb.copy(src, self.region, size)?;
        self.metrics.copied(start, qpc_now());
        current.capture = capture;
        let mut frames = Batch {
            items: Default::default(),
            size,
        };
        if self.count == 1 {
            frames.items[0] = Some(slot.clone());
            return Ok(Some(frames));
        }
        current.stamp = fingerprint(current.thumb.image());
        if self
            .history
            .back()
            .is_some_and(|s| cut(&s.stamp, &current.stamp))
        {
            self.history.clear();
        }
        let mut before = capture;
        let mut complete = true;
        for back in 1..self.count {
            let mut nearest = None;
            let mut tolerance = self.tolerance;
            for old in &self.history {
                if old.capture >= before {
                    continue;
                }
                let off = (elapsed_ms(capture, old.capture, hz) - back as f64 * self.spacing).abs();
                if off <= tolerance {
                    nearest = Some(old);
                    tolerance = off;
                }
            }
            let Some(found) = nearest else {
                complete = false;
                break;
            };
            before = found.capture;
            frames.items[self.count - back - 1] = Some(found.clone());
        }
        // Selection must run before eviction, even when the batch has a gap.
        if self.history.len() == 8 {
            self.history.pop_front();
        }
        self.history.push_back(slot.clone());
        frames.items[self.count - 1] = Some(slot.clone());
        if !complete {
            self.metrics.history_gap();
        }
        Ok(complete.then_some(frames))
    }
}

pub(super) struct Objects {
    pub runner: Runner,
    pub cpu_backup: Option<super::fallback::Backup>,
    pub policy: Policy,
    contract: Contract,
    labels: Vec<Text<96>>,
    region: Region,
    shape: [i64; 4],
    levels: [[f32; 256]; 3],
    candidates: Vec<Candidate>,
}
impl Objects {
    pub fn new(mut runner: Runner, c: Contract) -> Result<Self> {
        let region = super::region(c.region)?;
        let n = c.classes.len();
        if !(1..=16).contains(&n)
            || !(32..=1024).contains(&c.width)
            || !(32..=1024).contains(&c.height)
            || c.width % 32 != 0
            || c.height % 32 != 0
            || !(1..=3).contains(&c.frames)
            || !(1e-6..=1.).contains(&c.scale)
            || c.padding > 255
            || !matches!(c.color.as_str(), "rgb" | "bgr")
            || !matches!(c.layout.as_str(), "corners" | "yolo")
            || !(0.01..=0.99).contains(&c.score_threshold)
            || !(0.05..=0.95).contains(&c.iou_threshold)
            || !(1..=64).contains(&c.maximum_objects)
            || !(8.0..=200.).contains(&c.interval_ms)
            || !(1.0..=100.).contains(&c.maximum_skew_ms)
            || !(20.0..=500.).contains(&c.maximum_age_ms)
            || Modes::parse(&c.modes).is_none()
            || c.model_id.is_empty()
            || c.frames > 1
                && (!(8.0..=100.).contains(&c.spacing_ms)
                    || !(1.0..=c.spacing_ms / 2.).contains(&c.tolerance_ms))
            || c.mean.iter().any(|v| v.abs() > 1000.)
            || c.deviation.iter().any(|&v| v <= 0. || v > 1000.)
        {
            return Err(invalid("object detector contract"));
        }
        let mut id = Text::default();
        id.put(&c.model_id)
            .map_err(|_| invalid("object model name"))?;
        let mut labels = Vec::with_capacity(n);
        for s in &c.classes {
            if s.is_empty()
                || labels
                    .iter()
                    .any(|x: &Text<96>| x.read().ok() == Some(s.as_str()))
            {
                return Err(invalid("class label"));
            }
            let mut label = Text::default();
            label.put(s).map_err(|_| invalid("class label"))?;
            labels.push(label);
        }
        let levels = std::array::from_fn(|k| {
            std::array::from_fn(|i| ((i as f64 * c.scale - c.mean[k]) / c.deviation[k]) as f32)
        });
        if levels.iter().flatten().any(|x| !x.is_finite()) {
            return Err(invalid("object normalization"));
        }
        let shape = [1, 3 * c.frames as i64, c.height as i64, c.width as i64];
        let first = &runner.node(0).shape;
        if runner.input_node.shape != shape
            || first.len() != 3
            || first[0] != 1
            || (if c.layout == "corners" {
                runner.output_count() != 2
                    || first[2] != 4
                    || runner.node(1).shape != [1, first[1], n as i64]
            } else {
                runner.output_count() != 1 || first[1] != 4 + n as i64
            })
        {
            return Err(invalid("detector dimensions"));
        }
        runner.prepare(&shape)?;
        let [w, h] = [c.width, c.height];
        let mut model = Self {
            runner,
            cpu_backup: None,
            policy: Policy {
                id,
                modes: Modes::parse(&c.modes).ok_or_else(|| invalid("detector modes"))?,
                interval: c.interval_ms,
                skew: c.maximum_skew_ms,
                age: c.maximum_age_ms,
            },
            contract: c,
            labels,
            region,
            shape,
            levels,
            candidates: Vec::with_capacity(256),
        };
        // A malformed output or provider failure belongs to candidate selection.
        // Only a model that completes the actual inference path may consume frames.
        let mut blank = Sample::default();
        blank.thumb.copy(
            Image {
                pixels: &vec![0; w * h * 4],
                w,
                h,
            },
            Region::FULL,
            [w, h],
        )?;
        let slot = Arc::new(blank);
        model.infer(
            &Batch {
                items: std::array::from_fn(|_| Some(slot.clone())),
                size: [w, h],
            },
            &mut Vec::new(),
        )?;
        Ok(model)
    }
    pub fn recover_cpu(&mut self) -> bool {
        let Some(asset) = self.cpu_backup.take() else {
            return false;
        };
        let Ok(model) = asset
            .open(&self.runner, false)
            .and_then(|runner| Self::new(runner, self.contract.clone()))
        else {
            return false;
        };
        *self = model;
        true
    }
    pub fn metrics_id(&self) -> u64 {
        self.contract.metrics_id
    }
    pub fn sampler(&self, metrics: Arc<Counters>) -> Sampler {
        let c = &self.contract;
        Sampler::new(
            self.region,
            c.width,
            c.height,
            c.frames,
            c.spacing_ms,
            c.tolerance_ms,
            metrics,
        )
    }
    pub fn infer(&mut self, frames: &Batch, output: &mut Vec<Detection>) -> Result<()> {
        let c = &self.contract;
        let [rw, rh] = frames.size;
        let input = self.runner.prepare(&self.shape)?;
        let plane = c.width * c.height;
        for (i, sample) in frames.items[..c.frames].iter().enumerate() {
            let image = sample
                .as_ref()
                .ok_or_else(|| invalid("detector history gap"))?
                .thumb
                .image();
            if image.w != rw || image.h != rh {
                return Err(invalid("detector history dimensions"));
            }
            for channel in 0..3 {
                let levels = &self.levels[channel];
                let k = if c.color == "rgb" {
                    2 - channel
                } else {
                    channel
                };
                let start = (i * 3 + channel) * plane;
                let dest = &mut input[start..start + plane];
                dest.fill(levels[c.padding]);
                for (row, from) in dest
                    .chunks_exact_mut(c.width)
                    .zip(image.pixels.chunks_exact(rw * 4))
                {
                    for (out, pixel) in row.iter_mut().zip(from.chunks_exact(4)) {
                        *out = levels[pixel[k] as usize];
                    }
                }
            }
        }
        self.runner.run()?;
        let values = self.runner.output(0)?.1;
        let scores = if c.layout == "corners" {
            Some(self.runner.output(1)?.1)
        } else {
            None
        };
        Decoder {
            labels: &self.labels,
            region: self.region,
            score_threshold: c.score_threshold,
            iou_threshold: c.iou_threshold,
            suppress: c.suppress,
            maximum_objects: c.maximum_objects,
        }
        .decode(frames.size, values, scores, &mut self.candidates, output)
    }
}

// Corners are row-major boxes plus separate class scores. YOLO packs
// center/size and class channels into a single channel-major tensor.
struct Decoder<'a> {
    labels: &'a [Text<96>],
    region: Region,
    score_threshold: f64,
    iou_threshold: f64,
    suppress: bool,
    maximum_objects: usize,
}
impl Decoder<'_> {
    fn decode(
        &self,
        [rw, rh]: [usize; 2],
        values: &[f32],
        scores: Option<&[f32]>,
        candidates: &mut Vec<Candidate>,
        output: &mut Vec<Detection>,
    ) -> Result<()> {
        candidates.clear();
        output.clear();
        let classes = self.labels.len();
        let channels = if scores.is_some() { 4 } else { 4 + classes };
        let n = values.len() / channels;
        if n > 131072
            || n * channels != values.len()
            || scores.is_some_and(|s| s.len() != n * classes)
        {
            return Err(invalid("detector output count"));
        }
        let (w, h) = (rw as f64, rh as f64);
        for i in 0..n {
            let (mut score, mut id) = (f32::NEG_INFINITY, 0);
            for k in 0..classes {
                let x = if let Some(s) = scores {
                    s[i * classes + k]
                } else {
                    values[(4 + k) * n + i]
                };
                if x.is_nan() {
                    score = x;
                    break;
                }
                if x > score {
                    score = x;
                    id = k;
                }
            }
            if !score.is_finite() || (score as f64) < self.score_threshold {
                continue;
            }
            let [l, t, r, b] = if scores.is_some() {
                [
                    values[4 * i],
                    values[4 * i + 1],
                    values[4 * i + 2],
                    values[4 * i + 3],
                ]
            } else {
                let (x, y, d, e) = (
                    values[i],
                    values[n + i],
                    values[2 * n + i] * 0.5,
                    values[3 * n + i] * 0.5,
                );
                [x - d, y - e, x + d, y + e]
            }
            .map(f64::from);
            if !(l + t + r + b).is_finite()
                || !(0.0..=w).contains(&((l + r) * 0.5))
                || !(0.0..=h).contains(&((t + b) * 0.5))
            {
                continue;
            }
            let (l, t, r, b) = (
                (l / w).clamp(0., 1.),
                (t / h).clamp(0., 1.),
                (r / w).clamp(0., 1.),
                (b / h).clamp(0., 1.),
            );
            if r <= l || b <= t {
                continue;
            }
            let crop = self.region;
            let bounds = Region {
                left: crop.left + l * crop.width,
                top: crop.top + t * crop.height,
                width: (r - l) * crop.width,
                height: (b - t) * crop.height,
            };
            candidates.push(Candidate {
                bounds,
                score,
                id,
                index: i,
            });
        }
        candidates.sort_unstable_by(|a, b| b.score.total_cmp(&a.score).then(a.index.cmp(&b.index)));
        for v in candidates.iter() {
            if self.suppress
                && output.iter().any(|d| {
                    d.class_id == v.id as i32 && iou(d.bounds, v.bounds, 1e-12) > self.iou_threshold
                })
            {
                continue;
            }
            output.push(Detection {
                bounds: v.bounds,
                confidence: v.score.min(1.) as f64,
                class_id: v.id as i32,
                label: self.labels[v.id],
            });
            if output.len() == self.maximum_objects {
                break;
            }
        }
        Ok(())
    }
}
#[cfg(test)]
mod checks {
    use super::*;

    fn labels() -> [Text<96>; 2] {
        ["ball", "rim"].map(|name| {
            let mut text = Text::default();
            text.put(name).unwrap();
            text
        })
    }
    fn decoder(labels: &[Text<96>]) -> Decoder<'_> {
        Decoder {
            labels,
            region: Region::FULL,
            score_threshold: 0.5,
            iou_threshold: 0.5,
            maximum_objects: 64,
            suppress: true,
        }
    }

    #[test]
    fn corners_and_yolo_restore_the_same_grid_cells_as_the_managed_detector() {
        // ObjectDetectorChecks.CheckGrid uses a 1280 x 720 image fitted to
        // 64 x 36 content. Each 8-pixel cell spans 160 source pixels.
        let names = labels();
        let model = decoder(&names);
        let corners = [16., 8., 24., 16., 48., 16., 56., 24.];
        let scores = [1., 0.125, 0.25, 0.875];
        let yolo = [20., 52., 12., 20., 8., 8., 8., 8., 1., 0.25, 0.125, 0.875];
        let (mut scratch, mut out) = (vec![], vec![]);
        for (boxes, confidence) in [
            (corners.as_slice(), Some(scores.as_slice())),
            (yolo.as_slice(), None),
        ] {
            model
                .decode([64, 36], boxes, confidence, &mut scratch, &mut out)
                .unwrap();
            assert_eq!(out.len(), 2);
            for (i, (left, top, label)) in [(0.25, 160., "ball"), (0.75, 320., "rim")]
                .into_iter()
                .enumerate()
            {
                assert_eq!(out[i].class_id, i as i32);
                assert_eq!(out[i].label.read().unwrap(), label);
                let b = out[i].bounds;
                assert_eq!(b.left, left);
                assert!((b.top - top / 720.).abs() < 1e-12);
                assert_eq!(b.width, 0.125);
                assert!((b.height - 160. / 720.).abs() < 1e-12);
            }
            assert_eq!(out[0].confidence, 1.);
            assert_eq!(out[1].confidence, 0.875);
        }
        model
            .decode([64, 36], &[0.; 12], None, &mut scratch, &mut out)
            .unwrap();
        assert!(out.is_empty() && scratch.is_empty());
    }

    #[test]
    fn padding_and_invalid_candidates_are_discarded_before_clipping_to_a_crop() {
        let names = labels();
        let mut model = decoder(&names);
        model.region = Region {
            left: 0.25,
            top: 0.125,
            width: 0.5,
            height: 0.75,
        };
        let boxes = [
            [300., 500., 320., 520.], // centered in bottom padding
            [-6., 350., 4., 370.],    // centered left of the picture
            [620., 0., 662., 20.],    // centered in right padding
            [f32::NAN, 0., 10., 10.],
            [20., 30., 10., 40.],
            [0., 5., 10., 5.],
            [-10., 350., 20., 370.], // center exactly on the bottom edge
        ];
        let mut out = vec![];
        model
            .decode(
                [640, 360],
                boxes.as_flattened(),
                Some(&[1.; 14]),
                &mut vec![],
                &mut out,
            )
            .unwrap();
        assert_eq!(out.len(), 1);
        let b = out[0].bounds;
        assert_eq!(b.left, 0.25);
        assert_eq!(b.width, 10. / 640.);
        assert!((b.top + b.height - 0.875).abs() < 1e-12);
        assert!((b.height - 7.5 / 360.).abs() < 1e-12);
    }

    #[test]
    fn score_threshold_class_ties_and_strict_per_class_suppression_precede_the_limit() {
        let names = labels();
        let mut model = decoder(&names);
        let boxes = [
            [0., 0., 32., 16.],
            [0., 0., 16., 16.], // same class, IoU exactly equal to threshold
            [0., 0., 32., 16.], // lower-scoring duplicate of the first
            [0., 0., 32., 16.], // different class, same location
            [40., 0., 48., 16.],
            [48., 0., 56., 16.],
            [56., 0., 64., 16.],
        ];
        let scores = [
            [1.25, 0.],
            [0.5, 0.5], // inclusive threshold, first class wins
            [0.875, 0.],
            [0., 0.75],
            [0.499, 0.25],
            [0.75, f32::NAN],
            [f32::INFINITY, 0.5],
        ];
        let (mut scratch, mut out) = (vec![], vec![]);
        let mut decode = |m: &Decoder<'_>, out: &mut Vec<Detection>| {
            m.decode(
                [64, 32],
                boxes.as_flattened(),
                Some(scores.as_flattened()),
                &mut scratch,
                out,
            )
            .unwrap()
        };
        decode(&model, &mut out);
        assert_eq!(out.len(), 3);
        assert_eq!((out[0].class_id, out[0].confidence), (0, 1.));
        assert_eq!((out[1].class_id, out[1].confidence), (1, 0.75));
        assert_eq!((out[2].class_id, out[2].confidence), (0, 0.5));
        model.maximum_objects = 2;
        decode(&model, &mut out);
        assert_eq!(out.len(), 2);
        assert_eq!(out[1].class_id, 1);
        model.suppress = false;
        decode(&model, &mut out);
        assert_eq!(out[1].confidence, 0.875);
    }

    #[test]
    fn tiny_boxes_use_the_detector_union_floor_and_incomplete_tensors_are_rejected() {
        let names = labels();
        let model = decoder(&names);
        let (mut scratch, mut out) = (vec![], vec![]);
        // Area is between the object and body overlap denominator floors.
        let tiny = [0., 0., 0.0002, 0.0002].repeat(2);
        model
            .decode([64, 32], &tiny, Some(&[1.; 4]), &mut scratch, &mut out)
            .unwrap();
        assert_eq!(out.len(), 1);
        for (values, scores) in [
            (&tiny[..7], Some(&[1., 0.][..])),
            (&tiny[..4], Some(&[1.][..])),
            (&tiny[..7], None),
        ] {
            assert!(
                model
                    .decode([64, 32], values, scores, &mut scratch, &mut out)
                    .is_err()
            );
            assert!(scratch.is_empty() && out.is_empty());
        }
    }

    #[test]
    #[ignore = "Opt-in fixed YOLO decode workload, no model or camera"]
    fn measure_yolo_postprocessing() {
        use std::hint::black_box;
        const N: usize = 8400;
        let names = labels();
        let model = decoder(&names);
        let mut values = vec![0.; 6 * N];
        for i in (0..N).step_by(100) {
            let cell = i / 100;
            values[i] = (20 + cell % 10 * 60) as f32;
            values[N + i] = (20 + cell / 10 * 34) as f32;
            values[2 * N + i] = 14.;
            values[3 * N + i] = 16.;
            values[(4 + cell % 2) * N + i] = 0.5 + (cell % 4) as f32 / 8.;
        }
        let (mut scratch, mut out) = (Vec::with_capacity(256), Vec::with_capacity(64));
        super::super::pose::measure_decode("yolo boxes=8400 classes=2", || {
            model
                .decode([640, 360], black_box(&values), None, &mut scratch, &mut out)
                .unwrap();
            black_box(out.as_slice());
        });
        assert_eq!(out.len(), 64);
    }

    #[test]
    fn selection_keeps_eighth_predecessor_while_an_inference_is_slow() {
        let mut sampler = Sampler::new(Region::FULL, 32, 32, 3, 40., 2., Arc::default());
        let pixels = [0; 32 * 32 * 4];
        let src = Image {
            pixels: &pixels,
            w: 32,
            h: 32,
        };
        for i in 0..8 {
            assert!(
                sampler
                    .select(src, 1000 + 10 * i, 1000, (1, 0))
                    .unwrap()
                    .is_none()
            );
        }
        let held = sampler.select(src, 1080, 1000, (1, 0)).unwrap().unwrap();
        for i in 9..32 {
            assert!(
                sampler
                    .select(src, 1000 + 10 * i, 1000, (1, 0))
                    .unwrap()
                    .is_some()
            );
        }
        assert_eq!(held.items.map(|s| s.unwrap().capture), [1000, 1040, 1080]);
        assert!(sampler.select(src, 1320, 1000, (2, 0)).unwrap().is_none());
    }
    #[test]
    fn midpoint_cannot_supply_two_distinct_frames() {
        let metrics = Arc::new(Counters::default());
        let mut sampler = Sampler::new(Region::FULL, 32, 32, 3, 40., 20., metrics.clone());
        let src = Image {
            pixels: &[0; 32 * 32 * 4],
            w: 32,
            h: 32,
        };
        assert!(sampler.select(src, 1000, 1000, (1, 0)).unwrap().is_none());
        assert!(sampler.select(src, 1060, 1000, (1, 0)).unwrap().is_none());
        // A duplicate is not a third history gap.
        assert!(sampler.select(src, 1060, 1000, (1, 0)).unwrap().is_none());
        let s = metrics.snapshot(1000);
        assert_eq!((s.history_gaps, s.out_of_order), (2, 1));
    }
    #[test]
    fn scene_threshold_is_strict() {
        assert!(!cut(&[0; 144], &[38; 144]));
        assert!(cut(&[0; 144], &[39; 144]));
    }
}
