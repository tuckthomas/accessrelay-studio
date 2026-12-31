//! VoiceEffectsProcessor at the original 48 kHz rate. Parameter changes
//! update filter coefficients and reuse the existing spectral/delay storage.
use super::{
    SAMPLE_RATE as RATE,
    capture::BATCH,
    dsp::{Filter, db},
    pitch::{Pitch, Prosody, SPECTRAL, Spectral, WINDOW},
};
use std::f64::consts::{PI, TAU};

#[derive(Clone, Copy, PartialEq, serde::Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Config {
    pub bypass: bool,
    pub mix: f32,
    pub formant_semitones: f32,
    pub formant_strength: f32,
    pub pre_eq_db: [f32; 10],
    pub post_eq_db: [f32; 10],
    pub bypass_pre_eq: bool,
    pub bypass_post_eq: bool,
    pub low_cut_hz: f32,
    pub hum_hz: i32,
    pub gate_threshold_db: f32,
    pub compressor_threshold_db: f32,
    pub compressor_ratio: f32,
    pub de_esser: f32,
    pub noise_reduction: f32,
    pub robot: f32,
    pub robot_hz: f32,
    pub distortion: f32,
    pub drive: f32,
    pub bit_depth: i32,
    pub downsample_hz: i32,
    pub chorus: f32,
    pub chorus_hz: f32,
    pub phaser: f32,
    pub vibrato: f32,
    pub tremolo: f32,
    pub tremolo_hz: f32,
    pub gapper: f32,
    pub gapper_hz: f32,
    pub growl: f32,
    pub nasal: f32,
    pub breathy: f32,
    pub underwater: f32,
    pub monotone: f32,
    pub hypertone: f32,
    pub diode: f32,
    pub octave_up: bool,
    pub animal: f32,
    pub animal_delay_ms: f32,
    pub harmony: f32,
    pub harmony_semitones: f32,
    pub detune: f32,
    pub echo: f32,
    pub echo_ms: f32,
    pub echo_feedback: f32,
    pub reverb: f32,
    pub reverb_size: f32,
}

impl Default for Config {
    fn default() -> Self {
        Self {
            bypass: false,
            mix: 1.,
            formant_semitones: 0.,
            formant_strength: 1.,
            pre_eq_db: [0.; 10],
            post_eq_db: [0.; 10],
            bypass_pre_eq: false,
            bypass_post_eq: false,
            low_cut_hz: 0.,
            hum_hz: 0,
            gate_threshold_db: -80.,
            compressor_threshold_db: 0.,
            compressor_ratio: 3.,
            de_esser: 0.,
            noise_reduction: 0.,
            robot: 0.,
            robot_hz: 80.,
            distortion: 0.,
            drive: 4.,
            bit_depth: 16,
            downsample_hz: 48000,
            chorus: 0.,
            chorus_hz: 1.2,
            phaser: 0.,
            vibrato: 0.,
            tremolo: 0.,
            tremolo_hz: 5.,
            gapper: 0.,
            gapper_hz: 8.,
            growl: 0.,
            nasal: 0.,
            breathy: 0.,
            underwater: 0.,
            monotone: 0.,
            hypertone: 0.,
            diode: 0.,
            octave_up: false,
            animal: 0.,
            animal_delay_ms: 300.,
            harmony: 0.,
            harmony_semitones: 7.,
            detune: 0.,
            echo: 0.,
            echo_ms: 220.,
            echo_feedback: 0.3,
            reverb: 0.,
            reverb_size: 0.5,
        }
    }
}

impl Config {
    pub fn valid(&self) -> bool {
        let x = self;
        let unit = [
            x.mix,
            x.formant_strength,
            x.de_esser,
            x.noise_reduction,
            x.robot,
            x.distortion,
            x.chorus,
            x.phaser,
            x.vibrato,
            x.tremolo,
            x.gapper,
            x.growl,
            x.nasal,
            x.breathy,
            x.underwater,
            x.monotone,
            x.hypertone,
            x.diode,
            x.animal,
            x.harmony,
            x.detune,
            x.echo,
            x.reverb,
            x.reverb_size,
        ];
        unit.iter().all(|v| (0.0..=1.0).contains(v))
            && x.pre_eq_db
                .iter()
                .chain(&x.post_eq_db)
                .all(|v| (-20.0..=20.0).contains(v))
            && (-12.0..=12.0).contains(&x.formant_semitones)
            && (x.low_cut_hz == 0. || (20.0..=400.0).contains(&x.low_cut_hz))
            && matches!(x.hum_hz, 0 | 50 | 60)
            && (-80.0..=-10.0).contains(&x.gate_threshold_db)
            && (-48.0..=0.0).contains(&x.compressor_threshold_db)
            && (1.0..=12.0).contains(&x.compressor_ratio)
            && (20.0..=400.0).contains(&x.robot_hz)
            && (1.0..=20.0).contains(&x.drive)
            && (4..=16).contains(&x.bit_depth)
            && (2000..=48000).contains(&x.downsample_hz)
            && (0.1..=5.0).contains(&x.chorus_hz)
            && (0.1..=20.0).contains(&x.tremolo_hz)
            && (0.5..=30.0).contains(&x.gapper_hz)
            && (x.monotone == 0. || x.hypertone == 0.)
            && (50.0..=1500.0).contains(&x.animal_delay_ms)
            && (-12.0..=12.0).contains(&x.harmony_semitones)
            && (30.0..=1000.0).contains(&x.echo_ms)
            && (0.0..=0.85).contains(&x.echo_feedback)
    }
}

#[derive(Default)]
struct Eq {
    stages: [Option<Filter>; 10],
    gains: [f32; 10],
}
impl Eq {
    fn update(&mut self, gains: [f32; 10]) {
        const HZ: [f32; 10] = [
            31., 62., 125., 250., 500., 1000., 2000., 4000., 8000., 16000.,
        ];
        for (i, &value) in gains.iter().enumerate() {
            if value == self.gains[i] {
                continue;
            }
            self.gains[i] = value;
            if value == 0. {
                self.stages[i] = None;
                continue;
            }
            let filter = Filter::peak(HZ[i], 1.4, value);
            if let Some(old) = self.stages[i].as_mut() {
                old.update(filter);
            } else {
                self.stages[i] = Some(filter);
            }
        }
    }
    fn apply(&mut self, samples: &mut [f32]) {
        for filter in self.stages.iter_mut().flatten() {
            for x in samples.iter_mut() {
                *x = filter.apply(*x);
            }
        }
    }
}

struct Delay {
    data: Vec<f32>,
    pos: usize,
    empty: bool,
}
impl Delay {
    fn new(n: usize) -> Self {
        Self {
            data: vec![0.; n],
            pos: 0,
            empty: true,
        }
    }
    fn write(&mut self, value: f32) {
        self.data[self.pos] = value;
        self.pos += 1;
        if self.pos == self.data.len() {
            self.pos = 0;
        }
        self.empty = false;
    }
    fn oldest(&self) -> f32 {
        self.data[self.pos]
    }
    fn read(&self, distance: f32) -> f32 {
        let n = self.data.len();
        let delay = distance.clamp(0., (n - 2) as f32);
        let whole = delay as usize;
        let mut i = self.pos + n - 1 - whole;
        if i >= n {
            i -= n;
        }
        let last = if i == 0 { n - 1 } else { i - 1 };
        self.data[i] + (self.data[last] - self.data[i]) * (delay - whole as f32)
    }
    fn clear(&mut self) {
        if !self.empty {
            self.data.fill(0.);
            self.pos = 0;
            self.empty = true;
        }
    }
}
struct Room {
    reflections: [Delay; 6],
    damped: [f32; 6],
    diffusers: [Delay; 4],
}
impl Room {
    fn new() -> Self {
        Self {
            reflections: [1153, 1321, 1499, 1601, 1747, 1867].map(Delay::new),
            damped: [0.; 6],
            diffusers: [557, 421, 317, 191].map(Delay::new),
        }
    }
    fn process(&mut self, sample: f32, size: f32) -> f32 {
        let feedback = 0.28 + size * 0.6;
        let mut wet = 0.;
        for (line, damped) in self.reflections.iter_mut().zip(&mut self.damped) {
            let reflection = line.oldest();
            *damped += (reflection - *damped) * 0.58;
            line.write((sample + feedback * *damped).clamp(-4., 4.));
            wet += reflection;
        }
        wet *= 0.38;
        for line in &mut self.diffusers {
            let output = line.oldest() - 0.65 * wet;
            line.write(wet + 0.65 * output);
            wet = output;
        }
        wet
    }
    fn clear(&mut self) {
        for line in self.reflections.iter_mut().chain(&mut self.diffusers) {
            line.clear();
        }
        self.damped.fill(0.);
    }
}
fn advance(phase: &mut f64, hz: f32) -> f64 {
    *phase += TAU * hz as f64 / RATE as f64;
    if *phase >= TAU {
        *phase -= TAU;
    }
    *phase
}

#[derive(Default)]
struct State {
    pre: Eq,
    post: Eq,
    cut: Option<Filter>,
    hum: Option<Filter>,
    harmonic: Option<Filter>,
    sibilance: Option<Filter>,
    shelf: Option<Filter>,
    nasal: Option<Filter>,
    allpass: [f32; 6],
    gate_peak: f32,
    gate: f32,
    gate_hold: usize,
    compressor_peak: f32,
    voice_peak: f32,
    high_power: f32,
    total_power: f32,
    underwater: f32,
    held: f32,
    growl: f64,
    robot: f64,
    tremolo: f64,
    gap: f64,
    modulation: f64,
    vibrato: f64,
    animal: f64,
    animal_samples: usize,
    crush_phase: i32,
    diode_in: f32,
    diode_out: f32,
    noise: u32,
    mix: f32,
}
impl State {
    fn new() -> Self {
        Self {
            noise: 0x1234567,
            mix: 1.,
            ..Self::default()
        }
    }
}

pub(super) struct Effects {
    state: State,
    previous: Config,
    echo: Delay,
    modulation: Delay,
    dry: Delay,
    harmony_dry: Delay,
    room: Room,
    spectral: Spectral,
    prosody: Prosody,
    harmonizer: Pitch,
    detuner: Pitch,
    original: Vec<f32>,
    harmony: Vec<f32>,
    detuned: Vec<f32>,
}
impl Effects {
    pub fn new() -> Self {
        Self {
            state: State::new(),
            previous: Config::default(),
            echo: Delay::new(RATE + 2),
            modulation: Delay::new(4096),
            dry: Delay::new(8192),
            harmony_dry: Delay::new(4096),
            room: Room::new(),
            spectral: Default::default(),
            prosody: Default::default(),
            harmonizer: Default::default(),
            detuner: Default::default(),
            original: vec![0.; BATCH],
            harmony: vec![0.; BATCH],
            detuned: vec![0.; BATCH],
        }
    }
    pub fn reset(&mut self) {
        self.state = State::new();
        self.previous = Config::default();
        self.echo.clear();
        self.modulation.clear();
        self.dry.clear();
        self.harmony_dry.clear();
        self.room.clear();
        self.spectral.reset();
        self.prosody.reset();
        self.harmonizer.reset();
        self.detuner.reset();
    }
    pub fn configure(&mut self, c: &Config) {
        let s = &mut self.state;
        s.pre.update(if c.bypass_pre_eq {
            [0.; 10]
        } else {
            c.pre_eq_db
        });
        s.post.update(if c.bypass_post_eq {
            [0.; 10]
        } else {
            c.post_eq_db
        });
        if self.previous.low_cut_hz != c.low_cut_hz {
            s.cut = (c.low_cut_hz > 0.).then(|| Filter::high(c.low_cut_hz));
        }
        if self.previous.hum_hz != c.hum_hz {
            s.hum = (c.hum_hz != 0).then(|| Filter::notch(c.hum_hz as f32));
            s.harmonic = (c.hum_hz != 0).then(|| Filter::notch(2. * c.hum_hz as f32));
        }
        if c.de_esser > 0. {
            s.sibilance.get_or_insert_with(|| Filter::high(5000.));
            s.shelf
                .get_or_insert_with(|| Filter::shelf(4500., 1., -18., true));
        } else {
            s.sibilance = None;
            s.shelf = None;
            s.high_power = 0.;
            s.total_power = 0.;
        }
        if c.nasal > 0. {
            s.nasal.get_or_insert_with(|| Filter::peak(1250., 1.1, 15.));
        } else {
            s.nasal = None;
        }
        if c.harmony == 0. {
            self.harmonizer.reset();
        }
        if c.detune == 0. {
            self.detuner.reset();
        }
        if c.harmony == 0. && c.detune == 0. {
            self.harmony_dry.clear();
        }
        if c.phaser == 0. {
            s.allpass.fill(0.);
        }
        if c.underwater == 0. {
            s.underwater = 0.;
        }
        if c.echo == 0. {
            self.echo.clear();
        }
        if c.reverb == 0. {
            self.room.clear();
        }
        if c.monotone == 0. && c.hypertone == 0. {
            self.prosody.reset();
        }
        if c.bit_depth == 16 && c.downsample_hz == RATE as i32 {
            s.crush_phase = 0;
            s.held = 0.;
        }
        if c.gate_threshold_db <= -80. {
            s.gate = 0.;
            s.gate_peak = 0.;
            s.gate_hold = 0;
        }
        self.previous = *c;
    }
    pub fn prepare(&mut self, samples: &mut [f32], c: &Config) {
        self.original[..samples.len()].copy_from_slice(samples);
        let s = &mut self.state;
        s.pre.apply(samples);
        for filter in [&mut s.cut, &mut s.hum, &mut s.harmonic]
            .into_iter()
            .flatten()
        {
            for x in samples.iter_mut() {
                *x = filter.apply(*x);
            }
        }
        if c.gate_threshold_db > -80. {
            let threshold = db(c.gate_threshold_db);
            for x in samples {
                s.gate_peak = x.abs().max(s.gate_peak * 0.998);
                if s.gate_peak >= threshold * if s.gate_hold > 0 { 0.75 } else { 1. } {
                    s.gate_hold = RATE / 25;
                } else {
                    s.gate_hold = s.gate_hold.saturating_sub(1);
                }
                s.gate += if s.gate_hold > 0 {
                    (1. - s.gate) * 0.04
                } else {
                    -s.gate * 0.0015
                };
                if s.gate < 1e-6 {
                    s.gate = 0.;
                }
                *x *= s.gate;
            }
        }
    }
    pub fn process(&mut self, samples: &mut [f32], c: &Config, pitch: f32) {
        let has_prosody = c.monotone > 0. || c.hypertone > 0.;
        let correction = if has_prosody {
            self.prosody.process(samples, c.monotone - c.hypertone)
        } else {
            0.
        };
        let formant = (c.formant_semitones - pitch - correction) * c.formant_strength;
        let spectral = formant.abs() > 0.001
            || c.noise_reduction > 0.
            || (has_prosody && c.formant_strength > 0.);
        if spectral {
            self.spectral.process(samples, formant, c.noise_reduction);
        } else {
            self.spectral.reset();
        }
        let n = samples.len();
        if c.harmony > 0. {
            self.harmony[..n].copy_from_slice(samples);
            self.harmonizer
                .process(&mut self.harmony[..n], (c.harmony_semitones / 12.).exp2());
        }
        if c.detune > 0. {
            self.detuned[..n].copy_from_slice(samples);
            self.detuner.process(&mut self.detuned[..n], 1.0093);
        }
        let harmonized = c.harmony > 0. || c.detune > 0.;
        let dry_delay = WINDOW
            * ((pitch != 0.) as usize + (has_prosody) as usize + (harmonized) as usize)
            + SPECTRAL * (spectral) as usize;
        let threshold = db(c.compressor_threshold_db);
        let exponent = 1. / c.compressor_ratio - 1.;
        let steps = ((1 << (c.bit_depth - 1)) - 1) as f32;
        let animal_delay = (c.animal_delay_ms * 48.) as usize;
        let drive_scale = if c.distortion > 0. {
            1. / c.drive.tanh()
        } else {
            0.
        };
        let s = &mut self.state;
        for (i, x) in samples.iter_mut().enumerate() {
            let mut v = *x;
            self.dry.write(self.original[i]);
            let dry = self.dry.read(dry_delay as f32);
            if harmonized {
                self.harmony_dry.write(v);
                v = self.harmony_dry.read(WINDOW as f32);
                if c.harmony > 0. {
                    v = (v + self.harmony[i] * c.harmony) / (1. + c.harmony);
                }
                if c.detune > 0. {
                    v = (v + self.detuned[i] * c.detune) / (1. + c.detune);
                }
            }
            s.compressor_peak = v.abs().max(s.compressor_peak * 0.99975);
            if c.compressor_threshold_db < 0. && s.compressor_peak > threshold {
                v *= (s.compressor_peak / threshold).powf(exponent);
            }
            if let (Some(high), Some(shelf)) = (&mut s.sibilance, &mut s.shelf) {
                let band = high.apply(v);
                s.high_power += (band * band - s.high_power) * 0.004;
                s.total_power += (v * v - s.total_power) * 0.004;
                let ess = ((s.high_power / s.total_power.max(1e-9) - 0.06) * 3.5).clamp(0., 1.);
                v += (shelf.apply(v) - v) * c.de_esser * ess;
            }
            if let Some(nasal) = s.nasal.as_mut() {
                v += (nasal.apply(v) * 0.75 - v) * c.nasal;
            }
            s.voice_peak = v.abs().max(s.voice_peak * 0.9993);
            if s.voice_peak < 1e-6 {
                s.voice_peak = 0.;
            }
            if c.breathy > 0. {
                s.noise ^= s.noise << 13;
                s.noise ^= s.noise >> 17;
                s.noise ^= s.noise << 5;
                v += (s.noise as f32 / u32::MAX as f32 * 2. - 1.) * s.voice_peak * c.breathy * 0.6;
            }
            advance(&mut s.growl, 32.);
            if c.growl > 0. {
                let level = s.voice_peak.max(0.002);
                let rough = (3. * v / level).tanh() * level * (0.55 + 0.8 * s.growl.sin() as f32);
                v += (rough - v) * c.growl;
            }
            advance(&mut s.robot, c.robot_hz);
            if c.robot > 0. {
                v *= 1. - c.robot + c.robot * s.robot.sin() as f32;
            }
            if c.distortion > 0. {
                let level = s.voice_peak.max(0.005);
                let driven = level * (v / level * c.drive).tanh() * drive_scale;
                v += (driven - v) * c.distortion;
            }
            if c.diode > 0. {
                let rectified = if c.octave_up {
                    v.abs() * 2.
                } else {
                    v.max(0.) * 2.
                };
                let ac = rectified - s.diode_in + 0.995 * s.diode_out;
                s.diode_in = rectified;
                s.diode_out = ac;
                v += (ac - v) * c.diode;
            } else {
                s.diode_in = 0.;
                s.diode_out = 0.;
            }
            advance(&mut s.animal, 24.);
            s.animal_samples = if c.animal > 0. && s.voice_peak > 0.0005 {
                (s.animal_samples + 1).min(RATE * 10)
            } else {
                0
            };
            if c.bit_depth < 16 || c.downsample_hz < RATE as i32 {
                if s.crush_phase <= 0 {
                    s.crush_phase += RATE as i32;
                    let step = s.voice_peak.max(0.005) / steps;
                    s.held = if c.bit_depth < 16 {
                        (v / step).round_ties_even() * step
                    } else {
                        v
                    };
                }
                s.crush_phase -= c.downsample_hz;
                v = s.held;
            }
            advance(&mut s.modulation, c.chorus_hz);
            advance(&mut s.vibrato, 5.);
            self.modulation.write(v);
            let mut delay = if c.vibrato > 0. {
                160. + 120. * c.vibrato * s.vibrato.sin() as f32
            } else {
                0.
            };
            if s.animal_samples > animal_delay {
                let depth = c.animal * ((s.animal_samples - animal_delay) as f32 / 480.).min(1.);
                delay += 85. * depth * (1. + s.animal.sin() as f32);
            }
            if delay > 0. {
                v = self.modulation.read(delay);
            }
            let phase = if c.chorus > 0. || c.phaser > 0. || c.underwater > 0. {
                s.modulation.sin() as f32
            } else {
                0.
            };
            if c.chorus > 0. {
                v = (v + self.modulation.read(720. + 240. * phase) * c.chorus) / (1. + c.chorus);
            }
            if c.phaser > 0. {
                let mut phased = v;
                let k = 0.55 + 0.42 * (0.5 + 0.5 * phase);
                for memory in &mut s.allpass {
                    let next = -k * phased + *memory;
                    *memory = phased + k * next;
                    phased = next;
                }
                v += (phased - v) * c.phaser * 0.5;
            }
            advance(&mut s.tremolo, c.tremolo_hz);
            if c.tremolo > 0. {
                v *= 1. - c.tremolo * 0.5 * (1. + s.tremolo.sin() as f32);
            }
            if advance(&mut s.gap, c.gapper_hz) > PI {
                v *= 1. - c.gapper;
            }
            if c.underwater > 0. {
                s.underwater += (v - s.underwater) * (0.02 + 0.08 * (0.5 + 0.5 * phase));
                v += (s.underwater - v) * c.underwater;
            }
            if c.echo > 0. {
                let delayed = self.echo.read(c.echo_ms * 48. - 1.);
                self.echo
                    .write((v + delayed * c.echo_feedback).clamp(-4., 4.));
                v += delayed * c.echo;
            }
            if c.reverb > 0. {
                v += self.room.process(v, c.reverb_size) * c.reverb;
            }
            *x = v;
            self.original[i] = dry;
        }
        s.post.apply(samples);
        for (&dry, v) in self.original.iter().zip(samples) {
            s.mix += (c.mix - s.mix) * 0.003;
            *v = if v.is_finite() {
                dry * (1. - s.mix) + *v * s.mix
            } else {
                0.
            };
        }
    }
}
