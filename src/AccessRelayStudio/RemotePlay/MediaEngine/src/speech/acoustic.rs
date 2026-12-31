//! Local 16 kHz command endpointing and version 1 personal spectral templates.
//! Features match Studio's saved templates, including its 15-frame DTW band.
use serde::{Deserialize, Serialize};
use std::{collections::VecDeque, f64::consts::TAU};
pub const FRAME: usize = 320;
const BANDS: usize = 20;
const MAX: usize = 75;
type Band = [f32; BANDS];

#[derive(Deserialize, Serialize, Clone)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Template {
    version: u32,
    duration_ms: usize,
    frames: Vec<Band>,
}
impl Template {
    pub fn valid(&self) -> bool {
        self.version == 1
            && (3..=MAX).contains(&self.frames.len())
            && self.duration_ms == 20 * self.frames.len()
            && self.frames.iter().all(|f| {
                f.iter().all(|v| (0.0..=1.001).contains(v))
                    && (f.iter().map(|v| v * v).sum::<f32>() - 1.).abs() <= 0.02
            })
    }
    pub fn similarity(&self, other: &Self) -> f64 {
        let n = self.frames.len();
        let m = other.frames.len();
        if n * 10 > m * 18 || m * 10 > n * 18 {
            return 0.;
        }
        let mut previous = [f64::INFINITY; MAX + 1];
        let mut current = previous;
        previous[0] = 0.;
        for i in 1..=n {
            current.fill(f64::INFINITY);
            for j in i.saturating_sub(15).max(1)..=(i + 15).min(m) {
                let dot = self.frames[i - 1]
                    .iter()
                    .zip(&other.frames[j - 1])
                    .map(|(x, y)| f64::from(x * y))
                    .sum::<f64>();
                current[j] =
                    1. - dot.clamp(0., 1.) + previous[j - 1].min(previous[j]).min(current[j - 1]);
            }
            std::mem::swap(&mut previous, &mut current);
        }
        (1. - previous[m] / n.max(m) as f64 - 0.1 * (n as f64 / m as f64).ln().abs()).clamp(0., 1.)
    }
}
pub(crate) struct Analyzer {
    basis: Vec<[(f64, f64); FRAME]>,
    pub template: Template,
}
impl Analyzer {
    pub fn new() -> Self {
        let basis = (0..BANDS)
            .map(|band| {
                let frequency = 120. * (7600_f64 / 120.).powf(band as f64 / (BANDS - 1) as f64);
                std::array::from_fn(|index| {
                    let window = 0.5 - 0.5 * (TAU * index as f64 / 319.).cos();
                    let (sin, cos) = (TAU * frequency * index as f64 / 16000.).sin_cos();
                    (window * cos, window * sin)
                })
            })
            .collect();
        Self {
            basis,
            template: Template {
                version: 1,
                duration_ms: 0,
                frames: Vec::with_capacity(MAX),
            },
        }
    }
    pub fn extract(&mut self, pcm: &[i16]) -> &Template {
        debug_assert!((3 * FRAME..=MAX * FRAME).contains(&pcm.len()) && pcm.len() % FRAME == 0);
        self.template.frames.clear();
        self.template.duration_ms = pcm.len() / FRAME * 20;
        for samples in pcm.chunks_exact(FRAME) {
            let mut energy = 0.;
            let mut values = Band::default();
            for (value, filter) in values.iter_mut().zip(&self.basis) {
                let (mut re, mut im) = (0., 0.);
                for (&sample, &(cos, sin)) in samples.iter().zip(filter) {
                    let x = f64::from(sample) / 32768.;
                    re += x * cos;
                    im += x * sin;
                }
                *value = (1. + (re * re + im * im).sqrt()).ln() as f32;
                energy += f64::from(*value * *value);
            }
            if energy < 1e-12 {
                values[0] = 1.;
                energy = 1.;
            }
            let norm = energy.sqrt() as f32;
            for x in &mut values {
                *x /= norm;
            }
            self.template.frames.push(values);
        }
        &self.template
    }
}
pub(crate) struct Frame {
    pub samples: [i16; FRAME],
    pub at: i64,
}
pub(crate) struct Utterance<'a> {
    pub pcm: &'a [i16],
    pub onset: i64,
    pub end: i64,
}
pub(crate) struct Segmenter {
    threshold: f64,
    pre: VecDeque<Frame>,
    pcm: Vec<i16>,
    silent: usize,
    last: usize,
    discard: bool,
    onset: i64,
    end: i64,
}
impl Segmenter {
    pub fn new(rms: f64) -> Self {
        Self {
            threshold: rms,
            pre: VecDeque::with_capacity(2),
            pcm: Vec::with_capacity((MAX + 6) * FRAME),
            silent: 0,
            last: 0,
            discard: false,
            onset: 0,
            end: 0,
        }
    }
    pub fn push(&mut self, frame: Frame) -> Option<Utterance<'_>> {
        let square = frame
            .samples
            .iter()
            .map(|v| f64::from(*v).powi(2))
            .sum::<f64>();
        let voiced = (square / FRAME as f64).sqrt() / 32768. >= self.threshold;
        self.silent = if voiced { 0 } else { (self.silent + 1).min(6) };
        if self.discard {
            if self.silent >= 6 {
                self.discard = false;
                self.pre.clear();
            }
            return None;
        }
        if self.last == 0 {
            if !voiced {
                if self.pre.len() == 2 {
                    self.pre.pop_front();
                }
                self.pre.push_back(frame);
                return None;
            }
            self.pcm.clear();
            self.onset = self.pre.front().map_or(frame.at, |p| p.at);
            for p in self.pre.drain(..) {
                self.pcm.extend_from_slice(&p.samples);
            }
        }
        self.pcm.extend_from_slice(&frame.samples);
        if voiced {
            self.last = self.pcm.len() / FRAME;
            self.end = frame.at;
        }
        if self.last > MAX {
            self.last = 0;
            self.discard = true;
            return None;
        }
        if self.silent < 6 {
            return None;
        }
        let count = std::mem::take(&mut self.last);
        (count >= 3).then(|| Utterance {
            pcm: &self.pcm[..count * FRAME],
            onset: self.onset,
            end: self.end,
        })
    }
}
