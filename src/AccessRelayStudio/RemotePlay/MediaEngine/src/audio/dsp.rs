//! Reusable 48 kHz mono signal queue, presets, gain and soft clipping.
use super::{
    SAMPLE_RATE,
    capture::{BATCH, sanitize},
    effects::{Config, Effects},
    pitch::Pitch,
};
use std::{collections::VecDeque, f64::consts::TAU};

pub(super) const CLEAN_MS: usize = 60;
pub(super) const REFERENCE_MS: usize = 900;
pub(super) const SAMPLES_MS: usize = SAMPLE_RATE / 1000;

#[derive(Clone, Copy, PartialEq, Default, serde::Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Settings {
    pub preset: u8,
    pub pitch_semitones: f32,
    pub gain_db: f32,
    pub muted: bool,
    pub effects: Config,
}
impl Settings {
    pub fn valid(&self) -> bool {
        self.preset <= 4
            && (-12.0..=12.0).contains(&self.pitch_semitones)
            && (-18.0..=12.0).contains(&self.gain_db)
            && self.effects.valid()
    }
    fn bypass(&self) -> bool {
        self.muted || self.effects.bypass || self.effects.mix == 0.
    }
    fn semitones(&self) -> f32 {
        if self.bypass() {
            return 0.;
        }
        (self.pitch_semitones
            + match self.preset {
                2 => 2.5,
                3 => -4.,
                _ => 0.,
            })
        .clamp(-12., 12.)
    }
}

pub(super) fn db(value: f32) -> f32 {
    10_f32.powf(value / 20.)
}

#[derive(Default, Clone, Copy)]
pub(super) struct Filter {
    b: [f64; 3],
    a: [f64; 2],
    x1: f64,
    x2: f64,
    y1: f64,
    y2: f64,
}
impl Filter {
    fn new(b: [f64; 3], a: [f64; 3]) -> Self {
        Self {
            b: b.map(|v| v / a[0]),
            a: [a[1] / a[0], a[2] / a[0]],
            ..Self::default()
        }
    }
    pub fn apply(&mut self, x: f32) -> f32 {
        let x = x as f64;
        let y = self.b[0] * x + self.b[1] * self.x1 + self.b[2] * self.x2
            - self.a[0] * self.y1
            - self.a[1] * self.y2;
        self.x2 = self.x1;
        self.x1 = x;
        self.y2 = self.y1;
        self.y1 = if y.abs() < 1e-26 { 0. } else { y };
        self.y1 as f32
    }
    fn terms(hz: f32, q: f64) -> (f64, f64) {
        let (s, c) = (TAU * hz as f64 / SAMPLE_RATE as f64).sin_cos();
        (c, s / (2. * q))
    }
    pub fn high(hz: f32) -> Self {
        let (c, v) = Self::terms(hz, 0.707);
        Self::new(
            [(1. + c) / 2., -1. - c, (1. + c) / 2.],
            [1. + v, -2. * c, 1. - v],
        )
    }
    fn low(hz: f32) -> Self {
        let (c, v) = Self::terms(hz, 0.707);
        Self::new(
            [(1. - c) / 2., 1. - c, (1. - c) / 2.],
            [1. + v, -2. * c, 1. - v],
        )
    }
    pub fn notch(hz: f32) -> Self {
        let (c, v) = Self::terms(hz, 12.);
        Self::new([1., -2. * c, 1.], [1. + v, -2. * c, 1. - v])
    }
    pub fn peak(hz: f32, q: f64, gain: f32) -> Self {
        let (c, v) = Self::terms(hz, q);
        let a = 10_f64.powf(gain as f64 / 40.);
        Self::new(
            [1. + v * a, -2. * c, 1. - v * a],
            [1. + v / a, -2. * c, 1. - v / a],
        )
    }
    pub fn update(&mut self, filter: Self) {
        self.b = filter.b;
        self.a = filter.a;
    }
    pub fn shelf(hz: f32, slope: f64, gain: f32, high: bool) -> Self {
        let (c, s) = Self::terms(hz, 0.5);
        let a = 10_f64.powf(gain as f64 / 40.);
        let z = s * (a * ((a + 1. / a) * (1. / slope - 1.) + 2.)).sqrt();
        let p = a + 1.;
        let m = a - 1.;
        if high {
            Self::new(
                [
                    a * (p + m * c + z),
                    -2. * a * (m + p * c),
                    a * (p + m * c - z),
                ],
                [p - m * c + z, 2. * (m - p * c), p - m * c - z],
            )
        } else {
            Self::new(
                [
                    a * (p - m * c + z),
                    2. * a * (m - p * c),
                    a * (p - m * c - z),
                ],
                [p + m * c + z, -2. * (m + p * c), p + m * c - z],
            )
        }
    }
}

fn preset(n: u8) -> [Option<Filter>; 3] {
    let high = |hz| Some(Filter::high(hz));
    let treble = |hz, gain| Some(Filter::shelf(hz, 0.75, gain, true));
    let bass = |hz| Some(Filter::shelf(hz, 0.75, 3., false));
    match n {
        1 => [high(65.), bass(280.), treble(4100., -3.)],
        2 => [high(100.), treble(2600., 3.), None],
        3 => [high(55.), bass(230.), treble(4600., -2.)],
        4 => [high(300.), Some(Filter::low(3200.)), None],
        _ => [None; 3],
    }
}

fn limit(value: f32) -> f32 {
    if !value.is_finite() {
        return 0.;
    }
    let excess = value.abs() - 0.85;
    if excess <= 0. {
        value
    } else {
        (0.85 + 0.13 * excess / (0.13 + excess)).copysign(value)
    }
}

pub(super) struct Signal {
    queue: VecDeque<f32>,
    capacity: usize,
    prime: usize,
    primed: bool,
    pub input_peak: f32,
    pub output_peak: f32,
    pub dropped: u64,
    pub underflows: u64,
    pub settings: Settings,
    filters: [Option<Filter>; 3],
    pitch: Pitch,
    effects: Effects,
    gain: f32,
    target: f32,
}
impl Signal {
    pub fn new(settings: Settings, reference: bool, prime_ms: usize) -> Self {
        let target = db(settings.gain_db);
        let mut signal = Self {
            queue: VecDeque::with_capacity(REFERENCE_MS * SAMPLES_MS),
            capacity: 0,
            prime: 0,
            primed: false,
            input_peak: 0.,
            output_peak: 0.,
            dropped: 0,
            underflows: 0,
            settings,
            filters: [None; 3],
            pitch: Default::default(),
            effects: Effects::new(),
            gain: target,
            target,
        };
        signal.clear(reference, prime_ms);
        signal
    }
    /// Used at mute, profile handoff and capture-discontinuity barriers.
    pub fn clear(&mut self, reference: bool, prime_ms: usize) {
        self.capacity = if reference { REFERENCE_MS } else { CLEAN_MS } * SAMPLES_MS;
        self.prime = prime_ms.min(REFERENCE_MS) * SAMPLES_MS;
        self.queue.clear();
        self.primed = false;
        self.input_peak = 0.;
        self.output_peak = 0.;
        self.filters = preset(self.settings.preset);
        self.pitch.reset();
        self.effects.reset();
        if !self.settings.bypass() {
            self.effects.configure(&self.settings.effects);
        }
    }
    pub fn set(&mut self, settings: Settings) {
        if self.settings == settings {
            return;
        }
        let old = self.settings;
        self.settings = settings;
        self.target = db(settings.gain_db);
        if old.preset != settings.preset || old.bypass() != settings.bypass() {
            self.filters = preset(settings.preset);
        }
        if settings.semitones() == 0. {
            self.pitch.reset();
        }
        if settings.bypass() {
            self.effects.reset();
        } else if settings.effects != old.effects || old.bypass() {
            self.effects.configure(&settings.effects);
        }
    }
    pub fn buffered(&self) -> usize {
        self.queue.len()
    }
    pub fn write(&mut self, input: &[f32]) {
        let trim = input.len().saturating_sub(self.capacity);
        let input = &input[trim..];
        let excess = (self.queue.len() + input.len()).saturating_sub(self.capacity);
        if excess > 0 {
            self.queue.drain(..excess);
        }
        self.dropped += (trim + excess) as u64;
        let mut peak = 0_f32;
        for &sample in input {
            let value = sanitize(sample);
            peak = peak.max(value.abs());
            self.queue
                .push_back(if self.settings.muted { 0. } else { value });
        }
        self.input_peak = peak.max(self.input_peak * 0.84);
    }
    pub fn read(&mut self, out: &mut [f32], full: bool) -> bool {
        if out.len() > BATCH || out.is_empty() {
            return false;
        }
        let need = out.len();
        if full && self.buffered() < need {
            return false;
        }
        if !self.primed {
            self.primed = self.buffered() >= self.capacity.min(self.prime.max(need));
        }
        let count = if self.primed {
            self.buffered().min(need)
        } else {
            0
        };
        if full && count == 0 {
            return false;
        }
        for x in &mut out[..count] {
            *x = self.queue.pop_front().unwrap_or_default();
        }
        out[count..].fill(0.);
        if count < need {
            if self.primed {
                self.underflows += 1;
            }
            self.primed = false;
            let fade = count.min(32);
            for (i, x) in out[count - fade..count].iter_mut().enumerate() {
                *x *= (fade - i - 1) as f32 / fade as f32;
            }
        }
        self.process(out);
        true
    }
    fn process(&mut self, out: &mut [f32]) {
        let config = &self.settings;
        if config.muted {
            self.output_peak = 0.;
            out.fill(0.);
            self.gain = self.target;
            return;
        }
        if !config.bypass() {
            self.effects.prepare(out, &config.effects);
            let shift = config.semitones();
            if shift != 0. {
                self.pitch.process(out, (shift / 12.).exp2());
            }
            for filter in self.filters.iter_mut().flatten() {
                for x in out.iter_mut() {
                    *x = filter.apply(*x);
                }
            }
            self.effects.process(out, &config.effects, shift);
        }
        let mut peak = 0_f32;
        for x in out {
            self.gain += (self.target - self.gain) * 0.003;
            *x = limit(*x * self.gain);
            peak = peak.max(x.abs());
        }
        self.output_peak = peak.max(self.output_peak * 0.84);
    }
}
