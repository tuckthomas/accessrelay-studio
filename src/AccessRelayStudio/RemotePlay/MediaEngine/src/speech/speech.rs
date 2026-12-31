//! One active typed message. The local model stays warm for five minutes.
//! A finished clip is retained natively for replay. Only explicit saves copy it.
use super::{
    process::{Launch, Worker},
    rate::Filter,
    settings, wire,
};
use crate::{
    abi::ffi_guard,
    audio::playback,
    engine::{Error, invalid, state},
    platform::{Apartment, Handle},
};
use serde::Deserialize;
use std::{
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU32, Ordering::*},
        mpsc::{self, Receiver, RecvTimeoutError, SyncSender},
    },
    thread,
    time::Duration,
};
const MAX_SECONDS: usize = 300;
const LIMIT: Duration = Duration::from_secs(300);
const IDLE: u32 = 0;
const LOADING: u32 = 1;
const GENERATING: u32 = 2;
const SPEAKING: u32 = 3;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Config {
    mode: String,
    destination: String,
    output: String,
    #[serde(default)]
    launch: Option<Launch>,
    #[serde(default)]
    text: String,
}
struct Request {
    ticket: u64,
    stop: AtomicBool,
    ready: Handle,
    stage: AtomicU32,
    outcome: Mutex<Option<Result<(), String>>>,
}
impl Request {
    fn finish(&self, value: Result<(), String>) {
        *self.outcome.lock().unwrap() = Some(value);
        self.stage.store(IDLE, Release);
        self.ready.signal();
    }
}
struct Task {
    request: Arc<Request>,
    config: Config,
    samples: Option<Arc<Vec<f32>>>,
}
enum Message {
    Play(Task),
    Unload,
}
type Saved = Arc<Mutex<Option<Arc<Vec<f32>>>>>;
struct Manager {
    owner: u64,
    send: SyncSender<Message>,
    active: Option<Arc<Request>>,
    saved: Saved,
}
static SPEECH: Mutex<Option<Manager>> = Mutex::new(None);

fn synthesize(
    worker: &mut Worker,
    text: String,
    cancelled: impl Fn() -> bool,
) -> Result<Vec<f32>, String> {
    let (rate, samples) = worker.request(LIMIT, &cancelled, move |input, output| {
        wire::text(input, &text)?;
        wire::flush(input)?;
        let rate = wire::integer(output)?;
        if rate == 0 {
            let message = wire::string(output, 16384)?;
            return Err(message);
        }
        if !(8000..=192000).contains(&rate) {
            return Err("Invalid speech sample rate.".into());
        }
        let count = wire::length(output, rate as usize * MAX_SECONDS)?;
        if count == 0 {
            return Err("The model produced no speech.".into());
        }
        let mut samples = vec![0.; count];
        wire::read_f32(output, &mut samples)?;
        Ok((rate as usize, samples))
    })?;
    if rate == 48000 {
        return Ok(samples);
    }
    let filter = Filter::new(rate, 48000);
    let mut output = vec![0.; samples.len() * 48000 / rate];
    for (i, block) in output.chunks_mut(4800).enumerate() {
        if cancelled() {
            return Err("Speech stopped.".into());
        }
        filter.apply(&samples, i * 4800, block);
    }
    Ok(output)
}
fn play(task: Task, cache: &mut Option<(Launch, Worker)>, saved: &Saved) -> Result<(), String> {
    let Task {
        request,
        config,
        samples,
    } = task;
    let cancelled = || request.stop.load(Acquire);
    if cancelled() {
        return Err("Speech stopped.".into());
    }
    let clip = if let Some(launch) = config.launch {
        let reusable = cache
            .as_mut()
            .is_some_and(|(old, worker)| *old == launch && worker.alive());
        if !reusable {
            cache.take();
            let worker = Worker::open(&launch, LIMIT, cancelled)?;
            *cache = Some((launch, worker));
        }
        request.stage.store(GENERATING, Release);
        let worker = &mut cache.as_mut().unwrap().1;
        Arc::new(synthesize(worker, config.text, cancelled)?)
    } else {
        samples.ok_or("Speak a message first.")?
    };
    if cancelled() {
        return Err("Speech stopped.".into());
    }
    *saved.lock().unwrap() = Some(clip.clone());
    request.stage.store(SPEAKING, Release);
    let _mta = Apartment::mta().ok_or("Cannot initialize speech output.")?;
    playback::play(&clip, &config.destination, &config.output, cancelled)
}
fn run(rx: Receiver<Message>, saved: Saved) {
    let mut cache = None;
    loop {
        let message = if cache.is_some() {
            match rx.recv_timeout(LIMIT) {
                Ok(value) => value,
                Err(RecvTimeoutError::Timeout) => {
                    cache.take();
                    continue;
                }
                Err(RecvTimeoutError::Disconnected) => break,
            }
        } else if let Ok(message) = rx.recv() {
            message
        } else {
            break;
        };
        match message {
            Message::Unload => {
                cache.take();
            }
            Message::Play(task) => {
                let request = task.request.clone();
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    play(task, &mut cache, &saved)
                }))
                .unwrap_or_else(|_| Err("The speech worker stopped unexpectedly.".into()));
                if result.is_err() && request.stage.load(Acquire) != SPEAKING {
                    cache.take();
                }
                request.finish(result);
            }
        }
    }
}
impl Manager {
    fn open(owner: u64) -> Result<Self, Error> {
        let (send, rx) = mpsc::sync_channel(2);
        let saved = Saved::default();
        let output = saved.clone();
        thread::Builder::new()
            .name("ar-speech".into())
            .spawn(move || run(rx, output))
            .map_err(|_| state("Cannot start speech playback"))?;
        Ok(Self {
            owner,
            send,
            active: None,
            saved,
        })
    }
}
impl Drop for Manager {
    fn drop(&mut self) {
        if let Some(request) = self.active.take() {
            request.stop.store(true, Release);
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_speech_start_v1(
    owner: u64,
    ticket: u64,
    data: *const u8,
    len: usize,
    pcm: *const f32,
    count: usize,
) -> i32 {
    ffi_guard(|| {
        let config: Config = unsafe { settings(data, len, 128 * 1024) }?;
        if owner == 0
            || ticket == 0
            || !matches!(
                config.destination.as_str(),
                "headphones" | "virtual" | "xbox"
            )
            || config.output.contains('\0')
            || config.output.len() > 4096
        {
            return Err(invalid("speech destination"));
        }
        let mut current = SPEECH.lock().map_err(|_| state("Speech unavailable"))?;
        if current.as_ref().is_none_or(|s| s.owner != owner) {
            *current = Some(Manager::open(owner)?);
        }
        let manager = current.as_mut().unwrap();
        if manager.active.is_some() {
            return Err(state("Wait for the previous message to finish"));
        }
        let samples = match config.mode.as_str() {
            "speak"
                if !config.text.trim().is_empty()
                    && config.text.encode_utf16().count() <= 1000
                    && config
                        .launch
                        .as_ref()
                        .is_some_and(|l| l.args.first().is_some_and(|s| s == "--speak")) =>
            {
                None
            }
            "replay" if config.launch.is_none() => Some(
                manager
                    .saved
                    .lock()
                    .unwrap()
                    .clone()
                    .ok_or_else(|| state("Speak a message first."))?,
            ),
            "samples"
                if config.launch.is_none()
                    && !pcm.is_null()
                    && (1..=60 * 48000).contains(&count) =>
            {
                let data = unsafe { std::slice::from_raw_parts(pcm, count) };
                if data.iter().any(|x| !x.is_finite()) {
                    return Err(invalid("speech samples"));
                }
                Some(Arc::new(data.to_vec()))
            }
            _ => return Err(invalid("typed speech request")),
        };
        let request = Arc::new(Request {
            ticket,
            stop: AtomicBool::new(false),
            ready: Handle::event(true).ok_or_else(|| state("Speech event unavailable"))?,
            outcome: Mutex::new(None),
            stage: AtomicU32::new(LOADING),
        });
        manager
            .send
            .try_send(Message::Play(Task {
                request: request.clone(),
                config,
                samples,
            }))
            .map_err(|_| state("Speech worker busy"))?;
        manager.active = Some(request);
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub extern "C" fn ar_speech_wait_v1(owner: u64, ticket: u64) -> i32 {
    ffi_guard(|| {
        let request = SPEECH
            .lock()
            .map_err(|_| state("Speech unavailable"))?
            .as_ref()
            .filter(|m| m.owner == owner)
            .and_then(|m| m.active.clone())
            .filter(|r| r.ticket == ticket)
            .ok_or_else(|| state("Speech cancelled"))?;
        if !request.ready.wait(960_000) {
            request.stop.store(true, Release);
        }
        let mut current = SPEECH.lock().map_err(|_| state("Speech unavailable"))?;
        if let Some(m) = current.as_mut().filter(|m| {
            m.owner == owner && m.active.as_ref().is_some_and(|r| Arc::ptr_eq(&request, r))
        }) {
            m.active = None;
        }
        let result = request
            .outcome
            .lock()
            .map_err(|_| state("Speech stopped"))?
            .take()
            .ok_or_else(|| state("Speech timed out"))?;
        result.map_err(|e| state(&e))
    })
}
#[unsafe(no_mangle)]
pub extern "C" fn ar_speech_control_v1(owner: u64, ticket: u64, code: u32) -> i32 {
    ffi_guard(|| {
        let mut current = SPEECH.lock().map_err(|_| state("Speech unavailable"))?;
        let Some(m) = current.as_mut().filter(|m| m.owner == owner) else {
            return Ok(());
        };
        match code {
            1 => {
                if let Some(r) = m.active.as_ref().filter(|r| r.ticket == ticket) {
                    r.stop.store(true, Release);
                }
            }
            2 => {
                if m.active.is_none() {
                    let _ = m.send.try_send(Message::Unload);
                }
            }
            3 => {
                current.take();
            }
            _ => return Err(invalid("speech control")),
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_speech_read_v1(
    owner: u64,
    stage: *mut u32,
    out: *mut f32,
    capacity: usize,
    count: *mut usize,
) -> i32 {
    ffi_guard(|| {
        if stage.is_null() || count.is_null() {
            return Err(invalid("speech status buffer"));
        }
        let current = SPEECH.lock().map_err(|_| state("Speech unavailable"))?;
        let manager = current.as_ref().filter(|m| m.owner == owner);
        let status = manager
            .and_then(|m| m.active.as_ref())
            .map_or(IDLE, |r| r.stage.load(Acquire));
        let saved = manager.and_then(|m| m.saved.lock().ok()?.clone());
        drop(current);
        unsafe {
            stage.write(status);
            count.write(saved.as_ref().map_or(0, |s| s.len()));
            if capacity != 0 {
                let samples = saved.ok_or_else(|| state("Speak a message first."))?;
                if out.is_null() || samples.len() != capacity {
                    return Err(state("Speech changed during save."));
                }
                std::ptr::copy_nonoverlapping(samples.as_ptr(), out, samples.len());
            }
        }
        Ok(())
    })
}
