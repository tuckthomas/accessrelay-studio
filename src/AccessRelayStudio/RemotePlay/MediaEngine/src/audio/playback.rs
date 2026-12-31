//! One-shot voice, clips and replay. All clocks are in QPC ticks. Callers
//! supply 48 kHz mono PCM and own a COM MTA on their native worker.
use super::{
    OPUS_FRAME_SAMPLES as FRAME, SAMPLE_RATE,
    capture::{Output, duration, sanitize},
    media::Xbox,
    tap,
    virtual_mic::{BLOCK, Pipe},
};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    platform::{Handle, Timer},
};
use std::{thread, time::Duration};

pub(super) struct Clock {
    timer: Option<Timer>,
    wake: Option<Handle>,
    hz: i64,
}
impl Clock {
    pub fn new() -> Self {
        let hz = qpc_frequency();
        Self {
            timer: Timer::new(hz),
            wake: Handle::event(false),
            hz,
        }
    }
    pub fn pause(&self, until: i64) {
        let now = qpc_now();
        if now >= until {
            return;
        }
        let limit = until.min(now + self.hz / 100);
        if let (Some(timer), Some(wake)) = (&self.timer, &self.wake) {
            if timer.wait(wake, now, limit) {
                return;
            }
        }
        thread::park_timeout(Duration::from_secs_f64(
            (limit - now) as f64 / self.hz as f64,
        ));
    }
    fn until(&self, until: i64, cancelled: &impl Fn() -> bool) -> Result<(), String> {
        while qpc_now() < until {
            if cancelled() {
                return Err("Playback cancelled.".into());
            }
            self.pause(until);
        }
        Ok(())
    }
}
pub(crate) fn play(
    samples: &[f32],
    destination: &str,
    output_device: &str,
    cancelled: impl Fn() -> bool,
) -> Result<(), String> {
    if samples.is_empty() {
        return Err("No audio to play.".into());
    }
    if cancelled() {
        return Err("Playback cancelled.".into());
    }
    match destination {
        "headphones" => monitor(samples, output_device, true, cancelled),
        "xbox" => xbox(samples, cancelled),
        "virtual" => virtual_mic(samples, cancelled),
        _ => Err("Choose headphones, the virtual microphone or Xbox chat.".into()),
    }
}

/// Narration stays on one default multimedia endpoint for the utterance.
/// The producer bounds the mailbox. Dropping its sender signals end of speech.
pub(crate) fn play_chunks(
    rx: std::sync::mpsc::Receiver<Vec<f32>>,
    cancelled: impl Fn() -> bool,
) -> Result<(), String> {
    use std::sync::mpsc::RecvTimeoutError;
    let mut output = Output::new("", 1, 30)?;
    let mut outbound = tap::Outbound::default();
    let clock = Clock::new();
    let mut last = qpc_now();
    let mut chunk = Vec::new();
    let mut pos = 0;
    let mut done = false;
    loop {
        if cancelled() {
            return Err("Playback cancelled.".into());
        }
        if !done && pos == chunk.len() {
            match rx.recv_timeout(Duration::from_millis(5)) {
                Ok(samples) => {
                    chunk = samples;
                    pos = 0;
                    last = qpc_now();
                }
                Err(RecvTimeoutError::Disconnected) => {
                    done = true;
                    last = qpc_now();
                }
                Err(RecvTimeoutError::Timeout) => continue,
            }
        }
        let n = output.write(chunk.len() - pos, |out| {
            for (to, from) in out.iter_mut().zip(&chunk[pos..]) {
                *to = sanitize(*from);
            }
        })?;
        let now = qpc_now();
        let padding = output.padding()?;
        if n > 0 {
            last = now;
            outbound.offer(&chunk[pos..pos + n], now + duration(padding, SAMPLE_RATE));
            pos += n;
            if pos == chunk.len() {
                continue;
            }
        }
        if done && padding == 0 {
            return Ok(());
        }
        if now - last > 2 * clock.hz {
            return Err("The default playback device stopped advancing.".into());
        }
        clock.pause(now + clock.hz / 250);
    }
}

pub(super) fn monitor(
    samples: &[f32],
    device: &str,
    reference: bool,
    cancelled: impl Fn() -> bool,
) -> Result<(), String> {
    let mut output = Output::new(device, 1, 30)?;
    let mut outbound = tap::Outbound::default();
    let clock = Clock::new();
    let mut pos = 0;
    let mut last = qpc_now();
    loop {
        if cancelled() {
            return Err("Playback cancelled.".into());
        }
        let n = output.write(samples.len() - pos, |out| {
            for (to, from) in out.iter_mut().zip(&samples[pos..]) {
                *to = sanitize(*from);
            }
        })?;
        let now = qpc_now();
        let padding = output.padding()?;
        if n > 0 {
            last = now;
            if reference {
                outbound.offer(&samples[pos..pos + n], now + duration(padding, SAMPLE_RATE));
            }
            pos += n;
        }
        if pos == samples.len() && padding == 0 {
            return Ok(());
        }
        if now - last > 2 * clock.hz {
            return Err("The selected playback device stopped advancing.".into());
        }
        clock.pause(now + clock.hz / 250);
    }
}

/// Maintain 120 ms of bounded lead. Do not flood the destination after a
/// scheduler stall; restart from a fresh deadline after a missed window.
struct Pace<'a, F: Fn() -> bool> {
    clock: Clock,
    cancelled: &'a F,
    next: i64,
    lead: i64,
}
impl<'a, F: Fn() -> bool> Pace<'a, F> {
    fn new(cancelled: &'a F) -> Self {
        Self {
            clock: Clock::new(),
            cancelled,
            next: qpc_now(),
            lead: duration(120 * 48, SAMPLE_RATE),
        }
    }
    fn block(&mut self, len: usize) -> Result<(), String> {
        if (self.cancelled)() {
            return Err("Playback cancelled.".into());
        }
        self.next = self.next.max(qpc_now()) + duration(len, SAMPLE_RATE);
        self.clock.until(self.next - self.lead, self.cancelled)
    }
    fn drain(&self, mut complete: impl FnMut() -> Result<bool, String>) -> Result<(), String> {
        self.clock.until(self.next, self.cancelled)?;
        let stop = qpc_now() + self.clock.hz;
        while !complete()? {
            if qpc_now() > stop {
                return Err("The audio destination stopped accepting samples.".into());
            }
            self.clock
                .until(qpc_now() + self.clock.hz / 250, self.cancelled)?;
        }
        Ok(())
    }
}
fn xbox(samples: &[f32], cancelled: impl Fn() -> bool) -> Result<(), String> {
    let mut route = Xbox::new(false, &cancelled)?;
    let clock = Clock::new();
    let deadline = qpc_now() + clock.hz * 12;
    while !route.ready()? {
        if qpc_now() > deadline {
            return Err("The Xbox did not open chat audio in time.".into());
        }
        clock.until(qpc_now() + clock.hz / 50, &cancelled)?;
    }
    let mut pace = Pace::new(&cancelled);
    for chunk in samples.chunks(FRAME) {
        pace.block(FRAME)?;
        let mut block = [0.; FRAME];
        block[..chunk.len()].copy_from_slice(chunk);
        if !route.ready()? || !route.push(&block) {
            return Err("The Xbox player stopped accepting speech.".into());
        }
    }
    pace.drain(|| route.drained())
}
fn virtual_mic(samples: &[f32], cancelled: impl Fn() -> bool) -> Result<(), String> {
    let mut pipe = Pipe::open(120, &cancelled)?;
    let mut pace = Pace::new(&cancelled);
    // Apps need a moment to notice the USB endpoint. Keep it attached for
    // the final 250 ms, including the host's buffered samples.
    let quiet = [0.; BLOCK];
    for chunk in std::iter::repeat_n(&quiet[..], 50)
        .chain(samples.chunks(BLOCK))
        .chain(std::iter::repeat_n(&quiet[..], 25))
    {
        let mut block = [0.; BLOCK];
        block[..chunk.len()].copy_from_slice(chunk);
        pace.block(BLOCK)?;
        if !pipe.push(&block)? {
            return Err("The virtual microphone fell behind.".into());
        }
    }
    pace.drain(|| {
        pipe.check()?;
        Ok(pipe.drained())
    })
}
