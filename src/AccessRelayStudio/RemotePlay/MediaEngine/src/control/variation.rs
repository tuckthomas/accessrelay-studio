//! One sampled motion per attempt. Setup owns the optional templates. Live ticks
//! read by index and never allocate, deserialize or request randomness from the OS.
use super::{
    elapsed_ms,
    scheduler::{Config, curve, inverse},
};
use serde::Deserialize;
use std::f64::consts::PI;

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Point {
    t: f64,
    x: f64,
    y: f64,
}
#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Template {
    id: String,
    duration_ms: f64,
    end_hold_ms: f64,
    samples: Vec<Point>,
}
impl Template {
    fn valid(&self) -> bool {
        let s = &self.samples;
        !self.id.trim().is_empty()
            && self.id.encode_utf16().count() <= 64
            && !self.id.chars().any(char::is_control)
            && (12.0..=400.).contains(&self.duration_ms)
            && (0.0..=300.).contains(&self.end_hold_ms)
            && (4..=128).contains(&s.len())
            && s[0].t == 0.
            && s[0].y <= 0.25
            && s.last().is_some_and(|p| p.t == 1. && p.y >= 0.85)
            && s.windows(2).all(|p| p[0].t <= p[1].t)
            && s.iter().all(|p| {
                (0.0..=1.).contains(&p.t) && (0.0..=1.).contains(&p.y) && (-1.0..=1.).contains(&p.x)
            })
    }
    fn eval(&self, t: f64) -> (f64, f64) {
        let s = &self.samples;
        if t <= 0. {
            return (s[0].x, s[0].y);
        }
        if t >= 1. {
            return (s[s.len() - 1].x, 1.);
        }
        for pair in s.windows(2) {
            let (a, b) = (pair[0], pair[1]);
            if b.t >= t {
                let u = if b.t - a.t > 1e-9 {
                    (t - a.t) / (b.t - a.t)
                } else {
                    1.
                };
                return (a.x + (b.x - a.x) * u, a.y + (b.y - a.y) * u);
            }
        }
        (s[s.len() - 1].x, 1.)
    }
    fn invert(&self, y: f64) -> f64 {
        if self.samples[0].y >= y {
            return 0.;
        }
        for pair in self.samples.windows(2) {
            let (a, b) = (pair[0], pair[1]);
            if b.y >= y {
                let u = if b.y - a.y > 1e-9 {
                    (y - a.y) / (b.y - a.y)
                } else {
                    1.
                };
                return (a.t + (b.t - a.t) * u).clamp(0., 1.);
            }
        }
        1.
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
pub(crate) struct Variation {
    enabled: bool,
    distribution: u32,
    timing_jitter_ms: f64,
    tempo_jitter_ms: f64,
    fat_tail_probability: f64,
    axis_drift_min: f64,
    axis_drift_max: f64,
    micro_tremor: f64,
    contextual_drift: f64,
    control_point_jitter: f64,
    end_hold_min_ms: f64,
    end_hold_max_ms: f64,
    prefer_recorded_templates: bool,
    recorded_templates: Option<Vec<Template>>,
}
impl Variation {
    fn valid(&self) -> bool {
        self.enabled
            && self.distribution <= 1
            && (0.0..=15.).contains(&self.timing_jitter_ms)
            && (0.0..=15.).contains(&self.tempo_jitter_ms)
            && (0.0..=0.25).contains(&self.fat_tail_probability)
            && (0.0..=0.20).contains(&self.axis_drift_min)
            && (self.axis_drift_min..=0.20).contains(&self.axis_drift_max)
            && (0.0..=0.05).contains(&self.micro_tremor)
            && (0.0..=1.).contains(&self.contextual_drift)
            && (0.0..=0.35).contains(&self.control_point_jitter)
            && (0.0..=250.).contains(&self.end_hold_min_ms)
            && (self.end_hold_min_ms..=300.).contains(&self.end_hold_max_ms)
            && (self.end_hold_max_ms == 0. || self.end_hold_max_ms >= 2.)
            && self
                .recorded_templates
                .as_ref()
                .is_none_or(|v| v.len() <= 32 && v.iter().all(Template::valid))
    }
    fn templates(&self) -> &[Template] {
        self.recorded_templates.as_deref().unwrap_or_default()
    }
}
struct Random(u64);
impl Random {
    fn unit(&mut self) -> f64 {
        // SplitMix64. Repeatable replay inputs and a separate non-secret session seed for live play.
        self.0 = self.0.wrapping_add(0x9e3779b97f4a7c15);
        let mut z = self.0;
        z = (z ^ (z >> 30)).wrapping_mul(0xbf58476d1ce4e5b9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94d049bb133111eb);
        ((z ^ (z >> 31)) >> 11) as f64 / 9007199254740992.
    }
    fn normal(&mut self) -> f64 {
        ((-2. * self.unit().max(1e-12).ln()).sqrt() * (2. * PI * self.unit()).cos()).clamp(-4., 4.)
    }
}
#[derive(Clone, Copy, Default, Debug)]
pub struct Applied {
    pub timing: f64,
    pub tempo: f64,
    pub drift: f64,
    pub load: f64,
    pub outlier: bool,
    pub end_ms: f64,
    pub anchor: f64,
}
pub(crate) struct Motion {
    spec: Option<Variation>,
    rng: Random,
    trend: f64,
    prev: Option<usize>,
    template: Option<usize>,
    sampled: bool,
    bezier: Option<[f64; 4]>,
    start: f64,
    end: f64,
    skew: f64,
    tremor: [f64; 2],
    last: i64,
    entry: f64,
    pub ramp: f64,
    pub decay: f64,
    next_ramp: f64,
    pub applied: Applied,
}
fn floor(fps: f64) -> f64 {
    if fps.is_finite() && fps > 0. {
        (2000. / fps.clamp(15., 60.)).ceil() + 2.
    } else {
        0.
    }
}
fn axis(x: f64) -> i16 {
    (x * 32767.).round_ties_even() as i16
}
fn bezier([x1, y1, x2, y2]: [f64; 4], t: f64) -> f64 {
    if t <= 0. || t >= 1. {
        return t.clamp(0., 1.);
    }
    let value = |u: f64, a: f64, b: f64| {
        let v = 1. - u;
        3. * v * v * u * a + 3. * v * u * u * b + u * u * u
    };
    let (mut lo, mut hi) = (0., 1.);
    for _ in 0..24 {
        let mid = (lo + hi) * 0.5;
        if value(mid, x1, x2) < t {
            lo = mid;
        } else {
            hi = mid;
        }
    }
    value((lo + hi) * 0.5, y1, y2)
}
impl Motion {
    pub fn fixed() -> Self {
        Self {
            spec: None,
            rng: Random(0),
            trend: 0.,
            prev: None,
            template: None,
            sampled: false,
            bezier: None,
            start: 0.,
            end: 0.,
            skew: 0.5,
            tremor: [0.; 2],
            last: 0,
            entry: 0.,
            ramp: 20.,
            decay: 24.,
            next_ramp: 20.,
            applied: Applied::default(),
        }
    }
    pub unsafe fn read(cfg: &Config, source: *const u8, size: usize, seed: u64) -> Option<Self> {
        let mut value = Self::fixed();
        if cfg.trigger_flags & 8 == 0 {
            return (size == 0).then_some(value);
        }
        if source.is_null() || !(1..=1_048_576).contains(&size) {
            return None;
        }
        let spec: Variation =
            serde_json::from_slice(unsafe { std::slice::from_raw_parts(source, size) }).ok()?;
        if !spec.valid() {
            return None;
        }
        value.spec = Some(spec);
        value.rng = Random(seed);
        Some(value)
    }
    pub fn enabled(&self) -> bool {
        self.spec.is_some()
    }
    pub fn begin(&mut self, cfg: Config) {
        self.sampled = false;
        self.template = None;
        self.bezier = None;
        self.applied = Applied {
            end_ms: cfg.end_ms,
            anchor: inverse(cfg.curve, cfg.anchor),
            ..Default::default()
        };
        self.ramp = self.next_ramp;
        self.decay = 24.;
        self.start = 0.;
        self.end = 0.;
        self.skew = 0.5;
        self.last = 0;
        self.tremor = [0.; 2];
        self.entry = if let Some(v) = self.spec.as_ref().filter(|v| v.axis_drift_max > 0.) {
            (if self.rng.unit() < 0.5 { -1. } else { 1. }) * (v.axis_drift_max * 0.35).min(0.025)
        } else {
            0.
        };
    }
    pub fn sample(&mut self, cfg: Config, load: f64, fps: f64) -> Applied {
        if self.sampled {
            return self.applied;
        }
        self.sampled = true;
        let a = &mut self.applied;
        a.load = load.clamp(0., 1.);
        a.end_ms = cfg.end_ms.max(floor(fps));
        let Some(v) = self.spec.as_ref() else {
            return *a;
        };
        let uniform = v.distribution == 1;
        let scale = 1. + 0.40 * v.contextual_drift * a.load;
        let rng = &mut self.rng;
        self.trend = (0.82 * self.trend + 0.35 * rng.normal()).clamp(-1.5, 1.5);
        let cap = |x: f64| (2.5 * x).max(x + 4.).min(30.);
        let mut z = 0.;
        let b = v.timing_jitter_ms;
        if b > 0. {
            if uniform {
                z = rng.unit() * 2. - 1.;
                a.timing = z * b;
            } else {
                z = rng.normal();
                let tail = v.fat_tail_probability > 0. && rng.unit() < v.fat_tail_probability;
                let bias = (if tail { 0.35 } else { 0. })
                    + v.contextual_drift * (self.trend * 0.28 + a.load * 0.35);
                a.timing = ((z * scale * if tail { 1.85 } else { 1. } + bias) * b * 0.5)
                    .clamp(-cap(b), cap(b));
                a.outlier = a.timing.abs() > b * 1.15;
            }
        }
        let tempo = v.tempo_jitter_ms;
        if tempo > 0. {
            if uniform {
                a.tempo = (rng.unit() * 2. - 1.) * tempo;
            } else {
                let rho = 0.45 * v.contextual_drift;
                let zt = rho * z + (1. - rho * rho).sqrt() * rng.normal();
                a.tempo = (zt * tempo * 0.5 * scale).clamp(-cap(tempo), cap(tempo));
            }
        }
        if v.axis_drift_max > 0. {
            let span = v.axis_drift_max - v.axis_drift_min;
            let mag = v.axis_drift_min
                + span
                    * if uniform {
                        rng.unit()
                    } else {
                        (0.5 + 0.22 * rng.normal()).clamp(0., 1.)
                    };
            let sign = if rng.unit() < 0.5 { -1. } else { 1. };
            a.drift = sign * mag;
            self.skew = 0.35 + rng.unit() * 0.30;
            self.start = if self.entry != 0. {
                self.entry
            } else {
                sign * (mag * 0.35).min(0.025)
            };
            self.end = sign * mag * (0.15 + rng.unit() * 0.25);
        }
        if cfg.curve != 0 {
            let (x1, x2) = match cfg.curve {
                1 => (0.33, 0.67),
                2 => (0.65, 0.35),
                4 => (0.45, 0.55),
                _ => (0.42, 0.22),
            };
            let j = v.control_point_jitter;
            if j > 0. {
                let shift = rng.normal() * 0.45 * j;
                self.bezier = Some([
                    (x1 + shift + rng.normal() * 0.35 * j).clamp(0.08, 0.85),
                    (rng.normal().abs() * 0.28 * j).min(0.35),
                    (x2 + shift + rng.normal() * 0.35 * j).clamp(0.1, 0.92),
                    (1. - rng.normal().abs() * 0.28 * j).max(0.65),
                ]);
            } else if cfg.curve == 3 && v.micro_tremor > 0. {
                self.bezier = Some([
                    (x1 + (rng.unit() * 2. - 1.) * 0.05).clamp(0.12, 0.8),
                    0.,
                    (x2 + (rng.unit() * 2. - 1.) * 0.05).clamp(0.1, 0.85),
                    1.,
                ]);
            }
        }
        let list = v.templates();
        if v.prefer_recorded_templates && !list.is_empty() {
            let n = list.len();
            let mut idx = (rng.unit() * n as f64) as usize;
            if n > 1 && Some(idx) == self.prev {
                idx = (idx + 1 + (rng.unit() * (n - 1) as f64) as usize) % n;
            }
            self.template = Some(idx);
            self.prev = Some(idx);
            a.anchor = list[idx].invert(cfg.anchor);
        } else if let Some(b) = self.bezier
            && cfg.anchor > 0.
            && cfg.anchor < 1.
        {
            let (mut lo, mut hi) = (0., 1.);
            for _ in 0..28 {
                let m = (lo + hi) * 0.5;
                if bezier(b, m) < cfg.anchor {
                    lo = m;
                } else {
                    hi = m;
                }
            }
            a.anchor = (lo + hi) * 0.5;
        }
        if v.end_hold_max_ms > v.end_hold_min_ms {
            let low = v.end_hold_min_ms.max(floor(fps));
            let u = if uniform {
                rng.unit()
            } else {
                (0.30 * (0.55 * rng.normal()).exp()).min(1.)
            };
            a.end_ms = low + u * (v.end_hold_max_ms.max(low) - low);
        } else if let Some(t) = self
            .template
            .map(|idx| &list[idx])
            .filter(|t| t.end_hold_ms >= 15.)
        {
            let min = 15.0_f64.max(floor(fps));
            a.end_ms = (t.end_hold_ms * (1. + rng.normal() * 0.12)).clamp(min, min.max(200.));
        }
        self.decay = (24. + rng.normal() * 2.5).clamp(16., 32.);
        self.next_ramp = (20. + rng.normal() * 2.).clamp(14., 28.);
        *a
    }
    fn advance(&mut self, now: i64, hz: i64) -> [f64; 2] {
        let amp = self.spec.as_ref().map_or(0., |v| v.micro_tremor);
        if amp == 0. {
            return [0.; 2];
        }
        let dt = if self.last > 0 {
            elapsed_ms(now, self.last, hz).clamp(0.5, 12.)
        } else {
            2.
        };
        self.last = now;
        let phi = (-dt / 10.).exp();
        let sigma = (1. - phi * phi).sqrt();
        for v in &mut self.tremor {
            *v = (phi * *v + sigma * self.rng.normal() * 0.48).clamp(-1.25, 1.25);
        }
        self.tremor.map(|x| x * amp)
    }
    pub fn down(&mut self, cfg: Config, now: i64, u: f64) -> (i16, i16) {
        let u = u.clamp(0., 1.);
        let [x, y] = if u > 0. && u < 1. {
            self.advance(now, cfg.frequency)
        } else {
            [0.; 2]
        };
        let wave = 0.5 * (PI * u).sin();
        let phase = (curve(cfg.curve.max(1), u) + y * wave).clamp(0., 1.);
        (
            axis(self.entry * phase + x * wave),
            (f64::from(i16::MIN) * phase).round_ties_even() as i16,
        )
    }
    pub fn returning(&mut self, hz: i64, now: i64, x: i16, u: f64, decay: f64) -> i16 {
        let tremor = self.advance(now, hz)[0];
        ((x as f64 + 32767. * tremor * 0.4 * (PI * u).sin()) * decay).round_ties_even() as i16
    }
    pub fn stick(&mut self, cfg: Config, now: i64, u: f64) -> (i16, f64) {
        let u = u.clamp(0., 1.);
        if let Some(idx) = self.template {
            let (x, y) = self.spec.as_ref().unwrap().templates()[idx].eval(u);
            return (axis(x), y);
        }
        let [tx, ty] = self.advance(now, cfg.frequency);
        let mut phase = self
            .bezier
            .map_or_else(|| curve(cfg.curve, u), |b| bezier(b, u));
        if u > 0. && u < 1. {
            phase = (phase + ty * (PI * u).sin()).clamp(0., 1.);
        }
        let x = if u >= 1. {
            self.end + tx * 0.5
        } else {
            let s = u.max(1e-6).powf(0.5_f64.ln() / self.skew.ln());
            self.start * (1. - u) + self.end * u + self.applied.drift * (PI * s).sin() + tx
        };
        (axis(x), phase)
    }
}

#[cfg(test)]
mod checks {
    use super::*;

    #[test]
    fn fixed_curves_reach_the_scheduled_anchor_and_both_endpoints() {
        for curve in 0..=4 {
            for anchor in [0., 0.125, 0.5, 0.875, 1.] {
                let cfg = Config {
                    kind: 1,
                    curve,
                    anchor,
                    ..Default::default()
                };
                let mut motion = Motion::fixed();
                motion.begin(cfg);
                let scheduled = motion.sample(cfg, 0., 60.).anchor;
                assert_eq!(motion.down(cfg, 1, 0.), (0, 0));
                assert_eq!(motion.down(cfg, 2, 1.), (0, i16::MIN));
                assert_eq!(motion.stick(cfg, 3, 0.), (0, 0.));
                let (x, phase) = motion.stick(cfg, 4, scheduled);
                assert_eq!(x, 0);
                assert!((phase - anchor).abs() < 1e-6, "{curve} at {anchor}");
                assert_eq!(motion.stick(cfg, 5, 1.), (0, 1.));
            }
        }
    }

    #[test]
    fn first_crossing_wins_even_on_a_physical_reversal() {
        let t = Template {
            id: "1".into(),
            duration_ms: 68.,
            end_hold_ms: 90.,
            samples: vec![
                Point {
                    t: 0.,
                    x: 0.,
                    y: 0.,
                },
                Point {
                    t: 0.25,
                    x: 0.1,
                    y: 0.75,
                },
                Point {
                    t: 0.75,
                    x: 0.,
                    y: 0.25,
                },
                Point {
                    t: 1.,
                    x: 0.,
                    y: 1.,
                },
            ],
        };
        assert!(t.valid());
        assert_eq!(t.invert(0.375), 0.125);
        assert_eq!(t.eval(0.125), (0.05, 0.375));
    }
    #[test]
    fn hold_floor_is_fixed_per_attempt() {
        let cfg = Config {
            end_ms: 0.,
            ..Default::default()
        };
        let mut motion = Motion::fixed();
        motion.begin(cfg);
        assert_eq!(motion.sample(cfg, 0., 30.).end_ms, 69.);
        assert_eq!(motion.sample(cfg, 1., 60.).end_ms, 69.);
        motion.begin(cfg);
        assert_eq!(motion.sample(cfg, 0., 60.).end_ms, 36.);
    }
}
