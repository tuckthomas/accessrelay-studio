//! 160 ms conversion blocks. Whole-clip models keep a rolling input window and
//! align overlapping speech across model calls. No allocations per output frame.
use super::{linear, reference};
use crate::{audio_cpp::Session, rate::Filter};
const RATE: usize = 48000;
const BLOCK: usize = 7680;
const FRAME: usize = 480;
const OVERLAP: usize = FRAME * 2;
const SEGMENT: usize = FRAME + BLOCK + OVERLAP;

enum Mode {
    Stream(i64),
    Mio { context: Vec<f32>, last: f32 },
    Window(Window),
}
pub(super) struct Converter {
    session: Session,
    _reference: Vec<f32>,
    mode: Mode,
    rate: usize,
    source: Vec<f32>,
    result: Vec<f32>,
}

impl Converter {
    pub(super) fn open(
        engine: &str,
        family: &str,
        model: &str,
        file: &str,
        cpu: bool,
    ) -> Result<Self, String> {
        let (rate, seconds, blocks, guard) = match family {
            "meanvc2" => (16000, 10, 0, 0),
            "miocodec" => (44100, 3, 1, 0),
            "tone_color_vc" => (22050, 10, 5, 30),
            "seed_vc" => (22050, 5, 9, 30),
            "chatterbox" => (16000, 5, 9, 50),
            _ => return Err("Unknown voice conversion family.".into()),
        };
        let prepare = |cpu| {
            let voice = reference(file, seconds, rate)?;
            let mut session = Session::converter(engine, family, model, cpu, &voice, rate)?;
            let mode = match family {
                "meanvc2" => {
                    session.start()?;
                    Mode::Stream(0)
                }
                "miocodec" => Mode::Mio {
                    context: vec![0.; BLOCK * 2],
                    last: 0.,
                },
                _ => Mode::Window(Window::new(rate, blocks, guard)),
            };
            let mut converter = Self {
                session,
                _reference: voice,
                mode,
                rate,
                source: vec![0.; (blocks + 1) * BLOCK * rate / RATE],
                result: Vec::new(),
            };
            let mut warm = vec![0.; BLOCK];
            if guard > 0 {
                for (i, value) in warm.iter_mut().enumerate() {
                    *value = ((i % 320) as f32 / 320. - 0.5) * 0.2;
                }
            }
            let mut scratch = Vec::with_capacity(RATE);
            for _ in 0..4 {
                converter.convert(&mut warm, &mut scratch)?;
            }
            match &mut converter.mode {
                Mode::Stream(position) => {
                    converter.session.start()?;
                    *position = 0;
                }
                Mode::Mio { context, last } => {
                    context.fill(0.);
                    *last = 0.;
                }
                Mode::Window(window) => {
                    window.context.fill(0.);
                    window.tail.fill(0.);
                }
            }
            Ok(converter)
        };
        if !cpu && family == "meanvc2" {
            prepare(false).or_else(|_: String| prepare(true))
        } else {
            prepare(cpu)
        }
    }
    pub(super) fn convert(&mut self, input: &mut [f32], out: &mut Vec<f32>) -> Result<(), String> {
        for sample in &mut *input {
            *sample = sample.clamp(-1., 1.);
        }
        out.resize(BLOCK, 0.);
        match &mut self.mode {
            Mode::Stream(position) => {
                self.session
                    .stream(input, *position, &mut self.result, out)?;
                *position += input.len() as i64;
            }
            Mode::Mio { context, last } => {
                context.copy_within(BLOCK.., 0);
                context[BLOCK..].copy_from_slice(input);
                linear(context, RATE, &mut self.source, self.rate);
                let rate = self
                    .session
                    .convert(&self.source, self.rate, &mut self.result)?;
                if rate != self.rate || self.result.len() < self.source.len() {
                    return Err("Unexpected MioCodec audio.".into());
                }
                linear(&self.result[self.source.len() / 2..], rate, out, RATE);
                let step = *last - out[0];
                for (i, x) in out[..48].iter_mut().enumerate() {
                    *x = (*x + step * (1. - i as f32 / 48.)).clamp(-1., 1.);
                }
                *last = out[BLOCK - 1];
            }
            Mode::Window(window) => {
                if window.push(input) {
                    window.from.apply(&window.context, 0, &mut self.source);
                    let rate = self
                        .session
                        .convert(&self.source, self.rate, &mut self.result)?;
                    window.take(&self.result, rate, out)?;
                } else {
                    window.segment.fill(0.);
                    window.blend(0, out);
                }
            }
        }
        Ok(())
    }
}
struct Window {
    from: Filter,
    to: Option<(usize, Filter)>,
    context: Vec<f32>,
    start: usize,
    tail: Vec<f32>,
    segment: Vec<f32>,
    gains: [f32; SEGMENT / FRAME + 1],
}
impl Window {
    fn new(rate: usize, blocks: usize, guard: usize) -> Self {
        let count = (blocks + 1) * BLOCK;
        Self {
            from: Filter::new(RATE, rate),
            to: None,
            context: vec![0.; count],
            start: count - guard * 48 - SEGMENT,
            tail: vec![0.; OVERLAP],
            segment: vec![0.; SEGMENT],
            gains: [0.; SEGMENT / FRAME + 1],
        }
    }
    fn push(&mut self, input: &[f32]) -> bool {
        self.context.copy_within(BLOCK.., 0);
        let last = self.context.len() - BLOCK;
        self.context[last..].copy_from_slice(input);
        for (frame, gain) in self.gains.iter_mut().enumerate() {
            let at = self.start + frame * FRAME;
            let energy = self.context[at - FRAME..at + FRAME]
                .iter()
                .map(|&v| f64::from(v).powi(2))
                .sum::<f64>();
            *gain = (((energy / (FRAME * 2) as f64).sqrt() - 0.001) / 0.002).clamp(0., 1.) as f32;
        }
        self.gains.iter().any(|x| *x > 0.)
    }
    fn take(&mut self, result: &[f32], rate: usize, out: &mut [f32]) -> Result<(), String> {
        if !(16000..=RATE).contains(&rate) || result.len() * RATE < (self.start + SEGMENT) * rate {
            return Err("The model returned too little speech.".into());
        }
        if self.to.as_ref().is_none_or(|(saved, _)| *saved != rate) {
            self.to = Some((rate, Filter::new(rate, RATE)));
        }
        self.to
            .as_ref()
            .unwrap()
            .1
            .apply(result, self.start, &mut self.segment);
        for (i, sample) in self.segment.iter_mut().enumerate() {
            let j = i / FRAME;
            *sample *= self.gains[j]
                + (self.gains[j + 1] - self.gains[j]) * (i % FRAME) as f32 / FRAME as f32;
        }
        let (mut best, mut highest) = (0, 0.);
        if self.tail.iter().any(|x| *x != 0.) {
            for offset in 0..FRAME {
                let (mut score, mut power) = (0., 1e-8_f64);
                for (&x, &y) in self.segment[offset..offset + OVERLAP]
                    .iter()
                    .zip(&self.tail)
                {
                    score += f64::from(x * y);
                    power += f64::from(x * x);
                }
                score /= power.sqrt();
                if score > highest {
                    highest = score;
                    best = offset;
                }
            }
        }
        self.blend(best, out);
        Ok(())
    }
    fn blend(&mut self, start: usize, out: &mut [f32]) {
        out.copy_from_slice(&self.segment[start..start + BLOCK]);
        for (i, (value, tail)) in out.iter_mut().zip(&mut self.tail).enumerate() {
            let mix = (i + 1) as f32 / (OVERLAP + 1) as f32;
            *value = *value * mix + *tail * (1. - mix);
            *tail = self.segment[start + BLOCK + i];
        }
    }
}
