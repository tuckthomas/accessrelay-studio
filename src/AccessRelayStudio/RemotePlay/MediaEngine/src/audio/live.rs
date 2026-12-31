//! One native MTA owns the capture endpoint and output writer. Settings,
//! route changes and model handoffs are applied at block boundaries.
use super::{
    SAMPLE_RATE,
    capture::{BATCH, Capture, Output, duration},
    dsp::{REFERENCE_MS, SAMPLES_MS, Signal},
    ffi::{FINISHING, Meters, RUNNING, Recording, Route, Start, State, WAIT_ENDPOINT},
    media::Xbox,
    playback::Clock,
    switch::Switches,
    tap,
    virtual_mic::{BLOCK, Pipe},
};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    speech::conversion::Model,
};
use std::{
    sync::{Arc, atomic::Ordering::Acquire},
    thread,
    time::Duration,
};

const MAX_TAKE: usize = 300 * SAMPLE_RATE;
const LOOKAHEAD: usize = 4 * 160 * SAMPLES_MS;
const SILENCE: [f32; BLOCK] = [0.; BLOCK];

enum Destination {
    Monitor {
        output: Output,
        reference: tap::Outbound,
    },
    Virtual {
        pipe: Pipe,
        check: i64,
        blocked: i64,
    },
    Xbox {
        route: Xbox,
        next: i64,
        ready: bool,
    },
    Record(Vec<f32>),
}
impl Destination {
    fn new(state: &State, config: &Start, neural: bool) -> Result<Self, String> {
        match config.route {
            Route::Headphones => Ok(Self::Monitor {
                output: Output::new(&config.output, 1, 20)?,
                reference: Default::default(),
            }),
            Route::Xbox => Ok(Self::Xbox {
                route: Xbox::new(true, || state.stopped())?,
                next: 0,
                ready: false,
            }),
            Route::Virtual => {
                let mut pipe = Pipe::open(if neural { 240 } else { 60 }, || state.stopped())?;
                // The setup layer verifies the bundled USB identity using the
                // Windows device tree before native capture can begin.
                state.phase(WAIT_ENDPOINT);
                let deadline = qpc_now() + 17 * qpc_frequency();
                while !state.attached.load(Acquire) {
                    if state.stopped() {
                        return Err("Voice cancelled.".into());
                    }
                    if qpc_now() > deadline {
                        return Err("Windows did not expose the virtual microphone in time.".into());
                    }
                    pipe.check()?;
                    thread::park_timeout(Duration::from_millis(25));
                }
                Ok(Self::Virtual {
                    pipe,
                    check: 0,
                    blocked: 0,
                })
            }
            Route::Record => {
                let mut data = Vec::new();
                data.try_reserve_exact(MAX_TAKE)
                    .map_err(|_| "Not enough memory to record your voice.")?;
                Ok(Self::Record(data))
            }
        }
    }
    fn prime(&self, model: Option<&Model>) -> usize {
        if matches!(self, Self::Monitor { .. }) {
            model.map_or(20, Model::prime_ms).min(REFERENCE_MS)
        } else {
            0
        }
    }
    fn clear(&mut self) -> Result<(), String> {
        match self {
            Self::Monitor { output, reference } => {
                output.clear()?;
                *reference = Default::default();
            }
            Self::Virtual { pipe, blocked, .. } => {
                pipe.clear();
                *blocked = 0;
            }
            Self::Xbox { route, next, .. } => {
                route.clear();
                *next = 0;
            }
            Self::Record(_) => {}
        }
        Ok(())
    }
    fn record_len(&self) -> usize {
        match self {
            Self::Record(samples) => samples.len(),
            _ => 0,
        }
    }
    fn available(&mut self, muted: bool) -> Result<bool, String> {
        if let Self::Xbox { route, ready, .. } = self {
            let prior = route.stream();
            let open = !muted && route.ready()?;
            let changed = *ready != open || (open && prior != route.stream());
            *ready = open;
            return Ok(changed);
        }
        Ok(false)
    }
}

struct Pipeline {
    signal: Signal,
    dest: Destination,
    late: u64,
}
impl Pipeline {
    fn feed(&mut self, input: &[f32]) {
        if matches!(&self.dest, Destination::Xbox { ready: false, .. }) {
            return;
        }
        if self.signal.settings.muted && !matches!(&self.dest, Destination::Record(_)) {
            return;
        }
        if let Destination::Record(take) = &mut self.dest {
            let mut block = [0.; BLOCK];
            for chunk in input.chunks(BLOCK) {
                if take.len() == MAX_TAKE {
                    return;
                }
                self.signal.write(chunk);
                while take.len() < MAX_TAKE && self.signal.read(&mut block, true) {
                    take.extend_from_slice(&block);
                }
            }
        } else {
            self.signal.write(input);
        }
    }
    fn clear(&mut self, model: Option<&Model>) -> Result<(), String> {
        self.signal.clear(model.is_some(), self.dest.prime(model));
        self.dest.clear()
    }
    fn service(&mut self, state: &State) -> Result<(), String> {
        let now = qpc_now();
        let hz = qpc_frequency();
        let muted = state.muted.load(Acquire) || self.signal.settings.muted;
        if let Destination::Virtual { pipe, check, .. } = &mut self.dest
            && now >= *check
        {
            pipe.check()?;
            *check = now + hz / 4;
        }
        if muted || state.stopped() {
            return Ok(());
        }
        match &mut self.dest {
            Destination::Monitor { output, reference } => {
                let mut played = [0.; BATCH];
                let n = output.write(BATCH, |out| {
                    if self.signal.read(out, false) {
                        played[..out.len()].copy_from_slice(out);
                    }
                })?;
                if n > 0 {
                    reference.offer(&played[..n], now + duration(output.padding()?, SAMPLE_RATE));
                }
            }
            Destination::Virtual { pipe, blocked, .. } => {
                let mut block = [0.; BLOCK];
                for _ in 0..24 {
                    if state.muted.load(Acquire) || !self.signal.read(&mut block, true) {
                        break;
                    }
                    if pipe.push(&block)? {
                        *blocked = 0;
                    } else {
                        self.late += 1;
                        if *blocked == 0 {
                            *blocked = now;
                        }
                        if now - *blocked > hz / 2 {
                            return Err("The virtual microphone stopped accepting speech.".into());
                        }
                        break;
                    }
                }
            }
            Destination::Xbox { route, next, ready } if *ready => {
                let mut block = [0.; BLOCK];
                // The RTP sender keeps a second, independent 20 ms clock.
                // Do not flood it when a neural model returns a 160 ms batch.
                let step = duration(BLOCK, SAMPLE_RATE);
                if *next != 0 && now > *next + step * 4 && self.signal.buffered() >= BLOCK {
                    self.late += 1;
                    *next = now;
                }
                while *next <= now
                    && !state.muted.load(Acquire)
                    && self.signal.read(&mut block, true)
                {
                    if !route.push(&block) {
                        self.late += 1;
                    }
                    *next = (*next).max(now - step) + step;
                }
            }
            _ => {}
        }
        Ok(())
    }
}

struct Driver {
    state: Arc<State>,
    model: Option<Model>,
    switches: Switches,
    pipeline: Pipeline,
    input_peak: f32,
    mask: usize,
    revision: u64,
    boundary: u64,
    discontinuities: u64,
    last_capture: i64,
    neural_before: bool,
}
impl Driver {
    fn boundary(&mut self, mask: bool) -> Result<(), String> {
        self.pipeline.clear(self.model.as_ref())?;
        self.switches.clear();
        if let Some(model) = self.model.as_mut() {
            if self.mask == 0 {
                model.discard_pending();
            }
            if mask && self.neural_before {
                self.mask = LOOKAHEAD;
                self.neural_before = false;
            }
        }
        Ok(())
    }
    fn controls(&mut self) -> Result<(), String> {
        if let Some(value) = self.state.parameters(self.revision) {
            self.revision = value.revision;
            self.pipeline.signal.set(value.settings);
            if value.boundary != self.boundary {
                // Two changes between polls still force a barrier.
                let mask = value.settings.muted || value.boundary > self.boundary + 1;
                self.boundary = value.boundary;
                self.boundary(mask)?;
            }
        }
        let muted = self.state.muted.load(Acquire);
        if self.pipeline.dest.available(muted)? {
            self.boundary(self.neural_before)?;
        }
        if let Some(primed) = self.switches.poll(&mut self.model) {
            self.pipeline.clear(self.model.as_ref())?;
            self.mask = 0;
            self.neural_before = !muted;
            if !muted {
                self.pipeline.feed(&primed);
            }
        }
        Ok(())
    }
    fn ingest(&mut self, samples: &[f32], end: i64, gaps: u64) -> Result<(), String> {
        if self.discontinuities != gaps {
            if self.last_capture != 0 {
                self.boundary(true)?;
            }
            self.discontinuities = gaps;
        }
        self.last_capture = end;
        let peak = samples.iter().map(|v| v.abs()).fold(0_f32, f32::max);
        self.input_peak = peak.max(self.input_peak * 0.84);
        let muted = self.state.muted.load(Acquire) || self.pipeline.signal.settings.muted;
        let disconnected = matches!(self.pipeline.dest, Destination::Xbox { ready: false, .. });
        for (i, chunk) in samples.chunks(BLOCK).enumerate() {
            let tick = end - duration(samples.len() - i * BLOCK - chunk.len(), SAMPLE_RATE);
            if muted || disconnected || self.mask > 0 {
                let silence = &SILENCE[..chunk.len()];
                // Never submit muted audio or keep an unaccepted Xbox input.
                // Replace the model's retained lookahead with four complete
                // zero blocks and reject all replies from that boundary.
                self.switches.capture(false, silence, tick);
                if let Some(model) = self.model.as_mut()
                    && self.mask > 0
                {
                    let n = chunk.len().min(self.mask);
                    model.push(&silence[..n], tick)?;
                    self.mask -= n;
                    if self.mask == 0 {
                        model.discard_pending();
                    }
                }
                if matches!(self.pipeline.dest, Destination::Record(_)) {
                    self.pipeline.feed(silence);
                }
                continue;
            }
            self.switches
                .capture(self.model.as_ref().is_some_and(Model::full), chunk, tick);
            if let Some(model) = self.model.as_mut() {
                model.push(chunk, tick)?;
                self.neural_before = true;
            } else {
                self.pipeline.feed(chunk);
            }
        }
        Ok(())
    }
    fn converted(&mut self) -> Result<(), String> {
        if let Some(model) = &mut self.model {
            let muted = self.mask > 0
                || self.state.muted.load(Acquire)
                || self.pipeline.signal.settings.muted;
            model.read(|samples| {
                if !muted {
                    self.pipeline.feed(samples);
                }
            })?;
        }
        Ok(())
    }
    fn meters(&self) {
        let signal = &self.pipeline.signal;
        self.state.meters(Meters {
            updated: qpc_now(),
            dropped: signal.dropped,
            underflows: signal.underflows,
            late: self.pipeline.late,
            discontinuities: self.discontinuities,
            buffered_ms: (signal.buffered() / SAMPLES_MS) as u32,
            recorded_ms: (self.pipeline.dest.record_len() / SAMPLES_MS) as u32,
            input: self.input_peak,
            output: signal.output_peak,
        });
    }
    fn pump(&mut self, mut input: Capture) -> Result<(), String> {
        let clock = Clock::new();
        let hz = qpc_frequency();
        let mut wake = qpc_now();
        let start = wake;
        let mut report = start;
        self.state.phase(RUNNING);
        while !self.state.stopped() && !self.state.finish.load(Acquire) {
            let now = qpc_now();
            if now > wake + hz / 50 {
                self.pipeline.late += 1;
            }
            self.controls()?;
            self.converted()?;
            input.read48(|samples, end, gaps| self.ingest(samples, end, gaps))?;
            self.converted()?;
            self.pipeline.service(&self.state)?;
            if self.pipeline.dest.record_len() >= MAX_TAKE {
                break;
            }
            if now >= report {
                self.meters();
                report = now + hz / 50;
            }
            if now - self.last_capture.max(start) > hz * 5 {
                return Err(
                    "The selected microphone stopped advancing. Refresh the audio device list."
                        .into(),
                );
            }
            wake = now + hz / 250;
            clock.pause(wake);
        }
        drop(input);
        if !self.state.stopped() && matches!(self.pipeline.dest, Destination::Record(_)) {
            self.state.phase(FINISHING);
            self.controls()?;
            if self.pipeline.dest.record_len() < MAX_TAKE {
                if let Some(model) = &mut self.model {
                    let muted = self.mask > 0 || self.pipeline.signal.settings.muted;
                    model.finish(
                        |samples| {
                            if !muted {
                                self.pipeline.feed(samples);
                            }
                        },
                        || self.state.stopped(),
                    )?;
                }
                // Preserve the recording tail for delayed effects and reverb.
                for _ in 0..100 {
                    if self.state.stopped() || self.pipeline.dest.record_len() >= MAX_TAKE {
                        break;
                    }
                    self.pipeline.feed(&SILENCE);
                }
            }
        }
        self.meters();
        Ok(())
    }
}

pub(super) fn run(state: &Arc<State>, take: &Recording, mut config: Start) -> Result<(), String> {
    let model = config
        .model
        .take()
        .map(|model| Model::open(model, || state.stopped()))
        .transpose()?;
    if state.stopped() {
        return Ok(());
    }
    let dest = Destination::new(state, &config, model.is_some())?;
    if state.stopped() {
        return Ok(());
    }
    let signal = Signal::new(config.settings, model.is_some(), dest.prime(model.as_ref()));
    let mut driver = Driver {
        state: state.clone(),
        model,
        switches: Switches::new(state),
        pipeline: Pipeline {
            signal,
            dest,
            late: 0,
        },
        input_peak: 0.,
        mask: 0,
        revision: 0,
        boundary: 0,
        discontinuities: 0,
        last_capture: 0,
        neural_before: false,
    };
    let capture = Capture::mic48(&config.mic)?;
    if config.route == Route::Record {
        *take.lock().map_err(|_| "Voice take unavailable.")? = None;
    }
    let result = driver.pump(capture);
    if let Destination::Record(samples) = driver.pipeline.dest
        && (!state.stopped() || state.finish.load(Acquire))
        && !samples.is_empty()
    {
        *take.lock().map_err(|_| "Voice take unavailable.")? = Some(Arc::new(samples));
    }
    result
}
