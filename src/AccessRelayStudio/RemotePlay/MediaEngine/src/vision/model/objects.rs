use super::{
    Result,
    image::{Image, Thumbnail, iou},
    ort::Runner,
};
use crate::{
    control::elapsed_ms,
    engine::invalid,
    live_v3::{Detection, Region, Text},
};
use serde::Deserialize;
use std::collections::VecDeque;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Contract {
    model_id: String,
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
pub(super) struct Objects {
    pub runner: Runner,
    pub policy: Policy,
    contract: Contract,
    labels: Vec<Text<96>>,
    region: Region,
    shape: [i64; 4],
    levels: [[f32; 256]; 3],
    history: VecDeque<Sample>,
    spare: Sample,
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
        Ok(Self {
            runner,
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
            history: VecDeque::with_capacity(8),
            spare: Sample::default(),
            candidates: Vec::with_capacity(256),
        })
    }
    pub fn reset(&mut self) {
        self.history.clear();
    }
    pub fn observe(
        &mut self,
        src: Image<'_>,
        capture: i64,
        hz: i64,
        output: &mut Vec<Detection>,
    ) -> Result<bool> {
        let c = &self.contract;
        let [rw, rh] = src.fit(self.region, c.width, c.height);
        if self.history.back().is_some_and(|s| s.capture >= capture) {
            return Ok(false);
        }
        let mut current = if self.history.len() >= 8 {
            self.history.pop_front().unwrap()
        } else {
            std::mem::take(&mut self.spare)
        };
        current.thumb.copy(src, self.region, [rw, rh])?;
        current.capture = capture;
        if c.frames > 1 {
            current.stamp = fingerprint(current.thumb.image());
            if self
                .history
                .back()
                .is_some_and(|s| cut(&s.stamp, &current.stamp))
            {
                self.history.clear();
            }
        }
        self.history.push_back(current);
        let last = self.history.len() - 1;
        let mut indices = [last; 3];
        for back in 1..c.frames {
            let mut nearest = None;
            let mut tolerance = c.tolerance_ms;
            for (i, old) in self
                .history
                .iter()
                .take(indices[c.frames - back])
                .enumerate()
            {
                let off = (elapsed_ms(capture, old.capture, hz) - back as f64 * c.spacing_ms).abs();
                if off <= tolerance {
                    nearest = Some(i);
                    tolerance = off;
                }
            }
            let Some(index) = nearest else {
                return Ok(false);
            };
            indices[c.frames - back - 1] = index;
        }
        let input = self.runner.prepare(&self.shape)?;
        let plane = c.width * c.height;
        for (i, &idx) in indices[..c.frames].iter().enumerate() {
            let image = self.history[idx].thumb.image();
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
        if c.frames == 1 {
            self.spare = self.history.pop_back().unwrap();
        }
        self.runner.run()?;
        let values = self.runner.output(0)?.1;
        let classes = self.labels.len();
        let scores = if c.layout == "corners" {
            Some(self.runner.output(1)?.1)
        } else {
            None
        };
        let n = if scores.is_some() {
            values.len() / 4
        } else {
            values.len() / (4 + classes)
        };
        if n > 131072 || scores.is_some_and(|s| s.len() != n * classes) {
            return Err(invalid("detector output count"));
        }
        let (w, h) = (rw as f64, rh as f64);
        self.candidates.clear();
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
            if !score.is_finite() || (score as f64) < c.score_threshold {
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
            self.candidates.push(Candidate {
                bounds,
                score,
                id,
                index: i,
            });
        }
        self.candidates
            .sort_unstable_by(|a, b| b.score.total_cmp(&a.score).then(a.index.cmp(&b.index)));
        output.clear();
        for v in &self.candidates {
            if c.suppress
                && output
                    .iter()
                    .any(|d| d.class_id == v.id as i32 && iou(d.bounds, v.bounds) > c.iou_threshold)
            {
                continue;
            }
            output.push(Detection {
                bounds: v.bounds,
                confidence: v.score.min(1.) as f64,
                class_id: v.id as i32,
                label: self.labels[v.id],
            });
            if output.len() == c.maximum_objects {
                break;
            }
        }
        Ok(true)
    }
}
#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn scene_threshold_is_strict() {
        assert!(!cut(&[0; 144], &[38; 144]));
        assert!(cut(&[0; 144], &[39; 144]));
    }
}
