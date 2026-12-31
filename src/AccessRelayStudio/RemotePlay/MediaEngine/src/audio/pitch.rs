//! Reusable real-signal short-time Fourier transforms. All windows, twiddles,
//! spectrum and overlap buffers are allocated once per processing stream.
use super::SAMPLE_RATE;
use std::f32::consts::TAU;

pub(super) const WINDOW: usize = 2048;
pub(super) const SPECTRAL: usize = 1024;
const HOP: usize = 256;

#[derive(Default, Clone, Copy)]
struct Complex {
    re: f32,
    im: f32,
}
impl Complex {
    fn conj(self) -> Self {
        Self {
            re: self.re,
            im: -self.im,
        }
    }
    fn scale(self, x: f32) -> Self {
        Self {
            re: self.re * x,
            im: self.im * x,
        }
    }
    fn mul(self, b: Self) -> Self {
        Self {
            re: self.re * b.re - self.im * b.im,
            im: self.im * b.re + self.re * b.im,
        }
    }
    fn power(self) -> f32 {
        self.re * self.re + self.im * self.im
    }
}
struct Fft {
    reversed: Vec<usize>,
    twiddle: Vec<Complex>,
}
impl Fft {
    fn new(n: usize) -> Self {
        let bits = usize::BITS - n.ilog2();
        let reversed = (0..n).map(|i| i.reverse_bits() >> bits).collect();
        let twiddle = (0..n / 2)
            .map(|i| {
                let (im, re) = (-TAU * i as f32 / n as f32).sin_cos();
                Complex { re, im }
            })
            .collect();
        Self { reversed, twiddle }
    }
    fn transform(&self, data: &mut [Complex], forward: bool) {
        let n = data.len();
        for (i, &j) in self.reversed.iter().enumerate() {
            if i < j {
                data.swap(i, j);
            }
        }
        let mut size = 2;
        while size <= n {
            let stride = n / size;
            for group in data.chunks_exact_mut(size) {
                let (left, right) = group.split_at_mut(size / 2);
                for (i, (a, b)) in left.iter_mut().zip(right).enumerate() {
                    let w = self.twiddle[i * stride];
                    let t = b.mul(if forward { w } else { w.conj() });
                    *b = Complex {
                        re: a.re - t.re,
                        im: a.im - t.im,
                    };
                    a.re += t.re;
                    a.im += t.im;
                }
            }
            size *= 2;
        }
        if forward {
            let scale = 1. / n as f32;
            for x in data {
                *x = x.scale(scale);
            }
        }
    }
}

struct Bank {
    fft: Fft,
    window: Vec<f32>,
    input: Vec<f32>,
    output: [f32; HOP],
    overlap: Vec<f32>,
    spectrum: Vec<Complex>,
    cursor: usize,
    active: bool,
}
impl Bank {
    fn new(n: usize) -> Self {
        Self {
            fft: Fft::new(n),
            window: (0..n)
                .map(|i| 0.5 - 0.5 * (TAU * i as f32 / n as f32).cos())
                .collect(),
            input: vec![0.; n],
            output: [0.; HOP],
            overlap: vec![0.; n],
            spectrum: vec![Complex::default(); n],
            cursor: 0,
            active: false,
        }
    }
    fn reset(&mut self) -> bool {
        if !self.active {
            return false;
        }
        self.input.fill(0.);
        self.output.fill(0.);
        self.overlap.fill(0.);
        self.cursor = 0;
        self.active = false;
        true
    }
    fn step(&mut self, sample: &mut f32) -> bool {
        self.active = true;
        let n = self.input.len();
        self.input[n - HOP + self.cursor] = *sample;
        *sample = self.output[self.cursor];
        self.cursor += 1;
        if self.cursor < HOP {
            return false;
        }
        self.cursor = 0;
        for ((bin, x), w) in self.spectrum.iter_mut().zip(&self.input).zip(&self.window) {
            *bin = Complex { re: x * w, im: 0. };
        }
        self.fft.transform(&mut self.spectrum, true);
        true
    }
    fn finish(&mut self) {
        let n = self.input.len();
        self.spectrum[0].im = 0.;
        self.spectrum[n / 2].im = 0.;
        for i in 1..n / 2 {
            self.spectrum[n - i] = self.spectrum[i].conj();
        }
        self.fft.transform(&mut self.spectrum, false);
        // Sum of squared periodic Hann windows is 3/8 times the overlap factor.
        let scale = 8. * HOP as f32 / (3. * n as f32);
        for ((out, bin), w) in self
            .overlap
            .iter_mut()
            .zip(&self.spectrum)
            .zip(&self.window)
        {
            *out += bin.re * w * scale;
        }
        self.output.copy_from_slice(&self.overlap[..HOP]);
        self.overlap.copy_within(HOP.., 0);
        self.overlap[n - HOP..].fill(0.);
        self.input.copy_within(HOP.., 0);
    }
}

fn wrap(angle: f32) -> f32 {
    angle - TAU * (angle / TAU).round()
}
pub(super) struct Pitch {
    bank: Bank,
    previous: Vec<f32>,
    phase: Vec<f32>,
    magnitude: Vec<f32>,
    advance: Vec<f32>,
}
impl Default for Pitch {
    fn default() -> Self {
        let n = WINDOW / 2 + 1;
        Self {
            bank: Bank::new(WINDOW),
            previous: vec![0.; n],
            phase: vec![0.; n],
            magnitude: vec![0.; n],
            advance: vec![0.; n],
        }
    }
}
impl Pitch {
    pub fn reset(&mut self) {
        if self.bank.reset() {
            self.previous.fill(0.);
            self.phase.fill(0.);
        }
    }
    pub fn process(&mut self, samples: &mut [f32], ratio: f32) {
        const STEP: f32 = TAU * HOP as f32 / WINDOW as f32;
        for sample in samples {
            if !self.bank.step(sample) {
                continue;
            }
            self.magnitude.fill(0.);
            self.advance.fill(0.);
            for i in 0..=WINDOW / 2 {
                let bin = self.bank.spectrum[i];
                let phi = bin.im.atan2(bin.re);
                let base = i as f32 * STEP;
                let delta = wrap(phi - self.previous[i] - base);
                self.previous[i] = phi;
                let k = (i as f32 * ratio) as usize;
                if k <= WINDOW / 2 {
                    let weight = bin.power().sqrt();
                    self.magnitude[k] += weight;
                    self.advance[k] += weight * ((base + delta) * ratio - k as f32 * STEP);
                }
            }
            for k in 0..=WINDOW / 2 {
                let mag = self.magnitude[k];
                let residual = if mag > 1e-16 {
                    self.advance[k] / mag
                } else {
                    0.
                };
                let base = (k % (WINDOW / HOP)) as f32 * STEP;
                self.phase[k] = wrap(self.phase[k] + base + residual);
                let (im, re) = self.phase[k].sin_cos();
                self.bank.spectrum[k] = Complex {
                    re: re * mag,
                    im: im * mag,
                };
            }
            self.bank.finish();
        }
    }
}

/// Decimated voiced autocorrelation. Mirrored history keeps each lag
/// comparison contiguous instead of wrapping every sample in the inner loop.
pub(super) struct Prosody {
    history: Vec<f64>,
    correlation: [f64; 203],
    shifter: Pitch,
    head: usize,
    filled: usize,
    decimate: u8,
    centre: Option<f64>,
    correction: f64,
}
impl Default for Prosody {
    fn default() -> Self {
        Self {
            history: vec![0.; 1024],
            correlation: [0.; 203],
            shifter: Pitch::default(),
            head: 0,
            filled: 0,
            decimate: 0,
            centre: None,
            correction: 0.,
        }
    }
}
impl Prosody {
    pub fn reset(&mut self) {
        self.head = 0;
        self.filled = 0;
        self.decimate = 0;
        self.centre = None;
        self.correction = 0.;
        self.shifter.reset();
    }
    pub fn process(&mut self, samples: &mut [f32], amount: f32) -> f32 {
        for &sample in samples.iter() {
            self.decimate += 1;
            if self.decimate < 4 {
                continue;
            }
            self.decimate = 0;
            self.history[self.head] = sample as f64;
            self.history[self.head + 512] = sample as f64;
            self.head = (self.head + 1) % 512;
            self.filled = (self.filled + 1).min(512);
        }
        let mut target = 0.;
        let count = samples.len() as f64;
        if self.filled == 512 {
            let h = &self.history[self.head..self.head + 512];
            let left = h[..310].iter().map(|x| x * x).sum::<f64>();
            for lag in 23..=201 {
                let mut cross = 0.;
                let mut right = 0.;
                for (&a, &b) in h[..310].iter().zip(&h[lag..lag + 310]) {
                    cross += a * b;
                    right += b * b;
                }
                self.correlation[lag] = if left > 1e-6 && right > 1e-6 {
                    cross / (left * right).sqrt()
                } else {
                    0.
                };
            }
            for lag in 24..=200 {
                let [a, b, c] = [
                    self.correlation[lag - 1],
                    self.correlation[lag],
                    self.correlation[lag + 1],
                ];
                if b < 0.8 || b < a || b < c {
                    continue;
                }
                let curvature = a - 2. * b + c;
                let offset = if curvature.abs() < 1e-8 {
                    0.
                } else {
                    0.5 * (a - c) / curvature
                };
                let pitch = (12000. / (lag as f64 + offset.clamp(-0.5, 0.5))).log2();
                let centre = self.centre.get_or_insert(pitch);
                *centre += (pitch - *centre) * (count / 96_000.).min(0.04);
                target = ((*centre - pitch) * 12. * amount as f64).clamp(-12., 12.);
                break;
            }
        }
        self.correction += (target - self.correction) * (1. - 0.75_f64.powf(count / 480.));
        self.shifter
            .process(samples, (self.correction as f32 / 12.).exp2());
        self.correction as f32
    }
}

const BINS: usize = SPECTRAL / 2 + 1;
pub(super) struct Spectral {
    bank: Bank,
    envelope: Vec<Complex>,
    floor: Vec<f32>,
    power: Vec<f32>,
    suppression: Vec<f32>,
    previous: Vec<Complex>,
    correlation: Vec<Complex>,
    log_prefix: Vec<f64>,
    noise_frames: usize,
}
impl Default for Spectral {
    fn default() -> Self {
        Self {
            bank: Bank::new(SPECTRAL),
            envelope: vec![Complex::default(); SPECTRAL],
            floor: vec![0.; BINS],
            power: vec![0.; BINS],
            suppression: vec![0.; BINS],
            previous: vec![Complex::default(); BINS],
            correlation: vec![Complex::default(); BINS],
            log_prefix: vec![0.; BINS + 1],
            noise_frames: 0,
        }
    }
}
impl Spectral {
    pub fn reset(&mut self) {
        if self.bank.reset() {
            self.reset_noise();
        }
    }
    fn reset_noise(&mut self) {
        if self.noise_frames == 0 {
            return;
        }
        self.noise_frames = 0;
        self.floor.fill(0.);
        self.power.fill(0.);
        self.suppression.fill(0.);
        self.previous.fill(Complex::default());
        self.correlation.fill(Complex::default());
    }
    pub fn process(&mut self, samples: &mut [f32], shift: f32, reduction: f32) {
        let ratio = (shift / 12.).exp2();
        for sample in samples {
            if !self.bank.step(sample) {
                continue;
            }
            if reduction > 0. {
                self.estimate_noise();
            } else {
                self.reset_noise();
            }
            if shift != 0. {
                for (dst, src) in self.envelope.iter_mut().zip(&self.bank.spectrum) {
                    *dst = Complex {
                        re: src.power().sqrt().max(1e-8).ln(),
                        im: 0.,
                    };
                }
                // Cepstral liftering leaves the broad vocal-tract envelope.
                self.bank.fft.transform(&mut self.envelope, false);
                self.envelope[24..=SPECTRAL - 24].fill(Complex::default());
                self.bank.fft.transform(&mut self.envelope, true);
            }
            for i in 0..BINS {
                let mut gain = 1.;
                if shift != 0. {
                    let source = (i as f32 / ratio).min((BINS - 1) as f32);
                    let k = source as usize;
                    let a = self.envelope[k].re;
                    let b = self.envelope[(k + 1).min(BINS - 1)].re;
                    let target = a + (b - a) * (source - k as f32);
                    gain = (target - self.envelope[i].re).clamp(-2., 2.).exp();
                }
                if reduction > 0. {
                    gain *= (-2.073 * reduction * self.suppression[i]).exp();
                }
                self.bank.spectrum[i] = self.bank.spectrum[i].scale(gain);
            }
            self.bank.finish();
        }
    }
    fn estimate_noise(&mut self) {
        const START: usize = SAMPLE_RATE / (HOP * 10);
        self.noise_frames = (self.noise_frames + 1).min(START);
        for i in 0..BINS {
            let bin = self.bank.spectrum[i];
            let last = std::mem::replace(&mut self.previous[i], bin);
            let power = (bin.power() + last.power()) * 0.5;
            self.power[i] += (power - self.power[i]) * 0.1;
            let product = bin.mul(last.conj());
            let cross = &mut self.correlation[i];
            cross.re += (product.re - cross.re) * 0.1;
            cross.im += (product.im - cross.im) * 0.1;
            self.log_prefix[i + 1] = self.log_prefix[i] + self.power[i].max(1e-16).ln() as f64;
        }
        for i in 0..BINS {
            let start = i.saturating_sub(7);
            let end = (i + 8).min(BINS);
            let mean =
                ((self.log_prefix[end] - self.log_prefix[start]) / (end - start) as f64) as f32;
            let candidate = self.power[i].min(mean.exp());
            let floor = &mut self.floor[i];
            if self.noise_frames < START {
                *floor += (candidate - *floor) * 0.08;
            } else if *floor < 1e-14 {
                *floor = candidate;
            } else {
                *floor += (candidate - *floor).min(*floor * 2.)
                    * if candidate < *floor { 0.12 } else { 0.012 };
            }
            let power = self.power[i].max(1e-16);
            let coherence = self.correlation[i].power().sqrt() / power;
            let mut target =
                (1.55 * *floor / power).clamp(0., 1.) * ((0.98 - coherence) * 7.).clamp(0., 1.);
            target *= target.sqrt();
            let suppression = &mut self.suppression[i];
            *suppression += (target - *suppression) * if target < *suppression { 0.8 } else { 0.2 };
        }
    }
}
