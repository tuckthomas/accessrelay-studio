//! Versioned voice control ABI. Opaque numeric identities are never recycled.
//! Control messages carry settings and device IDs; the UI receives only
//! low-rate measurements and completion states, never live microphone data.
use super::{
    dsp::{SAMPLES_MS, Settings},
    live, tap,
};
use crate::abi::{AR_ERR_INVALID_ARG, AR_ERR_STATE, ffi_guard};
use serde::Deserialize;
use serde_json::Value;
use std::{
    collections::HashMap,
    panic::{AssertUnwindSafe, catch_unwind},
    sync::{
        Arc, LazyLock, Mutex,
        atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering::*},
    },
    thread::{self, JoinHandle},
};

const MAX_REQUEST: usize = 128 * 1024;
const STOPPED: u32 = 0;
const STARTING: u32 = 1;
pub(super) const WAIT_ENDPOINT: u32 = 2;
pub(super) const RUNNING: u32 = 3;
pub(super) const FINISHING: u32 = 4;
pub(super) const PLAYING: u32 = 5;
const FAILED: u32 = 6;
const SWITCHING: u32 = 1;
const REPLACED: u32 = 2;
const REJECTED: u32 = 3;
const CANCELLED: u32 = 4;
static SESSIONS: LazyLock<Mutex<HashMap<u64, Arc<Session>>>> = LazyLock::new(Default::default);
type Failure = (i32, String);
pub(super) type Recording = Arc<Mutex<Option<Arc<Vec<f32>>>>>;

#[derive(Deserialize, Clone, Copy, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub(super) enum Route {
    Headphones,
    Virtual,
    Xbox,
    Record,
}

#[derive(Deserialize)]
#[serde(tag = "operation", rename_all = "camelCase", deny_unknown_fields)]
enum Command {
    Start {
        mic: String,
        output: String,
        route: Route,
        settings: Settings,
        model: Option<Value>,
    },
    Replay {
        output: String,
    },
    Stop,
    Finish,
    Attached,
    Update {
        settings: Settings,
    },
    Switch {
        ticket: u64,
        model: Value,
    },
    CancelSwitch {
        ticket: u64,
    },
}

pub(super) struct Start {
    pub mic: String,
    pub output: String,
    pub route: Route,
    pub settings: Settings,
    pub model: Option<Value>,
}
enum Action {
    Start(Start),
    Replay(String),
}

#[derive(Default, Clone, Copy)]
pub(super) struct Meters {
    pub updated: i64,
    pub dropped: u64,
    pub underflows: u64,
    pub late: u64,
    pub discontinuities: u64,
    pub buffered_ms: u32,
    pub recorded_ms: u32,
    pub input: f32,
    pub output: f32,
}
#[repr(C)]
#[derive(Default)]
pub struct VoiceSnapshot {
    generation: u64,
    updated: i64,
    dropped: u64,
    underflows: u64,
    late: u64,
    discontinuities: u64,
    ticket: u64,
    phase: u32,
    switch_phase: u32,
    flags: u32,
    recorded_ms: u32,
    buffered_ms: u32,
    input_peak: f32,
    output_peak: f32,
    message_len: u32,
}
#[derive(Clone, Copy)]
pub(super) struct Parameters {
    pub settings: Settings,
    pub revision: u64,
    pub boundary: u64,
}
pub(super) struct State {
    generation: u64,
    route: Option<Route>,
    phase: AtomicU32,
    stop: AtomicBool,
    pub finish: AtomicBool,
    pub attached: AtomicBool,
    pub muted: AtomicBool,
    parameters: Mutex<Parameters>,
    revision: AtomicU64,
    next: Mutex<Option<(u64, Value)>>,
    ticket: AtomicU64,
    switch: AtomicU32,
    meters: Mutex<Meters>,
    error: Mutex<Option<String>>,
}
impl State {
    fn new(generation: u64, route: Option<Route>, settings: Settings) -> Self {
        Self {
            generation,
            route,
            phase: STARTING.into(),
            stop: false.into(),
            finish: false.into(),
            attached: false.into(),
            muted: settings.muted.into(),
            parameters: Mutex::new(Parameters {
                settings,
                revision: 0,
                boundary: 0,
            }),
            revision: 0.into(),
            next: Mutex::new(None),
            ticket: 0.into(),
            switch: 0.into(),
            meters: Mutex::new(Meters::default()),
            error: Mutex::new(None),
        }
    }
    pub fn stopped(&self) -> bool {
        self.stop.load(Acquire)
    }
    pub fn phase(&self, value: u32) {
        self.phase.store(value, Release);
    }
    pub fn meters(&self, meters: Meters) {
        if let Ok(mut m) = self.meters.try_lock() {
            *m = meters;
        }
    }
    pub fn parameters(&self, revision: u64) -> Option<Parameters> {
        if self.revision.load(Acquire) == revision {
            return None;
        }
        self.parameters.try_lock().ok().map(|p| *p)
    }
    pub fn replacement(&self) -> Option<(u64, Value)> {
        if self.switch.load(Acquire) != SWITCHING {
            return None;
        }
        self.next.try_lock().ok()?.take()
    }
    pub fn warming(&self, ticket: u64) -> bool {
        !self.stopped()
            && self.ticket.load(Acquire) == ticket
            && self.switch.load(Acquire) == SWITCHING
    }
    pub fn commit(&self, ticket: u64) -> bool {
        let Ok(_guard) = self.next.lock() else {
            return false;
        };
        if self.stopped() || self.ticket.load(Acquire) != ticket {
            return false;
        }
        self.switch
            .compare_exchange(SWITCHING, REPLACED, AcqRel, Acquire)
            .is_ok()
    }
    pub fn reject(&self, ticket: u64, reason: String) {
        if let Ok(mut next) = self.next.lock() {
            if self.warming(ticket) {
                *next = None;
                if let Ok(mut error) = self.error.lock() {
                    *error = Some(reason);
                }
                self.switch.store(REJECTED, Release);
            }
        }
    }
    fn complete(&self, result: Result<(), String>) {
        if !self.stopped()
            && let Err(error) = result
        {
            if let Ok(mut e) = self.error.lock() {
                *e = Some(error);
            }
            self.phase(FAILED);
        } else {
            self.phase(STOPPED);
        }
    }
    fn command(&self, cmd: Command) -> Result<(), String> {
        let phase = self.phase.load(Acquire);
        match cmd {
            Command::Stop => {
                self.stop.store(true, Release);
            }
            Command::Finish
                if self.route == Some(Route::Record)
                    && matches!(phase, RUNNING | FINISHING | STOPPED | FAILED) =>
            {
                self.finish.store(true, Release);
            }
            Command::Attached if phase == WAIT_ENDPOINT => {
                self.attached.store(true, Release);
            }
            Command::Update { settings }
                if settings.valid()
                    && self.route.is_some()
                    && matches!(phase, STARTING | WAIT_ENDPOINT | RUNNING) =>
            {
                let mut p = self
                    .parameters
                    .lock()
                    .map_err(|_| "Cannot update voice settings.")?;
                if p.settings.muted != settings.muted {
                    p.boundary += 1;
                }
                p.settings = settings;
                p.revision += 1;
                self.muted.store(settings.muted, Release);
                self.revision.store(p.revision, Release);
            }
            Command::Switch { ticket, model }
                if phase == RUNNING
                    && matches!(self.route, Some(Route::Virtual | Route::Xbox))
                    && ticket > 0
                    && model.is_object() =>
            {
                let mut next = self
                    .next
                    .lock()
                    .map_err(|_| "Profile change unavailable.")?;
                if self.switch.load(Acquire) == SWITCHING || self.ticket.load(Acquire) >= ticket {
                    return Err("A profile change is in progress or the request expired.".into());
                }
                *next = Some((ticket, model));
                if let Ok(mut e) = self.error.lock() {
                    *e = None;
                }
                self.ticket.store(ticket, Release);
                self.switch.store(SWITCHING, Release);
            }
            Command::CancelSwitch { ticket } if ticket == self.ticket.load(Acquire) => {
                let mut next = self
                    .next
                    .lock()
                    .map_err(|_| "Profile change unavailable.")?;
                if self
                    .switch
                    .compare_exchange(SWITCHING, CANCELLED, AcqRel, Acquire)
                    .is_ok()
                {
                    *next = None;
                }
            }
            _ => {
                return Err(
                    "The selected voice action is unavailable or its parameters are invalid."
                        .into(),
                );
            }
        }
        Ok(())
    }
}

struct Job {
    state: Arc<State>,
    thread: JoinHandle<()>,
}
impl Job {
    fn cancel(&self) {
        self.state.stop.store(true, Release);
        self.thread.thread().unpark();
    }
}
#[derive(Default)]
struct Slot {
    job: Option<Job>,
    closed: bool,
}
#[derive(Default)]
struct Session {
    slot: Mutex<Slot>,
    recording: Recording,
}

impl Session {
    fn start(&self, slot: &mut Slot, generation: u64, action: Action) -> Result<(), String> {
        if generation == 0
            || slot
                .job
                .as_ref()
                .is_some_and(|j| generation <= j.state.generation)
        {
            return Err("Stale audio generation.".into());
        }
        if let Some(job) = &slot.job {
            if job.state.route.is_some()
                && !job.state.stopped()
                && !matches!(job.state.phase.load(Acquire), STOPPED | FAILED)
            {
                return Err("Stop the current voice session before starting a new one.".into());
            }
        }
        let state = match &action {
            Action::Start(c) => {
                if !c.settings.valid()
                    || c.mic.is_empty()
                    || c.mic.len() > 4096
                    || c.output.len() > 4096
                    || c.model.as_ref().is_some_and(|m| !m.is_object())
                {
                    return Err("Invalid voice settings or microphone selection.".into());
                }
                Arc::new(State::new(generation, Some(c.route), c.settings))
            }
            Action::Replay(output) => {
                if output.len() > 4096
                    || self
                        .recording
                        .lock()
                        .map_err(|_| "Voice take unavailable.")?
                        .is_none()
                {
                    return Err("Record your voice before playing it back.".into());
                }
                Arc::new(State::new(generation, None, Settings::default()))
            }
        };
        // Only the successor waits for teardown. A UI stop never waits for
        // a device or child process, and a new writer cannot overtake it.
        let (handoff, prior) = std::sync::mpsc::sync_channel::<Option<Job>>(1);
        let worker = state.clone();
        let take = self.recording.clone();
        let handle = thread::Builder::new()
            .name("ar-voice-session".into())
            .spawn(move || {
                if let Ok(Some(old)) = prior.recv() {
                    let _ = old.thread.join();
                }
                let result = catch_unwind(AssertUnwindSafe(|| {
                    if worker.stopped() {
                        return Ok(());
                    }
                    let _mta = crate::platform::Apartment::mta()
                        .ok_or("Cannot initialize Windows audio.")?;
                    match action {
                        Action::Start(c) => live::run(&worker, &take, c),
                        Action::Replay(output) => {
                            let samples = take
                                .lock()
                                .map_err(|_| "Voice take unavailable.")?
                                .clone()
                                .ok_or("Record your voice first.")?;
                            worker.phase(PLAYING);
                            super::playback::monitor(&samples, &output, false, || worker.stopped())
                        }
                    }
                }))
                .unwrap_or_else(|_| Err("Voice worker stopped unexpectedly.".into()));
                worker.complete(result);
            })
            .map_err(|e| format!("Cannot start the voice worker ({e})."))?;
        // Transfer the old owner only after successful thread creation.
        let old = slot.job.take();
        if let Some(job) = &old {
            job.cancel();
        }
        let _ = handoff.send(old);
        slot.job = Some(Job {
            state,
            thread: handle,
        });
        Ok(())
    }
    fn command(&self, generation: u64, cmd: Command) -> Result<(), String> {
        let mut slot = self.slot.lock().map_err(|_| "Audio session unavailable.")?;
        if slot.closed {
            return Err("Audio session closed.".into());
        }
        match cmd {
            Command::Start {
                mic,
                output,
                route,
                settings,
                model,
            } => self.start(
                &mut slot,
                generation,
                Action::Start(Start {
                    mic,
                    output,
                    route,
                    settings,
                    model,
                }),
            ),
            Command::Replay { output } => self.start(&mut slot, generation, Action::Replay(output)),
            cmd => {
                let job = slot
                    .job
                    .as_ref()
                    .filter(|job| job.state.generation == generation)
                    .ok_or("Stale audio generation.")?;
                job.state.command(cmd)?;
                job.thread.thread().unpark();
                Ok(())
            }
        }
    }
    fn snapshot(&self, generation: u64, reason: &mut [u8]) -> Result<VoiceSnapshot, String> {
        let slot = self.slot.lock().map_err(|_| "Audio session unavailable.")?;
        let state = &slot
            .job
            .as_ref()
            .filter(|job| job.state.generation == generation)
            .ok_or("Stale audio generation.")?
            .state;
        let phase = state.phase.load(Acquire);
        let switch_phase = state.switch.load(Acquire);
        let recording = state.route == Some(Route::Record) && matches!(phase, RUNNING | FINISHING);
        let saved = self
            .recording
            .lock()
            .map_err(|_| "Voice take unavailable.")?
            .as_ref()
            .map(|x| x.len());
        let meters = *state
            .meters
            .lock()
            .map_err(|_| "Audio measurements unavailable.")?;
        let mut count = 0;
        if (phase == FAILED || switch_phase == REJECTED)
            && let Ok(error) = state.error.lock()
            && let Some(text) = error.as_ref()
        {
            count = reason.len().min(text.len());
            while count > 0 && !text.is_char_boundary(count) {
                count -= 1;
            }
            reason[..count].copy_from_slice(&text.as_bytes()[..count]);
        }
        Ok(VoiceSnapshot {
            generation,
            updated: meters.updated,
            dropped: meters.dropped,
            underflows: meters.underflows,
            late: meters.late,
            discontinuities: meters.discontinuities,
            ticket: state.ticket.load(Acquire),
            phase,
            switch_phase,
            flags: u32::from(recording) | (u32::from(saved.is_some()) << 1),
            recorded_ms: if recording {
                meters.recorded_ms
            } else {
                (saved.unwrap_or_default() / SAMPLES_MS) as u32
            },
            buffered_ms: meters.buffered_ms,
            input_peak: meters.input,
            output_peak: meters.output,
            message_len: count as u32,
        })
    }
    fn close(&self) {
        let Ok(mut slot) = self.slot.lock() else {
            return;
        };
        slot.closed = true;
        if let Some(job) = slot.job.take() {
            job.cancel();
            drop(slot);
            let _ = job.thread.join();
        }
    }
}

fn registry() -> Result<std::sync::MutexGuard<'static, HashMap<u64, Arc<Session>>>, Failure> {
    SESSIONS
        .lock()
        .map_err(|_| (AR_ERR_STATE, "Audio registry unavailable.".into()))
}
fn session(id: u64) -> Result<Arc<Session>, Failure> {
    registry()?
        .get(&id)
        .cloned()
        .ok_or_else(|| (AR_ERR_STATE, "Audio session closed.".into()))
}

/// # Safety
/// `id` must point to one writable u64 owned by the caller.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_audio_open_v1(id: *mut u64) -> i32 {
    ffi_guard(|| {
        if id.is_null() {
            return Err((AR_ERR_INVALID_ARG, "Audio handle output is null.".into()));
        }
        let key = tap::generation();
        registry()?.insert(key, Arc::new(Session::default()));
        unsafe { id.write(key) };
        Ok(())
    })
}
/// # Safety
/// The caller keeps `len` bytes of UTF-8 JSON readable until return.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_audio_apply_v1(
    id: u64,
    generation: u64,
    data: *const u8,
    len: usize,
) -> i32 {
    ffi_guard(|| {
        if data.is_null() || len == 0 || len > MAX_REQUEST {
            return Err((AR_ERR_INVALID_ARG, "Invalid audio command size.".into()));
        }
        let bytes = unsafe { std::slice::from_raw_parts(data, len) };
        let cmd = serde_json::from_slice(bytes)
            .map_err(|_| (AR_ERR_INVALID_ARG, "Invalid audio command.".into()))?;
        session(id)?
            .command(generation, cmd)
            .map_err(|e| (AR_ERR_STATE, e))
    })
}
/// # Safety
/// `out` and the `cap` bytes at `message` must be disjoint writable storage.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_audio_status_v1(
    id: u64,
    generation: u64,
    out: *mut VoiceSnapshot,
    size: usize,
    message: *mut u8,
    cap: usize,
) -> i32 {
    ffi_guard(|| {
        if out.is_null()
            || size != size_of::<VoiceSnapshot>()
            || message.is_null()
            || cap == 0
            || cap > 4096
        {
            return Err((AR_ERR_INVALID_ARG, "Invalid audio status buffers.".into()));
        }
        let buffer = unsafe { std::slice::from_raw_parts_mut(message, cap) };
        let snapshot = session(id)?
            .snapshot(generation, buffer)
            .map_err(|e| (AR_ERR_STATE, e))?;
        unsafe { out.write(snapshot) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_audio_close_v1(id: u64) -> i32 {
    ffi_guard(|| {
        let owned = registry()?.remove(&id);
        if let Some(session) = owned {
            session.close();
        }
        Ok(())
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn status_layout_and_control_generation_are_stable() {
        assert_eq!(size_of::<VoiceSnapshot>(), 88);
        let mut id = 0;
        assert_eq!(unsafe { ar_audio_open_v1(&mut id) }, crate::abi::AR_OK);
        let stop = br#"{"operation":"stop"}"#;
        assert_eq!(
            unsafe { ar_audio_apply_v1(id, 17, stop.as_ptr(), stop.len()) },
            AR_ERR_STATE
        );
        assert_eq!(ar_audio_close_v1(id), crate::abi::AR_OK);
        assert_eq!(
            unsafe { ar_audio_apply_v1(id, 17, stop.as_ptr(), stop.len()) },
            AR_ERR_STATE
        );
        assert_eq!(ar_audio_close_v1(id), crate::abi::AR_OK);
    }
    #[test]
    fn rapid_mute_and_unmute_still_force_a_barrier() {
        let state = State::new(1, Some(Route::Headphones), Settings::default());
        state.phase(RUNNING);
        for muted in [true, false] {
            state
                .command(Command::Update {
                    settings: Settings {
                        muted,
                        ..Default::default()
                    },
                })
                .unwrap();
        }
        let latest = state.parameters(0).unwrap();
        assert_eq!(latest.boundary, 2);
        assert!(!latest.settings.muted);
        assert!(state.parameters(latest.revision).is_none());
    }
    #[test]
    fn cancelled_profile_cannot_commit_over_a_new_ticket() {
        let state = State::new(2, Some(Route::Xbox), Settings::default());
        state.phase(RUNNING);
        let change = |ticket| Command::Switch {
            ticket,
            model: serde_json::json!({}),
        };
        state.command(change(1)).unwrap();
        assert_eq!(state.replacement().unwrap().0, 1);
        state.command(Command::CancelSwitch { ticket: 1 }).unwrap();
        state.command(change(2)).unwrap();
        assert!(!state.commit(1));
        assert!(state.commit(2));
        assert!(!state.commit(2));
    }
}
