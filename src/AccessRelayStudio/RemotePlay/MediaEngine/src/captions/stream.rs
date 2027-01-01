//! Native 16 kHz mono tap consumer. Each lane has its own sample clock,
//! 200 ms pre-roll, 400 ms hangover and nine-second upper bound.
use super::{Chunk, Lane, Run, SelfMode, lock, next_id, qpc_frequency, qpc_now, ticks};
use crate::{
    audio::tap::{Source, Subscription},
    vision::model::ort::{Runner, Runtime},
};
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering::*},
    },
    thread,
    time::Duration,
};

const RATE: usize = 16_000;
const BLOCK: usize = RATE / 10;
const PRE: usize = 2 * BLOCK;
const MAX: usize = 9 * RATE;
const CONTEXT: usize = 8 * BLOCK;
const COMPRESSED: usize = BLOCK / 8;

fn duration(samples: usize) -> i64 {
    samples as i64 * qpc_frequency() / RATE as i64
}

fn open_model(run: &Run) -> Option<Runner> {
    let path = run.setup.vad.as_deref()?;
    let runtime = Runtime::load().ok()?;
    let model = Runner::open(&runtime, path, false, false).ok()?;
    if model.input_node.name.as_bytes() != b"x"
        || model.output_count() != 1
        || model.node(0).name.as_bytes() != b"y"
    {
        return None;
    }
    *lock(&run.interrupt) = Some(model.stop.clone());
    Some(model)
}

fn classify(model: &mut Runner, context: &[f32], active: bool) -> Option<bool> {
    model
        .prepare(&[1, 1, CONTEXT as i64])
        .ok()?
        .copy_from_slice(context);
    model.run().ok()?;
    let (shape, logits) = model.output(0).ok()?;
    if shape.last() != Some(&7) || logits.len() < 42 {
        return None;
    }
    let newest = &logits[logits.len() - 42..];
    if !newest.iter().all(|x| x.is_finite()) {
        return None;
    }
    // Seven powerset classes. Only the first log probability represents silence.
    let threshold = if active { 0.36 } else { 0.58 };
    let votes = newest
        .chunks_exact(7)
        .filter(|row| 1.0 - row[0].exp() >= threshold)
        .count();
    Some(votes >= if active { 2 } else { 3 })
}

struct Stage<'a> {
    run: &'a Run,
    model: Option<Runner>,
    echo: Echo,
}
impl Stage<'_> {
    fn speech(&mut self, context: &[f32], active: bool) -> bool {
        let Some(model) = &mut self.model else {
            return true;
        };
        if let Some(value) = classify(model, context, active) {
            return value;
        }
        self.model = None;
        *lock(&self.run.interrupt) = None;
        self.run.status(
            Lane::Vad,
            "Speech detection model unavailable. Using the energy gate.",
        );
        true
    }
}

struct Segment {
    local: bool,
    finalized: Arc<AtomicBool>,
    context: Vec<f32>,
    block: Vec<i16>,
    prior: Vec<i16>,
    pcm: Vec<i16>,
    last: i64,
    start: i64,
    id: i64,
    voiced: usize,
    quiet: usize,
    echoes: usize,
    partial: usize,
    noise: f64,
    power: f64,
}
impl Segment {
    fn new(local: bool) -> Self {
        Self {
            local,
            finalized: Arc::new(AtomicBool::new(false)),
            context: vec![0.0; CONTEXT],
            block: Vec::with_capacity(BLOCK),
            prior: Vec::with_capacity(PRE),
            pcm: Vec::with_capacity(MAX),
            last: 0,
            start: 0,
            id: 0,
            voiced: 0,
            quiet: 0,
            echoes: 0,
            partial: 0,
            noise: 40.0,
            power: 0.0,
        }
    }
    fn reset(&mut self) {
        self.prior.clear();
        self.pcm.clear();
        self.block.clear();
        self.context.fill(0.0);
        self.last = 0;
        self.start = 0;
        self.id = 0;
        self.voiced = 0;
        self.quiet = 0;
        self.echoes = 0;
        self.partial = 0;
        self.noise = 40.0;
        self.power = 0.0;
    }
    fn append(&mut self, stage: &mut Stage<'_>, mut data: &[i16], end: i64) {
        self.gap(stage, end - duration(data.len()));
        self.last = end;
        while !data.is_empty() && !stage.run.stopped() {
            let n = data.len().min(BLOCK - self.block.len());
            self.block.extend_from_slice(&data[..n]);
            data = &data[n..];
            if self.block.len() == BLOCK {
                self.process(stage, end - duration(data.len()));
                self.block.clear();
            }
        }
    }
    fn gap(&mut self, stage: &mut Stage<'_>, now: i64) {
        if self.last == 0 || now - self.last < duration(4 * BLOCK) {
            return;
        }
        if !self.block.is_empty() {
            let end = self.last + duration(BLOCK - self.block.len());
            self.block.resize(BLOCK, 0);
            self.process(stage, end);
            self.block.clear();
        }
        if !self.pcm.is_empty() {
            self.publish(stage.run, true);
        }
        self.last = 0;
        self.prior.clear();
        self.context.fill(0.0);
    }
    fn process(&mut self, stage: &mut Stage<'_>, end: i64) {
        self.context.copy_within(BLOCK.., 0);
        let mut power = 0.0;
        for (target, &x) in self.context[CONTEXT - BLOCK..].iter_mut().zip(&self.block) {
            *target = f32::from(x) / 32768.0;
            power += f64::from(x) * f64::from(x);
        }
        power /= BLOCK as f64;
        let rms = power.sqrt();
        let active = !self.pcm.is_empty();
        let gate = if active {
            52.0_f64.max(1.10 * self.noise)
        } else {
            78.0_f64.max(1.35 * self.noise)
        };
        let mut voice = rms >= gate && stage.speech(&self.context, active);
        let echo = voice && !self.local && stage.echo.matches(&self.block, end);
        if echo && stage.run.setup.options.local == SelfMode::You {
            // "You" has a dedicated lane. Never repeat local audio as remote pre-roll.
            self.block.fill(0);
            voice = false;
        }
        if !voice && !active {
            self.noise += 0.06 * (rms.clamp(30.0, 1000.0) - self.noise);
            if self.prior.len() == PRE {
                self.prior.copy_within(BLOCK.., 0);
                self.prior.truncate(PRE - BLOCK);
            }
            self.prior.extend_from_slice(&self.block);
            return;
        }
        if !active {
            self.finalized = Arc::new(AtomicBool::new(false));
            self.id = next_id();
            self.start = end - duration(BLOCK + self.prior.len());
            self.pcm.extend_from_slice(&self.prior);
            self.prior.clear();
        }
        self.pcm.extend_from_slice(&self.block);
        self.partial += 1;
        if voice {
            self.quiet = 0;
            self.voiced += 1;
            if echo {
                self.echoes += 1;
            }
            self.power += power;
            if !self.local {
                stage
                    .run
                    .last_speech
                    .store(end.max(self.start + duration(self.pcm.len())), Release);
            }
        } else {
            self.quiet += 1;
        }
        if self.quiet >= 4 || self.pcm.len() >= MAX {
            self.publish(stage.run, true);
        } else if self.partial >= 5 && voice {
            self.publish(stage.run, false);
        }
    }
    fn publish(&mut self, run: &Run, complete: bool) {
        let count = self.pcm.len() - self.quiet * BLOCK;
        let snr =
            10.0 * ((self.power / self.voiced as f64).max(1.0) / (self.noise * self.noise)).log10();
        if complete {
            self.finalized.store(true, Release);
        }
        run.offer(Chunk {
            finalized: self.finalized.clone(),
            id: self.id,
            epoch: run.epoch.load(Acquire),
            first: self.start,
            end: self.start + duration(count),
            pcm: Arc::from(&self.pcm[..count]),
            complete,
            local: self.local || self.echoes * 2 > self.voiced,
            voiced_ms: self.voiced * 100,
            snr,
        });
        self.partial = 0;
        if !complete {
            return;
        }
        let keep = PRE.min(self.quiet * BLOCK);
        self.prior.clear();
        self.prior
            .extend_from_slice(&self.pcm[self.pcm.len() - keep..]);
        self.pcm.clear();
        self.power = 0.0;
        self.quiet = 0;
        self.voiced = 0;
        self.echoes = 0;
    }
}

// Compare actual post-route waveforms over unknown transport delay. Local
// activity alone cannot suppress an unrelated teammate speaking at the same time.
#[derive(Default)]
struct Echo {
    samples: Vec<f32>,
    partial: usize,
    sum: i32,
    last: i64,
}
impl Echo {
    fn reset(&mut self) {
        self.samples.clear();
        self.partial = 0;
        self.sum = 0;
        self.last = 0;
    }
    fn add(&mut self, data: &[i16], end: i64) {
        if end - self.last > ticks(500) {
            self.reset();
        }
        self.last = end;
        let excess = (self.samples.len() + (self.partial + data.len()) / 8).saturating_sub(3200);
        if excess > 0 {
            self.samples.drain(..excess);
        }
        for &sample in data {
            self.sum += i32::from(sample);
            self.partial += 1;
            if self.partial == 8 {
                self.samples.push(self.sum as f32 / 8.0);
                self.partial = 0;
                self.sum = 0;
            }
        }
    }
    fn matches(&self, data: &[i16], end: i64) -> bool {
        if self.samples.len() < COMPRESSED || end - self.last > ticks(1000) {
            return false;
        }
        let mut query = [0.0f32; COMPRESSED];
        let mut power = 0.0;
        for (dest, b) in query.iter_mut().zip(data.chunks_exact(8)) {
            *dest = b.iter().map(|s| i32::from(*s)).sum::<i32>() as f32 / 8.0;
            power += f64::from(*dest) * f64::from(*dest);
        }
        let limit = COMPRESSED as f64 * 40.0 * 40.0;
        if power < limit {
            return false;
        }
        let mut energy = 0.0;
        for (i, &sample) in self.samples.iter().enumerate() {
            energy += f64::from(sample) * f64::from(sample);
            if i + 1 < COMPRESSED {
                continue;
            }
            let start = i + 1 - COMPRESSED;
            if energy > limit {
                // Accumulate independent lanes so the CPU can vectorize the dot product.
                let mut lanes = [0.0f32; 8];
                for (a, b) in query
                    .chunks_exact(8)
                    .zip(self.samples[start..=i].chunks_exact(8))
                {
                    for n in 0..8 {
                        lanes[n] += a[n] * b[n];
                    }
                }
                let dot = f64::from(lanes.iter().sum::<f32>());
                if dot > 0.0 && dot * dot > 0.46 * energy * power {
                    return true;
                }
            }
            energy -= f64::from(self.samples[start]).powi(2);
        }
        false
    }
}

pub(super) fn pump(run: &Run) {
    let model = open_model(run);
    if run.stopped() {
        return;
    }
    if model.is_none() {
        run.status(
            Lane::Vad,
            "Speech detection model unavailable. Using the energy gate.",
        );
    }
    let options = run.setup.options;
    let source = if options.loopback {
        Source::Loopback(None)
    } else {
        Source::Xbox
    };
    let Ok(tap) = Subscription::open(source) else {
        run.status(
            Lane::Audio,
            "Cannot open the selected caption audio source. Check the device and restart captions.",
        );
        return;
    };
    run.status(Lane::Audio, "");
    let mut stage = Stage {
        run,
        model,
        echo: Echo {
            samples: Vec::with_capacity(3200),
            ..Echo::default()
        },
    };
    let mut remote = Segment::new(false);
    let mut local = (options.local == SelfMode::You).then(|| Segment::new(true));
    let mut generation = [None, None];
    let mut lost = 0;
    while !run.stopped() {
        let Ok(packet) = tap.pop() else {
            run.status(
                Lane::Audio,
                "Caption audio stopped. Reconnect the selected device and restart captions.",
            );
            break;
        };
        let total = tap.lost();
        if total != lost {
            run.reset_stream(total.saturating_sub(lost));
            lost = total;
            remote.reset();
            if let Some(l) = &mut local {
                l.reset();
            }
            stage.echo.reset();
            generation = [None, None];
        }
        let Some(packet) = packet else {
            let now = qpc_now();
            remote.gap(&mut stage, now);
            if let Some(l) = &mut local {
                l.gap(&mut stage, now);
            }
            thread::park_timeout(Duration::from_millis(10));
            continue;
        };
        let lane = usize::from(packet.outbound);
        if generation[lane]
            .replace(packet.generation)
            .is_some_and(|old| old != packet.generation)
        {
            // Outbound decimation rotates after ordinary pauses. Finish that lane
            // without cutting through unrelated incoming speech.
            if packet.outbound && packet.first - stage.echo.last >= ticks(400) {
                if let Some(l) = &mut local {
                    l.gap(&mut stage, packet.first);
                }
            } else {
                run.reset_stream(0);
                remote.reset();
            }
            if let Some(l) = &mut local {
                l.reset();
            }
            stage.echo.reset();
        }
        let pcm = &packet.pcm[..packet.len];
        if packet.outbound {
            stage.echo.add(pcm, packet.end);
            if let Some(l) = &mut local {
                l.append(&mut stage, pcm, packet.end);
            }
            remote.gap(&mut stage, packet.end);
        } else {
            remote.append(&mut stage, pcm, packet.end);
            if let Some(l) = &mut local {
                l.gap(&mut stage, packet.end);
            }
        }
    }
    *lock(&run.interrupt) = None;
}

#[cfg(test)]
mod tests {
    use super::super::checks::fixture;
    use super::*;

    #[test]
    fn preroll_hangover_and_correlated_self_audio() {
        let run = fixture(SelfMode::Suppress);
        let mut stage = Stage {
            run: &run,
            model: None,
            echo: Echo::default(),
        };
        let mut remote = Segment::new(false);
        let mut seed = 27u32;
        let noise: Vec<i16> = (0..BLOCK)
            .map(|_| {
                seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
                ((seed >> 18) as i16) - 8192
            })
            .collect();
        let silence = vec![0; BLOCK];
        let mut t = ticks(1000);
        let step = duration(BLOCK);
        for _ in 0..2 {
            t += step;
            remote.append(&mut stage, &silence, t);
        }
        for _ in 0..5 {
            t += step;
            remote.append(&mut stage, &noise, t);
        }
        let partial = run.next().unwrap();
        assert!(!partial.complete && !partial.local);
        assert_eq!(partial.voiced_ms, 500);
        assert_eq!(partial.pcm.len(), 11200);
        for _ in 0..4 {
            t += step;
            remote.append(&mut stage, &silence, t);
        }
        let complete = run.next().unwrap();
        assert!(complete.complete && partial.finalized.load(Acquire));
        assert_eq!(complete.id, partial.id);
        assert_eq!(complete.end, t - 4 * step);
        stage.echo.add(&noise, t);
        assert!(stage.echo.matches(&noise, t + step));
        assert!(!stage.echo.matches(&silence, t + step));
        remote.append(&mut stage, &noise, t + step);
        remote.gap(&mut stage, t + 6 * step);
        assert!(run.next().unwrap().local);
        let run = fixture(SelfMode::You);
        let mut stage = Stage {
            run: &run,
            model: None,
            echo: stage.echo,
        };
        let mut remote = Segment::new(false);
        remote.append(&mut stage, &noise, t + step);
        remote.gap(&mut stage, t + 6 * step);
        assert!(lock(&run.pending).is_empty());
        let mut local = Segment::new(true);
        for _ in 0..90 {
            t += step;
            local.append(&mut stage, &noise, t);
        }
        let complete = run.next().unwrap();
        assert!(complete.complete && complete.local);
        assert_eq!(complete.voiced_ms, 9000);
        assert_ne!(complete.id, partial.id);
    }

    #[test]
    fn simultaneous_outbound_audio_does_not_suppress_an_unrelated_teammate() {
        let run = fixture(SelfMode::You);
        let mut stage = Stage {
            run: &run,
            model: None,
            echo: Echo::default(),
        };
        let mut local = Segment::new(true);
        let mut remote = Segment::new(false);
        // Both waveforms have the same energy but remain orthogonal after 8:1 averaging.
        let wave = |period: usize| -> Vec<i16> {
            (0..BLOCK)
                .map(|i| if i % period < period / 2 { 4000 } else { -4000 })
                .collect()
        };
        let outgoing = wave(16);
        let teammate = wave(32);
        let mut at = ticks(1_000);
        for i in 0..6 {
            at += duration(BLOCK);
            stage.echo.add(&outgoing, at);
            local.append(&mut stage, &outgoing, at);
            let input = if i == 0 { &outgoing } else { &teammate };
            remote.append(&mut stage, input, at);
        }
        local.gap(&mut stage, at + ticks(500));
        remote.gap(&mut stage, at + ticks(500));

        let pending = lock(&run.pending);
        assert_eq!(pending.len(), 2);
        let mine = pending.iter().find(|c| c.local).unwrap();
        let theirs = pending.iter().find(|c| !c.local).unwrap();
        assert!(mine.complete && theirs.complete);
        assert_ne!(mine.id, theirs.id);
        assert_eq!((mine.voiced_ms, theirs.voiced_ms), (600, 500));
        assert_eq!(theirs.pcm.len(), 6 * BLOCK);
        assert!(theirs.pcm[..BLOCK].iter().all(|&v| v == 0));
        assert_eq!(&theirs.pcm[BLOCK..2 * BLOCK], teammate.as_slice());
        assert!((mine.end - theirs.end).abs() <= ticks(1));
    }
}
