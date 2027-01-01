//! Consent-scoped native recorders. Only the writer owns files and codecs.
//! The game and diagnostic slots can stop in either order.
mod clips;
mod diagnostic;
mod evidence;
#[cfg(test)]
mod faults;
mod game;
mod gst;
#[cfg(test)]
mod native_subscribers;
#[cfg(test)]
mod roundtrip;
mod tap;
mod training;
mod video;
use crate::control::practice;
use crate::{
    abi::ffi_guard,
    control::bus::Port,
    d3d12::{qpc_frequency, qpc_now},
    engine::{engine, invalid, state},
    platform::wide,
    video::State,
    vision::{
        capture::{Capture, Target},
        window,
    },
};
use serde::Deserialize;
use serde_json::Value;
use std::{
    fs::{self, File},
    io::{self, BufWriter, Write},
    os::windows::fs::MetadataExt,
    path::{Component, Path, PathBuf, Prefix},
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering::*},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
pub(crate) use tap::Taps;
const GAME: u32 = 1;
const IMAGES: u32 = 2;
const CLIPS: u32 = 3;
const TRAINING: u32 = 4;
const RESERVE: u64 = 5 << 30;
const IMAGE_LIMIT: u64 = 1 << 30;
const DISK_LIMIT: &str = "Recording stopped to keep 5 GiB free.";
const LIMIT: &str = "The recording limit was reached.";
const ENDED: &str = "The source closed. Saved the available recording.";
const SAVED: &str = "Recording saved.";
fn ms(ticks: i64) -> f64 {
    ticks as f64 * (1000. / qpc_frequency() as f64)
}
fn ns(ticks: i64) -> u64 {
    (i128::from(ticks.max(0)) * 1_000_000_000 / i128::from(qpc_frequency())) as u64
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetDiskFreeSpaceExW(
        path: *const u16,
        available: *mut u64,
        total: *mut u64,
        free: *mut u64,
    ) -> i32;
    fn GetCurrentThread() -> isize;
    fn SetThreadPriority(thread: isize, priority: i32) -> i32;
}
fn available(path: &Path) -> io::Result<u64> {
    let mut bytes = 0;
    if unsafe {
        GetDiskFreeSpaceExW(
            wide(path).as_ptr(),
            &mut bytes,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    } == 0
    {
        Err(io::Error::last_os_error())
    } else {
        Ok(bytes)
    }
}
fn directory(path: &Path) -> io::Result<()> {
    let mut current = PathBuf::new();
    let mut parts = path.components();
    if !matches!(parts.next(),Some(Component::Prefix(p)) if matches!(p.kind(),Prefix::Disk(d) if !d.eq_ignore_ascii_case(&b'C')))
        || !path.is_absolute()
    {
        return Err(io::Error::other(
            "Choose an absolute non-system recording drive",
        ));
    }
    for part in path.components() {
        match part {
            Component::Prefix(_) | Component::RootDir => current.push(part),
            Component::Normal(name) if !name.to_string_lossy().contains([':', '\0']) => {
                current.push(part);
                let attr = fs::symlink_metadata(&current)?;
                if !attr.is_dir() || attr.file_attributes() & 0x400 != 0 {
                    return Err(io::Error::other(
                        "Linked recording directories are unsupported",
                    ));
                }
            }
            _ => return Err(io::Error::other("Invalid recording directory")),
        }
    }
    Ok(())
}
fn atomic(path: &Path, body: &impl serde::Serialize) -> io::Result<()> {
    let tmp = path.with_extension("json.tmp");
    let mut file = BufWriter::new(File::create_new(&tmp)?);
    serde_json::to_writer(&mut file, body)?;
    file.flush()?;
    drop(file);
    fs::rename(tmp, path)
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Config {
    ticket: u64,
    mode: u32,
    id: String,
    root: PathBuf,
    created: String,
    gst: PathBuf,
    hwnd: isize,
    pid: u32,
    title: String,
    encoding: String,
    plugin: Option<String>,
    context: Value,
    duration_ms: u32,
    bytes: u64,
}
impl Config {
    fn folder(&self) -> PathBuf {
        self.root.join(&self.id)
    }
    fn valid(&self) -> bool {
        self.ticket > 0
            && (GAME..=TRAINING).contains(&self.mode)
            && self.id.starts_with(if self.mode == GAME {
                "game-"
            } else if self.mode == TRAINING {
                "take-"
            } else {
                "diagnostic-"
            })
            && (22..=64).contains(&self.id.len())
            && self
                .id
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || c == b'-')
            && (self.hwnd == 0 && self.pid == 0
                || self.hwnd != 0 && self.pid != 0 && window::valid(self.hwnd, self.pid))
            && self.bytes <= 4u64 << 30
            && self.duration_ms <= 24 * 60 * 60 * 1000
            && (matches!(self.mode, IMAGES | TRAINING) || self.gst.is_absolute())
            && (self.mode != TRAINING || self.duration_ms == 10000 && self.bytes != 0)
    }
}
#[derive(Default, Clone, Copy)]
#[repr(C)]
pub struct Status {
    phase: u32,
    mode: u32,
    started: i64,
    first: i64,
    last: i64,
    observed: u64,
    saved: u64,
    missed: u64,
    inputs_lost: u64,
    metadata_lost: u64,
    bytes: u64,
    free: u64,
    width: u32,
    height: u32,
    clips: u32,
    depth: u32,
}
#[derive(Default)]
struct Counters {
    packets: AtomicU64,
    inputs: AtomicU64,
    events: AtomicU64,
    frames: AtomicU64,
    queued: AtomicU64,
    memory: AtomicU64,
    images: AtomicU64,
    press: AtomicI64,
    idr: AtomicBool,
    last_game_input: AtomicI64,
    max_game_gap: AtomicI64,
}
struct Job {
    cfg: Config,
    manual: Option<practice::Lease>,
    start: i64,
    port: Arc<Port>,
    source: Option<Arc<State>>,
    capture: Option<Arc<Capture>>,
    stop: AtomicBool,
    counts: Arc<Counters>,
    status: Arc<Mutex<(Status, String)>>,
}
impl Job {
    fn publish(&self, mut s: Status, phase: u32, reason: &str) {
        s.phase = phase;
        s.mode = self.cfg.mode;
        s.started = self.start;
        s.inputs_lost = self.counts.inputs.load(Relaxed);
        s.metadata_lost = self.counts.events.load(Relaxed);
        s.depth = self.counts.queued.load(Relaxed) as u32;
        if let Ok(mut cell) = self.status.lock() {
            let mut message = reason.to_owned();
            if self.cfg.mode == GAME {
                let last = self.counts.last_game_input.load(Relaxed);
                let gap = self.counts.max_game_gap.load(Relaxed);
                if phase == 1 && last > 0 && qpc_now() - last > qpc_frequency() / 4 {
                    message.push_str(" Controller input is paused. Video recording continues.");
                } else if gap > 0 {
                    message.push_str(&format!(
                        " Controller input had a gap of {:.0} ms.",
                        ms(gap)
                    ));
                }
            }
            *cell = (s, message);
        }
    }
    fn reason(&self) -> Option<&'static str> {
        if self.stop.load(Acquire) {
            return Some(SAVED);
        }
        if (self.cfg.mode != GAME && !self.port.alive())
            || self.manual.as_ref().is_some_and(|s| !s.0.active())
            || self.capture.as_ref().is_some_and(|c| !c.running())
            || self.source.as_ref().is_some_and(|s| s.ended.load(Acquire))
        {
            return Some(ENDED);
        }
        if self.cfg.duration_ms > 0 && ms(qpc_now() - self.start) >= f64::from(self.cfg.duration_ms)
        {
            return Some(LIMIT);
        }
        None
    }
    fn pause(&self) {
        if self.stop.swap(true, AcqRel) {
            return;
        }
        if self.cfg.mode == GAME
            && let Some(capture) = &self.capture
        {
            capture.end();
        }
        if let Some(s) = &self.manual {
            s.finish()
        }
    }
    fn finish(&self, status: Status, result: io::Result<&'static str>) {
        self.pause();
        match result {
            Ok(message) => self.publish(status, 3, message),
            Err(err) => self.publish(status, 4, &err.to_string()),
        }
    }
    fn idr(&self) {
        if let Some(s) = &self.source {
            s.request_idr.store(true, Release);
        }
    }
}
struct Session {
    job: Arc<Job>,
    writer: Option<JoinHandle<()>>,
}
impl Drop for Session {
    fn drop(&mut self) {
        self.job.pause();
        if let Some(h) = self.writer.take() {
            // A failed network drive must never prevent controller shutdown. The detached
            // writer continues to own its isolated folder and any unfinished snapshots.
            let start = Instant::now();
            while !h.is_finished() && start.elapsed() < Duration::from_secs(2) {
                thread::sleep(Duration::from_millis(10));
            }
            if h.is_finished() {
                let _ = h.join();
            }
        }
    }
}
#[derive(Default)]
pub(crate) struct Manager {
    slots: [Option<Session>; 2],
}
// A game belongs to its explicit start/stop ticket. Controller reconfiguration
// can destroy an Engine while the original video source remains perfectly live.
// Only the writer owns the active job and its taps. The final status survives
// their release so Studio can still read the completed result after a restart.
struct Game {
    owner: u64,
    ticket: u64,
    status: Arc<Mutex<(Status, String)>>,
    job: Weak<Job>,
    links: Weak<Mutex<tap::Guard>>,
    writer: JoinHandle<()>,
}
impl Game {
    fn matches(&self, owner: u64, ticket: u64) -> bool {
        self.owner == owner && self.ticket == ticket
    }
}
static WHOLE_GAME: Mutex<Option<Game>> = Mutex::new(None);
static START_GAME: Mutex<()> = Mutex::new(());

// Called on controller publication. Never look up the engine registry here.
pub(crate) fn resume_game(port: &Arc<Port>) {
    let Ok(current) = WHOLE_GAME.lock() else {
        return;
    };
    let Some(game) = current.as_ref() else { return };
    let Some(job) = game.job.upgrade() else {
        return;
    };
    if job.stop.load(Acquire) {
        return;
    }
    if let Some(links) = game.links.upgrade()
        && let Ok(mut links) = links.lock()
        && links.replace_input(&port.recordings).is_ok()
    {
        return;
    }
    job.counts.inputs.fetch_add(1, Relaxed);
}
fn index(mode: u32) -> Result<usize, crate::engine::Error> {
    match mode {
        GAME => Ok(0),
        IMAGES | CLIPS | TRAINING => Ok(1),
        _ => Err(invalid("recorder mode")),
    }
}
fn run(job: &Job, rx: tap::Inlet) -> io::Result<()> {
    unsafe {
        SetThreadPriority(GetCurrentThread(), -1);
    }
    let _apartment = crate::platform::Apartment::mta()
        .ok_or_else(|| io::Error::other("Recorder COM initialization failed"))?;
    let mut s = Status {
        free: available(&job.cfg.root)?,
        ..Default::default()
    };
    let result = match job.cfg.mode {
        GAME => game::write(job, rx, &mut s),
        TRAINING => training::write(job, rx, &mut s),
        _ => diagnostic::write(job, rx, &mut s),
    };
    job.finish(s, result);
    Ok(())
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_record_v1(
    id: u64,
    generation: u64,
    config: *const u8,
    len: usize,
    size: usize,
) -> i32 {
    ffi_guard(|| {
        if config.is_null() || !(1..=4 << 20).contains(&len) || size != size_of::<Status>() {
            return Err(invalid("recording options"));
        }
        let cfg: Config =
            serde_json::from_slice(unsafe { std::slice::from_raw_parts(config, len) })
                .map_err(|_| invalid("recording options"))?;
        let slot = index(cfg.mode)?;
        if !cfg.valid() {
            return Err(invalid("recording source"));
        }
        let e = engine(id)?;
        if !e.port().alive() || generation != e.port().generation {
            return Err(state("Recording owner expired"));
        }
        let mut manager = e
            .recordings
            .lock()
            .map_err(|_| state("Recording owner unavailable"))?;
        if manager.slots[slot]
            .as_ref()
            .and_then(|s| s.writer.as_ref())
            .is_some_and(|t| !t.is_finished())
        {
            return Err(state("The previous recording is still running or saving"));
        }
        let capture = if cfg.mode == GAME {
            if cfg.hwnd != 0 {
                Some(
                    Capture::observer(e.port().clone())
                        .ok_or_else(|| state("Cannot allocate a recording window"))?,
                )
            } else {
                None
            }
        } else {
            Some(
                e.vision
                    .lock()
                    .map_err(|_| state("Vision owner unavailable"))?
                    .recording(cfg.hwnd, cfg.pid)
                    .ok_or_else(|| {
                        state("Start the requested vision source before recording diagnostics")
                    })?,
            )
        };
        let source = if cfg.hwnd == 0 && matches!(cfg.mode, GAME | CLIPS) {
            Some(
                e.source
                    .as_ref()
                    .filter(|s| !s.ended.load(Acquire))
                    .cloned()
                    .ok_or_else(|| state("No active video stream"))?,
            )
        } else {
            None
        };
        directory(&cfg.root).map_err(|e| state(&e.to_string()))?;
        if available(&cfg.root).unwrap_or_default() <= RESERVE + (64 << 20) {
            return Err(state("Recording needs more than 5 GiB of free space"));
        }
        let manual = if cfg.mode == TRAINING {
            training::validate(&cfg)?;
            Some(practice::Lease::claim(e.port(), practice::TRAINING, None)?)
        } else {
            None
        };
        let _starting = if cfg.mode == GAME {
            let opening = START_GAME
                .try_lock()
                .map_err(|_| state("A game recording is starting"))?;
            let current = WHOLE_GAME
                .lock()
                .map_err(|_| state("Game recorder unavailable"))?;
            if current.as_ref().is_some_and(|g| !g.writer.is_finished()) {
                return Err(state("The previous game is still recording or saving"));
            }
            if !e.port().alive() {
                return Err(state("Recording owner expired"));
            }
            Some(opening)
        } else {
            None
        };
        fs::create_dir(cfg.folder()).map_err(|_| state("Cannot create a new recording folder"))?;
        // No disk operations under the lock taken by controller publication.
        let mut current = if cfg.mode == GAME {
            let current = WHOLE_GAME
                .lock()
                .map_err(|_| state("Game recorder unavailable"))?;
            if !e.port().alive() {
                drop(current);
                let _ = fs::remove_dir(cfg.folder());
                return Err(state("Recording owner expired"));
            }
            Some(current)
        } else {
            None
        };
        let job = Arc::new(Job {
            start: qpc_now(),
            manual,
            cfg,
            port: e.port().clone(),
            source,
            capture,
            stop: AtomicBool::new(false),
            counts: Default::default(),
            status: Default::default(),
        });
        job.publish(Status::default(), 1, "Waiting for the first picture.");
        let (sink, rx) = tap::open(&job);
        let mut guard = job.port.recordings.attach(slot, &sink)?;
        if let Some(source) = &job.source {
            guard.link(&source.recordings, slot, &sink)?;
            job.idr();
        }
        let guard = Arc::new(Mutex::new(guard));
        let links = Arc::downgrade(&guard);
        let worker = job.clone();
        let writer = thread::Builder::new()
            .name(format!("ar-record-{slot}"))
            .stack_size(4 << 20)
            .spawn(move || {
                let _guard = guard;
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    run(&worker, rx)
                }));
                worker.pause();
                if !matches!(result, Ok(Ok(()))) {
                    let last = worker.status.lock().map(|s| s.0).unwrap_or_default();
                    worker.publish(
                        last,
                        4,
                        "Recording stopped unexpectedly. The folder may contain an incomplete recording.",
                    );
                }
            })
            .map_err(|_| state("Cannot start recording worker"))?;
        if let Some(current) = current.as_mut() {
            **current = Some(Game {
                owner: id,
                ticket: job.cfg.ticket,
                status: job.status.clone(),
                job: Arc::downgrade(&job),
                links,
                writer,
            });
        } else {
            manager.slots[slot] = Some(Session {
                job,
                writer: Some(writer),
            });
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_record_status_v1(
    id: u64,
    mode: u32,
    ticket: u64,
    out: *mut Status,
    size: usize,
    msg: *mut u8,
    cap: usize,
) -> i32 {
    ffi_guard(|| {
        if out.is_null()
            || !out.is_aligned()
            || size != size_of::<Status>()
            || msg.is_null()
            || !(2..=4096).contains(&cap)
        {
            return Err(invalid("recording status"));
        }
        let (status, running) = if mode == GAME {
            let current = WHOLE_GAME
                .lock()
                .map_err(|_| state("Game recorder unavailable"))?;
            let game = current
                .as_ref()
                .filter(|g| g.matches(id, ticket))
                .ok_or_else(|| state("No such game recording"))?;
            (game.status.clone(), !game.writer.is_finished())
        } else {
            let e = engine(id)?;
            let manager = e
                .recordings
                .lock()
                .map_err(|_| state("Recording owner unavailable"))?;
            let recording = manager.slots[index(mode)?]
                .as_ref()
                .filter(|s| s.job.cfg.mode == mode && s.job.cfg.ticket == ticket)
                .ok_or_else(|| state("No such recording"))?;
            (
                recording.job.status.clone(),
                recording.writer.as_ref().is_some_and(|t| !t.is_finished()),
            )
        };
        let cell = status
            .lock()
            .map_err(|_| state("Recording status unavailable"))?;
        let mut n = cell.1.len().min(cap - 1);
        while !cell.1.is_char_boundary(n) {
            n -= 1;
        }
        let mut snapshot = cell.0;
        // A final status should also mean the writer released its taps, so
        // immediate restart cannot collide with a previous video listener.
        if running && snapshot.phase >= 3 {
            snapshot.phase = 2;
        }
        unsafe {
            out.write(snapshot);
            msg.copy_from_nonoverlapping(cell.1.as_ptr(), n);
            msg.add(n).write(0);
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub extern "C" fn ar_engine_end_record_v1(id: u64, mode: u32, ticket: u64) -> i32 {
    ffi_guard(|| {
        if mode == GAME {
            let current = WHOLE_GAME
                .lock()
                .map_err(|_| state("Game recorder unavailable"))?;
            let job = current
                .as_ref()
                .filter(|g| g.matches(id, ticket))
                .and_then(|game| game.job.upgrade());
            drop(current);
            if let Some(job) = job {
                job.pause();
            }
            return Ok(());
        }
        let e = engine(id)?;
        let manager = e
            .recordings
            .lock()
            .map_err(|_| state("Recording owner unavailable"))?;
        if let Some(s) = &manager.slots[index(mode)?]
            && s.job.cfg.mode == mode
            && s.job.cfg.ticket == ticket
        {
            s.job.pause();
        }
        Ok(())
    })
}
