//! Physical microphone -> bounded 20 ms PCM frames -> one local recognition worker.
//! A stall terminates listening. No thread can silently re-arm after a context change.
use super::{
    POLL,
    acoustic::{Analyzer, FRAME, Frame, Segmenter, Template},
    host,
    process::Worker,
    response, settings, wire,
};
use crate::{
    abi::ffi_guard,
    audio::capture::Capture,
    control::{
        bus::Port,
        voice::{Observation, Settings, Slot},
    },
    d3d12::{qpc_frequency, qpc_now},
    engine::{engine, invalid, state},
    platform::Apartment,
};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicBool, AtomicU64, Ordering::*},
        mpsc::{self, Receiver, RecvTimeoutError, SyncSender},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Config {
    ticket: u64,
    device: String,
    settings: Settings,
    language: u16,
    learning: bool,
    generation: i64,
}

#[derive(Default)]
struct Shared {
    stop: AtomicBool,
    ready: AtomicBool,
    done: AtomicBool,
    slot: OnceLock<Arc<Slot>>,
    learned: OnceLock<Template>,
    error: OnceLock<String>,
    captured: AtomicU64,
    recognized: AtomicU64,
    rejected: AtomicU64,
}
impl Shared {
    fn stopped(&self) -> bool {
        self.stop.load(Acquire) || self.slot.get().is_some_and(|s| !s.active())
    }
    fn cancel(&self) {
        self.stop.store(true, Release);
        if let Some(slot) = self.slot.get() {
            slot.cancel();
        }
    }
    fn fail(&self, message: String) {
        if !self.stopped() {
            let _ = self.error.set(message);
        }
        self.cancel();
    }
    fn status(&self, learning: bool) -> Value {
        let running = !self.stopped();
        let message = if self.learned.get().is_some() {
            "Personal sound template captured locally."
        } else if !running {
            "Local command capture stopped. Restart explicitly."
        } else if !self.ready.load(Acquire) {
            "Starting the local recognizer."
        } else {
            "Listening locally. No audio is transmitted."
        };
        json!({"recognition":{"running":running,"learning":learning,"ready":self.ready.load(Acquire),
            "message":message,"error":self.error.get(),"capturedFrames":self.captured.load(Relaxed),
            "recognized":self.recognized.load(Relaxed),"rejected":self.rejected.load(Relaxed)},
            "output":self.slot.get().map(|s|s.status(qpc_frequency())),"learned":self.learned.get(),"done":self.done.load(Acquire)})
    }
}
struct Session {
    ticket: u64,
    learning: bool,
    shared: Arc<Shared>,
    thread: JoinHandle<()>,
}
static CURRENT: Mutex<Option<Session>> = Mutex::new(None);

struct Phrases {
    worker: Worker,
    indices: Vec<usize>,
}
impl Phrases {
    fn open(cfg: &Settings, language: u16, shared: &Shared) -> Result<Option<Self>, String> {
        let mut phrases = Vec::new();
        let mut indices = Vec::new();
        for (i, binding) in cfg.bindings.iter().enumerate() {
            if binding.phrase.is_empty() {
                continue;
            }
            phrases.push(binding.phrase.clone());
            indices.push(i);
        }
        if phrases.is_empty() {
            return Ok(None);
        }
        let id = cfg.recognizer_id.clone();
        if id.is_empty() || language == 0 {
            return Err("Select an installed speech recognizer.".into());
        }
        let mut worker = Worker::spawn(&host("--studio-recognize-v1")?)?;
        worker.request(
            Duration::from_secs(9),
            || shared.stopped(),
            move |input, output| {
                wire::text(input, &id)?;
                wire::number(input, i32::from(language))?;
                wire::number(input, phrases.len() as i32)?;
                for phrase in phrases {
                    wire::text(input, &phrase)?;
                }
                wire::flush(input)?;
                if wire::integer(output)? != 1 {
                    return Err("Cannot load the configured phrase grammar.".into());
                }
                Ok(())
            },
        )?;
        Ok(Some(Self { worker, indices }))
    }
    fn read(&mut self, samples: &[i16], shared: &Shared) -> Result<Option<(usize, f64)>, String> {
        let pcm = samples.to_owned();
        let (index, confidence) = self.worker.request(
            Duration::from_secs(2),
            || shared.stopped(),
            move |input, output| {
                wire::number(input, pcm.len() as i32)?;
                wire::write_i16(input, &pcm)?;
                wire::flush(input)?;
                let index = wire::integer(output)?;
                let mut bytes = [0; 4];
                wire::read(output, &mut bytes)?;
                Ok((index, f64::from(f32::from_le_bytes(bytes))))
            },
        )?;
        if index == -1 {
            return Ok(None);
        }
        let index = *self
            .indices
            .get(index as usize)
            .ok_or("Invalid phrase result.")?;
        Ok(Some((index, confidence)))
    }
}

// The first capture packet may report a discontinuity during WASAPI startup.
// Once any samples have arrived, a gap must not splice together a command.
struct Frames {
    pcm: [i16; FRAME],
    count: usize,
    last: i64,
    gaps: Option<u64>,
}
impl Frames {
    fn new() -> Self {
        Self {
            pcm: [0; FRAME],
            count: 0,
            last: 0,
            gaps: None,
        }
    }

    fn continuous(&self, gaps: u64) -> Result<(), String> {
        if self.gaps.is_some_and(|prior| prior != gaps) {
            return Err(
                "The command microphone was interrupted. Restart listening explicitly.".into(),
            );
        }
        Ok(())
    }

    fn append(
        &mut self,
        samples: &[i16],
        end: i64,
        gaps: u64,
        hz: i64,
        tx: &SyncSender<Frame>,
        shared: &Shared,
    ) -> Result<(), String> {
        self.continuous(gaps)?;
        self.gaps = Some(gaps);
        let mut at = 0;
        while at < samples.len() {
            let n = (samples.len() - at).min(FRAME - self.count);
            self.pcm[self.count..self.count + n].copy_from_slice(&samples[at..at + n]);
            self.count += n;
            at += n;
            if self.count == FRAME {
                let ticks = end - (samples.len() - at) as i64 * hz / 16000;
                if ticks <= self.last
                    || tx.try_send(Frame { samples: self.pcm, at: ticks }).is_err()
                {
                    return Err(
                        "Recognition fell behind the microphone. Restart listening explicitly.".into(),
                    );
                }
                self.last = ticks;
                self.count = 0;
                shared.captured.fetch_add(1, Relaxed);
            }
        }
        Ok(())
    }
}

fn capture(device: &str, shared: &Shared, tx: SyncSender<Frame>, hz: i64) -> Result<(), String> {
    let _mta = Apartment::mta().ok_or("Cannot initialize microphone access.")?;
    let mut capture = Capture::mic16(device)?;
    let mut frames = Frames::new();
    let mut deadline = Instant::now();
    shared.ready.store(true, Release);
    while !shared.stopped() {
        capture.read(|samples, end, gaps| {
            deadline = Instant::now();
            frames.append(samples, end, gaps, hz, &tx, shared)
        })?;
        // A rejected packet can finish the drain without a PCM callback.
        frames.continuous(capture.discontinuities())?;
        if deadline.elapsed() > Duration::from_secs(2) {
            return Err("The microphone stopped returning samples.".into());
        }
        thread::sleep(POLL);
    }
    Ok(())
}

fn recognize(
    rx: Receiver<Frame>,
    shared: &Shared,
    mut phrases: Option<Phrases>,
    settings: &Settings,
    generation: i64,
    learning: bool,
    hz: i64,
) -> Result<(), String> {
    let mut analyzer = Analyzer::new();
    let mut segmenter = Segmenter::new(settings.minimum_rms);
    let started = Instant::now();
    while !shared.stopped() {
        if learning && started.elapsed() >= Duration::from_secs(10) {
            return Err("Personal sound recording timed out.".into());
        }
        let frame = match rx.recv_timeout(Duration::from_millis(25)) {
            Ok(f) => f,
            Err(RecvTimeoutError::Timeout) => continue,
            Err(RecvTimeoutError::Disconnected) => {
                return Err("The command microphone stopped.".into());
            }
        };
        let now = qpc_now();
        if frame.at > now || now - frame.at > hz / 4 {
            return Err("Microphone audio became stale. Restart listening explicitly.".into());
        }
        let Some(utterance) = segmenter.push(frame) else {
            continue;
        };
        let candidate = analyzer.extract(utterance.pcm);
        if learning {
            if !shared.stopped() {
                let _ = shared.learned.set(candidate.clone());
            }
            return Ok(());
        }
        let mut matched = settings.best(candidate);
        if matched.is_none()
            && let Some(phrases) = phrases.as_mut()
        {
            matched = phrases.read(utterance.pcm, shared)?;
        }
        let recognized = qpc_now();
        if let Some((index, confidence)) = matched
            && !shared.stopped()
            && let Some(slot) = shared.slot.get()
            && slot.enqueue(
                generation,
                Observation {
                    index,
                    confidence,
                    onset: (utterance.onset - hz / 50).max(0),
                    end: utterance.end,
                    recognized,
                },
                qpc_now(),
                hz,
            )
        {
            shared.recognized.fetch_add(1, Relaxed);
        } else {
            shared.rejected.fetch_add(1, Relaxed);
        }
    }
    Ok(())
}

fn run(cfg: Config, port: Option<(Arc<Port>, u64)>, shared: &Arc<Shared>) -> Result<(), String> {
    let hz = qpc_frequency();
    let settings = Arc::new(cfg.settings);
    if let Some((port, epoch)) = port {
        let slot = Slot::claim(
            &port,
            epoch,
            cfg.ticket,
            cfg.generation,
            settings.clone(),
            || shared.stopped(),
        )?;
        if shared.stopped() {
            slot.cancel();
            return Ok(());
        }
        let _ = shared.slot.set(slot);
    }
    if shared.stopped() {
        return Ok(());
    }
    let phrases = if cfg.learning {
        None
    } else {
        Phrases::open(&settings, cfg.language, shared)?
    };
    if shared.stopped() {
        return Ok(());
    }
    let (tx, rx) = mpsc::sync_channel(25);
    let owner = shared.clone();
    let reader = thread::Builder::new()
        .name("ar-command-mic".into())
        .spawn(move || {
            if let Err(error) = capture(&cfg.device, &owner, tx, hz) {
                owner.fail(error);
            }
        })
        .map_err(|_| "Cannot start the command microphone.")?;
    let result = recognize(
        rx,
        shared,
        phrases,
        &settings,
        cfg.generation,
        cfg.learning,
        hz,
    );
    if let Err(error) = result {
        shared.fail(error);
    }
    shared.cancel();
    let _ = reader.join();
    Ok(())
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_voice_commands_v1(
    id: u64,
    owner: u64,
    data: *const u8,
    len: usize,
) -> i32 {
    ffi_guard(|| {
        let cfg: Config = unsafe { settings(data, len, 2 << 20) }?;
        if cfg.ticket == 0
            || cfg.device.is_empty()
            || cfg.device.len() > 4096
            || !cfg.settings.valid(cfg.learning)
        {
            return Err(invalid("voice commands or microphone"));
        }
        let port = if cfg.learning {
            None
        } else {
            let port = engine(id)?.port().clone();
            if cfg.generation <= 0 || port.generation != owner || !port.alive() {
                return Err(state("The voice controller session expired"));
            }
            let epoch = port.epoch.load(Acquire);
            Some((port, epoch))
        };
        let mut current = CURRENT
            .lock()
            .map_err(|_| state("Voice command capture unavailable"))?;
        if current.as_ref().is_some_and(|s| !s.thread.is_finished()) {
            return Err(state("Stop the previous voice listener first"));
        }
        if let Some(previous) = current.take() {
            let _ = previous.thread.join();
        }
        let ticket = cfg.ticket;
        let learning = cfg.learning;
        let shared = Arc::new(Shared::default());
        let running = shared.clone();
        let thread = thread::Builder::new()
            .name("ar-recognize".into())
            .spawn(move || {
                match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    run(cfg, port, &running)
                })) {
                    Ok(Ok(())) => (),
                    Ok(Err(error)) => running.fail(error),
                    Err(_) => running.fail("Local voice recognition stopped unexpectedly.".into()),
                }
                running.cancel();
                running.done.store(true, Release);
            })
            .map_err(|_| state("Cannot start voice recognition"))?;
        *current = Some(Session {
            ticket,
            learning,
            shared,
            thread,
        });
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_voice_status_v1(
    ticket: u64,
    out: *mut u8,
    size: usize,
    written: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let current = CURRENT
            .lock()
            .map_err(|_| state("Voice command capture unavailable"))?;
        let s = current
            .as_ref()
            .filter(|s| s.ticket == ticket)
            .ok_or_else(|| state("The voice listener expired"))?;
        let status = s.shared.status(s.learning);
        drop(current);
        unsafe { response(out, size, written, status) }
    })
}
#[unsafe(no_mangle)]
pub extern "C" fn ar_voice_stop_v1(ticket: u64) -> i32 {
    ffi_guard(|| {
        let current = CURRENT
            .lock()
            .map_err(|_| state("Voice command capture unavailable"))?;
        if let Some(session) = current.as_ref().filter(|s| s.ticket == ticket) {
            session.shared.cancel();
        }
        Ok(())
    })
}

#[cfg(test)]
mod checks {
    use super::*;

    #[test]
    fn microphone_gaps_and_backpressure_stop_before_a_command_can_be_spliced() {
        let shared = Shared::default();
        let (tx, rx) = mpsc::sync_channel(1);
        let mut frames = Frames::new();
        // Accept an initial device discontinuity. Neither half can be sent alone.
        frames.append(&[4; 160], 10, 1, 1000, &tx, &shared).unwrap();
        assert!(frames.append(&[9; 160], 20, 2, 1000, &tx, &shared).is_err());
        assert!(rx.try_recv().is_err());
        assert_eq!(shared.captured.load(Relaxed), 0);

        let mut frames = Frames::new();
        frames.append(&[4; 160], 10, 1, 1000, &tx, &shared).unwrap();
        let error = frames
            .append(&[7; 480], 40, 1, 1000, &tx, &shared)
            .unwrap_err();
        shared.fail(error);
        assert!(shared.stopped());
        assert!(shared.error.get().is_some());
        assert_eq!(shared.captured.load(Relaxed), 1);
        let only = rx.try_recv().unwrap();
        assert_eq!(only.at, 20);
        assert_eq!(&only.samples[..160], &[4; 160]);
        assert_eq!(&only.samples[160..], &[7; 160]);
        assert!(rx.try_recv().is_err());
    }
}
