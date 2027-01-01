//! Independent, asynchronous UI narration. One replaceable request, one local
//! voice, a bounded cache of completed focus labels, default multimedia output only.
use super::{host, process::Worker, response, settings, wav, wire};
use crate::{
    abi::ffi_guard,
    audio::playback,
    engine::{Error, invalid, state},
    platform::{Apartment, Handle},
};
use serde::Deserialize;
use serde_json::json;
use std::{
    cell::Cell,
    collections::VecDeque,
    io::Write,
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU64, Ordering::*},
        mpsc::{self, SyncSender, TrySendError},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use windows::Win32::System::{
    Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW,
        TH32CS_SNAPPROCESS,
    },
    RemoteDesktop::ProcessIdToSessionId,
};

const ON_DEMAND: u32 = 1;
const READY: u32 = 2;
const FOCUS: u32 = 0;
const STATUS: u32 = 1;
const PREVIEW: u32 = 2;
const INTERRUPT: u32 = 3;
const PAUSE: u32 = 4;
const CLOSE: u32 = 5;
const MAX: usize = 24000 * 30;
const CACHE: usize = 24000 * 3;
const FAILED: &str =
    "Studio could not play narration. Check your speakers and voice, then try Preview.";

#[derive(Clone, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Config {
    mode: u32,
    voice: String,
    volume: u32,
    rate: i32,
    read_focus: bool,
    read_status: bool,
    root: PathBuf,
    resume: bool,
}
impl Config {
    fn profile(&self) -> Option<&str> {
        self.voice.strip_prefix("pocket:profile:").filter(|id| {
            id.len() == 32
                && id.bytes().all(|b| b.is_ascii_hexdigit())
                && !id.bytes().all(|b| b == b'0')
        })
    }
    fn valid(&self) -> bool {
        matches!(self.mode, ON_DEMAND | READY)
            && self.root.is_absolute()
            && (1..=100).contains(&self.volume)
            && (-5..=5).contains(&self.rate)
            && (self.read_focus || self.read_status)
            && self.voice.encode_utf16().count() <= 160
            && !self.voice.chars().any(char::is_control)
            && (matches!(
                self.voice.as_str(),
                "windows" | "kitten:jasper" | "kitten:luna"
            ) || self
                .voice
                .strip_prefix("windows:")
                .is_some_and(|s| !s.trim().is_empty())
                || self.profile().is_some())
    }
}
fn narrator_running() -> bool {
    // Narrator does not set SPI_GETSCREENREADER. Inspect only the current session.
    // If process enumeration is unavailable, leave speech to the screen reader.
    unsafe {
        let mut session = 0;
        if ProcessIdToSessionId(std::process::id(), &mut session).is_err() {
            return true;
        }
        let Ok(snapshot) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else {
            return true;
        };
        let _handle = Handle(snapshot.0 as isize);
        let mut item = PROCESSENTRY32W {
            dwSize: size_of::<PROCESSENTRY32W>() as u32,
            ..Default::default()
        };
        if Process32FirstW(snapshot, &mut item).is_err() {
            return true;
        }
        loop {
            let n = item
                .szExeFile
                .iter()
                .position(|c| *c == 0)
                .unwrap_or(item.szExeFile.len());
            if n == 12
                && String::from_utf16_lossy(&item.szExeFile[..n])
                    .eq_ignore_ascii_case("Narrator.exe")
            {
                let mut owner = 0;
                if ProcessIdToSessionId(item.th32ProcessID, &mut owner).is_ok() && owner == session
                {
                    return true;
                }
            }
            if Process32NextW(snapshot, &mut item).is_err() {
                break;
            }
        }
    }
    false
}
struct Request {
    version: u64,
    voice: u64,
    cue: u32,
    text: Option<String>,
    config: Config,
    paused: bool,
}
struct Pending {
    settings: Config,
    next: Option<Request>,
    paused: bool,
    status: &'static str,
    error: Option<String>,
}
struct Shared {
    closed: AtomicBool,
    version: AtomicU64,
    voice: AtomicU64,
    wake: Handle,
    pending: Mutex<Pending>,
}
impl Shared {
    fn queue(&self, p: &mut Pending, cue: u32, text: Option<String>) {
        let version = self.version.fetch_add(1, AcqRel) + 1;
        p.next = Some(Request {
            version,
            cue,
            text,
            config: p.settings.clone(),
            paused: p.paused,
            voice: self.voice.load(Acquire),
        });
        self.wake.signal();
    }
    fn stale(&self, version: u64) -> bool {
        self.closed.load(Acquire) || self.version.load(Acquire) != version
    }
    fn status(&self, version: u64, status: &'static str, error: Option<String>) {
        let mut p = self.pending.lock().unwrap();
        if !self.stale(version) {
            p.status = status;
            p.error = error;
        }
    }
}
struct Narrator {
    ticket: u64,
    shared: Arc<Shared>,
    thread: Option<JoinHandle<()>>,
}
static CURRENT: Mutex<Option<Narrator>> = Mutex::new(None);
impl Narrator {
    fn new(ticket: u64, settings: Config) -> Result<Self, Error> {
        let shared = Arc::new(Shared {
            closed: AtomicBool::new(false),
            version: AtomicU64::new(0),
            voice: AtomicU64::new(1),
            wake: Handle::event(false).ok_or_else(|| state("Cannot create narration event"))?,
            pending: Mutex::new(Pending {
                settings,
                next: None,
                paused: false,
                status: "idle",
                error: None,
            }),
        });
        Ok(Self {
            ticket,
            shared,
            thread: None,
        })
    }
    fn queue(
        &mut self,
        cue: u32,
        text: Option<String>,
        config: Option<Config>,
    ) -> Result<(), Error> {
        let mut p = self
            .shared
            .pending
            .lock()
            .map_err(|_| state("Narration unavailable"))?;
        if let Some(cfg) = config {
            if cfg.resume {
                p.paused = false;
            }
            if cfg.voice != p.settings.voice
                || cfg.rate != p.settings.rate
                || cfg.root != p.settings.root
            {
                self.shared.voice.fetch_add(1, AcqRel);
            }
            p.settings = cfg;
            if p.paused {
                return Ok(());
            }
            p.status = if p.settings.mode == READY {
                "loading"
            } else {
                "idle"
            };
            p.error = None;
        } else if p.paused
            || (cue == FOCUS && !p.settings.read_focus)
            || (cue == STATUS && !p.settings.read_status)
        {
            return Ok(());
        }
        if cue == PAUSE {
            p.paused = true;
            p.status = "paused";
            p.error = None;
            self.shared.voice.fetch_add(1, AcqRel);
        }
        if self.thread.is_none() {
            if text.is_none() && (p.settings.mode != READY || p.paused || cue == INTERRUPT) {
                return Ok(());
            }
            let shared = self.shared.clone();
            self.thread = Some(
                thread::Builder::new()
                    .name("ar-narration".into())
                    .spawn(move || run(shared))
                    .map_err(|_| state("Cannot start the narration worker"))?,
            );
        }
        self.shared.queue(&mut p, cue, text);
        Ok(())
    }
    fn shutdown(&self) {
        self.shared.closed.store(true, Release);
        self.shared.wake.signal();
    }
}
impl Drop for Narrator {
    fn drop(&mut self) {
        self.shutdown();
    }
}

struct Voice {
    epoch: u64,
    worker: Worker,
    cache: VecDeque<(String, Vec<i16>)>,
}
impl Voice {
    fn open(request: &Request, shared: &Shared) -> Result<Self, String> {
        let cfg = request.config.clone();
        let windows = cfg.voice.starts_with("windows");
        let mode = if windows {
            "--studio-speak-windows-v1"
        } else {
            "--studio-narration-v1"
        };
        let mut worker = Worker::spawn(&host(mode)?)?;
        // Keep one cold load through repeated focus changes, but never across
        // a voice change, pause, shutdown or profile removal.
        let cancelled =
            || shared.closed.load(Acquire) || shared.voice.load(Acquire) != request.voice;
        worker.request(Duration::from_secs(20), cancelled, move |input, output| {
            if windows {
                wire::text(input, &cfg.voice)?;
                wire::number(input, cfg.rate)?;
            } else if let Some(id) = cfg.profile() {
                let directory = cfg.root.join(id.to_ascii_lowercase());
                if directory.is_symlink() {
                    return Err("The saved narration voice is unavailable.".into());
                }
                let (pcm, rate) = wav::read(&directory.join("reference.wav"), 10)?;
                if rate > 48000 || pcm.len() < rate {
                    return Err("Select a saved voice with a second of clear speech.".into());
                }
                wire::number(input, rate as i32)?;
                wire::number(input, pcm.len() as i32)?;
                wire::write_i16(input, &pcm)?;
            } else {
                wire::number(input, 0)?;
                wire::number(input, if cfg.voice == "kitten:jasper" { 0 } else { 3 })?;
            }
            wire::flush(input)?;
            if wire::integer(output)? != 24000 {
                return Err("Reinstall the voice pack or choose a Windows voice.".into());
            }
            Ok(())
        })?;
        Ok(Self {
            epoch: request.voice,
            worker,
            cache: VecDeque::with_capacity(12),
        })
    }
    fn speak(&mut self, request: &Request, shared: &Arc<Shared>, text: &str) -> Result<(), String> {
        let version = request.version;
        let volume = request.config.volume as f32 / 100.;
        let (tx, rx) = mpsc::sync_channel(12);
        let owner = shared.clone();
        let playback = thread::Builder::new()
            .name("ar-narration-out".into())
            .spawn(move || {
                let _mta = Apartment::mta().ok_or(FAILED)?;
                playback::play_chunks(rx, || owner.stale(version))
            })
            .map_err(|_| FAILED)?;
        let cached = (request.cue == FOCUS)
            .then(|| self.cache.iter().find(|(k, _)| k == text))
            .flatten();
        let result = if let Some((_, samples)) = cached {
            let mut stream = Stream {
                tx,
                volume,
                previous: None,
            };
            stream.push(samples, || shared.stale(version)).map(|_| None)
        } else {
            let cache = request.cue == FOCUS && text.encode_utf16().count() <= 72;
            self.render(text.to_owned(), cache, volume, tx, version, shared)
        };
        let output = playback.join().map_err(|_| FAILED)?;
        let phrase = result?;
        if shared.stale(version) {
            return Ok(());
        }
        output?;
        if let Some(pcm) = phrase {
            if self.cache.len() == 12 {
                self.cache.pop_front();
            }
            self.cache.push_back((text.to_owned(), pcm));
        }
        Ok(())
    }
    fn render(
        &mut self,
        text: String,
        cache: bool,
        volume: f32,
        tx: SyncSender<Vec<f32>>,
        version: u64,
        shared: &Arc<Shared>,
    ) -> Result<Option<Vec<i16>>, String> {
        let writer = self.worker.interrupt_writer()?;
        let started = Arc::new(AtomicBool::new(false));
        let sent = started.clone();
        let interrupt = Cell::new(None::<Instant>);
        let cancelled = || {
            if !shared.stale(version) {
                return false;
            }
            let Some(mut input) = writer.as_ref() else {
                return true;
            };
            if let Some(at) = interrupt.get() {
                return at.elapsed() >= Duration::from_secs(2);
            }
            if !started.load(Acquire) {
                return false;
            }
            // A zero length asks the decoder to stop. Drain the response through
            // its end marker before reuse, or retire a stalled decoder after 2 s.
            if input.write_all(&[0; 4]).is_err() {
                return true;
            }
            interrupt.set(Some(Instant::now()));
            false
        };
        let owner = shared.clone();
        self.worker
            .request(Duration::from_secs(50), cancelled, move |input, output| {
                wire::text(input, &text)?;
                wire::flush(input)?;
                sent.store(true, Release);
                let mut received = 0;
                let mut phrase = cache.then(Vec::new);
                let mut stream = Stream {
                    tx,
                    volume,
                    previous: None,
                };
                let mut pcm = vec![0; 2400];
                loop {
                    let n = wire::length(output, MAX - received)?;
                    if n == 0 {
                        break;
                    }
                    received += n;
                    if received > CACHE {
                        phrase = None;
                    }
                    let mut remaining = n;
                    while remaining != 0 {
                        let count = remaining.min(pcm.len());
                        let part = &mut pcm[..count];
                        wire::read_i16(output, part)?;
                        remaining -= count;
                        if owner.stale(version) {
                            continue;
                        }
                        if let Some(samples) = &mut phrase {
                            samples.extend_from_slice(part);
                        }
                        stream.push(part, || owner.stale(version))?;
                    }
                }
                if received == 0 && !owner.stale(version) {
                    return Err("The narration voice returned no audio.".into());
                }
                Ok(phrase)
            })
    }
}
struct Stream {
    tx: SyncSender<Vec<f32>>,
    volume: f32,
    previous: Option<f32>,
}
impl Stream {
    fn push(&mut self, pcm: &[i16], cancelled: impl Fn() -> bool) -> Result<(), String> {
        for block in pcm.chunks(2400) {
            let mut samples = Vec::with_capacity(block.len() * 2);
            for &x in block {
                let value = x as f32 * self.volume / 32768.;
                samples.push((self.previous.unwrap_or(value) + value) * 0.5);
                samples.push(value);
                self.previous = Some(value);
            }
            loop {
                if cancelled() {
                    return Ok(());
                }
                match self.tx.try_send(samples) {
                    Ok(()) => break,
                    Err(TrySendError::Disconnected(_)) if cancelled() => return Ok(()),
                    Err(TrySendError::Disconnected(_)) => return Err(FAILED.into()),
                    Err(TrySendError::Full(data)) => {
                        samples = data;
                        thread::sleep(super::POLL);
                    }
                }
            }
        }
        Ok(())
    }
}

fn serve(shared: &Arc<Shared>, request: Request, voice: &mut Option<Voice>) -> Result<(), String> {
    let version = request.version;
    if request.paused || voice.as_ref().is_some_and(|v| v.epoch != request.voice) {
        voice.take();
    }
    if request.paused || shared.stale(version) {
        return Ok(());
    }
    if request.cue != PREVIEW && narrator_running() {
        voice.take();
        shared.status(version, "screenReader", None);
        return Ok(());
    }
    if request.text.is_none() && request.config.mode != READY {
        shared.status(
            version,
            if voice.is_some() { "ready" } else { "idle" },
            None,
        );
        return Ok(());
    }
    if voice.as_mut().is_none_or(|v| !v.worker.alive()) {
        voice.take();
        shared.status(version, "loading", None);
        *voice = Some(Voice::open(&request, shared)?);
        if shared.stale(version) {
            return Ok(());
        }
        if request.cue != PREVIEW && narrator_running() {
            voice.take();
            shared.status(version, "screenReader", None);
            return Ok(());
        }
    }
    if let Some(text) = request.text.as_deref()
        && !shared.stale(version)
    {
        shared.status(version, "speaking", None);
        voice.as_mut().unwrap().speak(&request, shared, text)?;
    }
    shared.status(version, "ready", None);
    Ok(())
}
fn run(shared: Arc<Shared>) {
    let mut voice = None;
    let mut version = 0;
    let mut on_demand = false;
    while !shared.closed.load(Acquire) {
        let request = shared.pending.lock().unwrap().next.take();
        let Some(request) = request else {
            let idle = on_demand && voice.is_some();
            if !shared.wake.wait(if idle { 30000 } else { u32::MAX }) && idle {
                voice.take();
                shared.status(version, "idle", None);
            }
            continue;
        };
        version = request.version;
        on_demand = request.config.mode == ON_DEMAND;
        if let Err(error) = serve(&shared, request, &mut voice) {
            voice.take();
            shared.status(version, "error", Some(error));
        }
    }
}

fn label(s: &str) -> String {
    let mut length = 0;
    s.split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .chars()
        .take_while(|c| {
            length += c.len_utf16();
            length <= 180
        })
        .collect()
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_narration_setup_v1(ticket: u64, data: *const u8, len: usize) -> i32 {
    ffi_guard(|| {
        let cfg: Config = unsafe { settings(data, len, 65536) }?;
        if ticket == 0 || !cfg.valid() {
            return Err(invalid("narration settings"));
        }
        let mut current = CURRENT.lock().map_err(|_| state("Narration unavailable"))?;
        if current.as_ref().is_none_or(|n| n.ticket != ticket) {
            *current = Some(Narrator::new(ticket, cfg.clone())?);
        }
        current.as_mut().unwrap().queue(STATUS, None, Some(cfg))
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_narration_request_v1(
    ticket: u64,
    cue: u32,
    data: *const u8,
    len: usize,
) -> i32 {
    ffi_guard(|| {
        let mut current = CURRENT.lock().map_err(|_| state("Narration unavailable"))?;
        if current.as_ref().is_none_or(|n| n.ticket != ticket) {
            return Ok(());
        }
        if cue == CLOSE {
            let mut narrator = current.take().unwrap();
            drop(current);
            narrator.shutdown();
            if let Some(worker) = narrator.thread.take() {
                let _ = worker.join();
            }
            return Ok(());
        }
        let text = match cue {
            FOCUS | STATUS | PREVIEW => {
                if len == 0 {
                    return Ok(());
                }
                if len > 4096 || data.is_null() {
                    return Err(invalid("narration label"));
                }
                let bytes = unsafe { std::slice::from_raw_parts(data, len) };
                let raw = std::str::from_utf8(bytes).map_err(|_| invalid("narration text"))?;
                if raw.contains('\0') {
                    return Err(invalid("narration text"));
                }
                let text = label(raw);
                if text.is_empty() {
                    return Ok(());
                }
                Some(text)
            }
            INTERRUPT | PAUSE => None,
            _ => return Err(invalid("narration request")),
        };
        current.as_mut().unwrap().queue(cue, text, None)
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_narration_status_v1(
    ticket: u64,
    out: *mut u8,
    size: usize,
    written: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let current = CURRENT.lock().map_err(|_| state("Narration unavailable"))?;
        let status = if let Some(n) = current.as_ref().filter(|n| n.ticket == ticket) {
            let pending = n
                .shared
                .pending
                .lock()
                .map_err(|_| state("Narration unavailable"))?;
            json!({"state":pending.status,"error":pending.error})
        } else {
            json!({"state":"off"})
        };
        drop(current);
        unsafe { response(out, size, written, status) }
    })
}

#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn labels_keep_surrogate_pairs_intact_and_drop_extra_whitespace() {
        assert_eq!(label("  Game \n pad \t settings "), "Game pad settings");
        let prefix = "x".repeat(179);
        assert_eq!(label(&format!("{prefix}𝄞")), prefix);
    }

    #[test]
    fn streamed_24khz_audio_keeps_interpolation_and_gain_across_blocks() {
        let (tx, rx) = mpsc::sync_channel(3);
        let mut stream = Stream {
            tx,
            volume: 0.5,
            previous: None,
        };
        let mut samples = vec![16384; 2401];
        samples[2400] = -16384;
        stream.push(&samples, || false).unwrap();
        stream.push(&[0], || false).unwrap();
        assert_eq!(rx.try_recv().unwrap(), vec![0.25; 4800]);
        assert_eq!(rx.try_recv().unwrap(), [0.0, -0.25]);
        assert_eq!(rx.try_recv().unwrap(), [-0.125, 0.0]);
        assert!(rx.try_recv().is_err());
    }

    #[test]
    fn interrupted_and_failed_playback_have_distinct_results() {
        let (tx, rx) = mpsc::sync_channel(1);
        let mut stream = Stream {
            tx,
            volume: 1.0,
            previous: None,
        };
        // One block can be queued before cancellation, but no later block.
        let interrupted = Cell::new(false);
        stream
            .push(&[1; 2401], || interrupted.replace(true))
            .unwrap();
        assert_eq!(rx.try_recv().unwrap().len(), 4800);
        assert!(rx.try_recv().is_err());
        drop(rx);
        assert_eq!(stream.push(&[1], || false).unwrap_err(), FAILED);
        // The reader can exit after our first cancellation check.
        let checked = Cell::new(false);
        stream.push(&[1], || checked.replace(true)).unwrap();
    }

    #[test]
    fn on_demand_has_no_device_or_thread_before_first_permitted_cue() {
        let cfg = Config {
            mode: ON_DEMAND,
            voice: "windows".into(),
            volume: 70,
            rate: 0,
            read_focus: false,
            read_status: true,
            root: PathBuf::from(r"M:\Profiles"),
            resume: false,
        };
        let mut session = Narrator::new(7, cfg.clone()).unwrap();
        session.queue(STATUS, None, Some(cfg)).unwrap();
        session.queue(FOCUS, Some("ignored".into()), None).unwrap();
        assert!(session.thread.is_none());
        session.queue(PAUSE, None, None).unwrap();
        session
            .queue(STATUS, Some("also ignored".into()), None)
            .unwrap();
        assert!(session.thread.is_none());
        assert_eq!(session.shared.pending.lock().unwrap().status, "paused");
    }
}
