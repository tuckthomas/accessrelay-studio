//! Optional native caption service. Controller-only and loopback captions work
//! without an active engine. One supervisor serializes source ownership across
//! rapid reconfiguration. Its two auxiliary workers never run on the audio tap.
mod api;
#[cfg(test)]
mod checks;
mod fusion;
mod indicator;
mod models;
mod pixels;
mod stream;
mod visual;

use crate::{
    d3d12::{qpc_frequency, qpc_now},
    speech::process::Launch,
    vision::model::ort::Stop,
};
use fusion::{Line, Transcript};
use indicator::Timeline;
use serde::Deserialize;
use std::{
    collections::VecDeque,
    path::PathBuf,
    sync::{
        Arc, Condvar, Mutex, MutexGuard,
        atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering::*},
    },
    thread,
    time::Duration,
};
use windows::Win32::System::Threading::{
    GetCurrentThread, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL,
};

#[derive(Clone, Copy, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
enum SelfMode {
    Suppress,
    You,
    Ignore,
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Options {
    loopback: bool,
    local: SelfMode,
    recognition: bool,
    require_indicator: bool,
    lead: u32,
    lag: u32,
    hold: u32,
    threshold: u32,
    margin: u32,
}

impl Options {
    fn valid(&self) -> bool {
        self.lead <= 1000
            && self.lag <= 1000
            && self.hold <= 2000
            && (30..=95).contains(&self.threshold)
            && self.margin <= 40
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Setup {
    options: Options,
    speech: Launch,
    speaker: Option<Launch>,
    vad: Option<PathBuf>,
    visual: Option<visual::Source>,
}

struct Chunk {
    id: i64,
    epoch: u64,
    first: i64,
    end: i64,
    pcm: Arc<[i16]>,
    finalized: Arc<AtomicBool>,
    complete: bool,
    local: bool,
    voiced_ms: usize,
    snr: f64,
}

static NEXT: AtomicI64 = AtomicI64::new(1);
fn next_id() -> i64 {
    NEXT.fetch_add(1, Relaxed)
}
fn ticks(ms: i64) -> i64 {
    ms * qpc_frequency() / 1000
}
fn lock<T>(mtx: &Mutex<T>) -> MutexGuard<'_, T> {
    mtx.lock().unwrap_or_else(|e| e.into_inner())
}

#[derive(Clone, Copy)]
enum Lane {
    Audio,
    Speech,
    Speaker,
    Vad,
    Visual,
}

struct VisualState {
    source: Option<visual::Source>,
    timeline: Timeline,
}

struct Run {
    options: Mutex<Options>,
    visual: Mutex<VisualState>,
    visual_revision: AtomicU64,
    last_speech: AtomicI64,
    transcript: Arc<Mutex<Transcript>>,
    status: Mutex<[&'static str; 5]>,
    pending: Mutex<VecDeque<Chunk>>,
    changed: Condvar,
    epoch: AtomicU64,
    dropped: AtomicU64,
    stopped: AtomicBool,
    interrupt: Mutex<Option<Arc<Stop>>>,
    setup: Setup,
}

impl Run {
    fn new(mut setup: Setup, transcript: Arc<Mutex<Transcript>>) -> Arc<Self> {
        let visual = setup.visual.take();
        let mode = if visual.is_some() {
            "Waiting for video"
        } else {
            "Audio only"
        };
        Arc::new(Self {
            options: Mutex::new(setup.options),
            visual: Mutex::new(VisualState {
                source: visual,
                timeline: Timeline::default(),
            }),
            visual_revision: AtomicU64::new(1),
            last_speech: AtomicI64::new(0),
            transcript,
            status: Mutex::new(["Opening caption audio", "", "", "", mode]),
            pending: Mutex::new(VecDeque::with_capacity(8)),
            changed: Condvar::new(),
            epoch: AtomicU64::new(1),
            dropped: AtomicU64::new(0),
            stopped: AtomicBool::new(false),
            interrupt: Mutex::new(None),
            setup,
        })
    }
    fn stopped(&self) -> bool {
        self.stopped.load(Acquire)
    }
    fn current(&self, epoch: u64) -> bool {
        !self.stopped() && self.epoch.load(Acquire) == epoch
    }
    fn status(&self, lane: Lane, msg: &'static str) {
        lock(&self.status)[lane as usize] = msg;
    }

    fn stop(&self) {
        if !self.stopped.swap(true, AcqRel) {
            // The same lock as the waiter makes notification race-free.
            lock(&self.pending).clear();
            self.changed.notify_all();
            if let Some(stop) = lock(&self.interrupt).as_ref() {
                stop.terminate();
            }
            lock(&self.transcript).discard(None);
        }
    }
    fn reset_stream(&self, lost: u64) {
        self.epoch.fetch_add(1, AcqRel);
        self.dropped.fetch_add(lost, Relaxed);
        self.last_speech.store(0, Release);
        lock(&self.pending).clear();
        lock(&self.visual).timeline = Timeline::default();
        lock(&self.transcript).discard(None);
    }
    fn offer(&self, c: Chunk) {
        let mut queue = lock(&self.pending);
        if !self.current(c.epoch) {
            return;
        }
        queue.retain(|x| x.id != c.id);
        if queue.len() >= 8 {
            let victim = queue.iter().position(|q| !q.complete);
            if victim.is_none() && !c.complete {
                self.dropped.fetch_add(1, Relaxed);
                return;
            }
            let i = victim.unwrap_or(0);
            if let Some(old) = queue.remove(i) {
                lock(&self.transcript).discard(Some(old.id));
            }
            self.dropped.fetch_add(1, Relaxed);
        }
        queue.push_back(c);
        drop(queue);
        self.changed.notify_one();
    }
    fn next(&self) -> Option<Chunk> {
        let q = lock(&self.pending);
        let (mut q, _) = self
            .changed
            .wait_timeout_while(q, Duration::from_secs(10), |q| {
                q.is_empty() && !self.stopped()
            })
            .unwrap_or_else(|e| e.into_inner());
        q.pop_front()
    }
    fn discard(&self, id: i64) {
        lock(&self.transcript).discard(Some(id));
    }
    fn names(&self, c: &Chunk, opts: Options) -> Vec<String> {
        if c.local && opts.local == SelfMode::You {
            return Vec::new();
        }
        lock(&self.visual).timeline.names(c.first, c.end, opts)
    }
    fn accept(&self, c: &Chunk, line: Line, vector: &[f32]) {
        let opts = *lock(&self.options);
        let revision = self.visual_revision.load(Acquire);
        let mut names = self.names(c, opts);
        let mut doc = lock(&self.transcript);
        if !c.complete && c.finalized.load(Acquire) {
            return;
        }
        if self.visual_revision.load(Acquire) != revision {
            names.clear();
        }
        if self.current(c.epoch) {
            doc.accept(line, &opts, &names, vector, c.voiced_ms, c.snr, c.local);
        }
    }
}

fn below_normal() {
    unsafe {
        let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
    }
}

fn lane(run: &Arc<Run>, name: &str, work: fn(&Run)) -> std::io::Result<thread::JoinHandle<()>> {
    let run = run.clone();
    thread::Builder::new().name(name.into()).spawn(move || {
        below_normal();
        if std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| work(&run))).is_err() {
            run.status(Lane::Audio, "Caption worker stopped. Restart captions.");
            run.stop();
        }
    })
}

fn supervise(run: Arc<Run>) {
    let model = lane(&run, "ar-caption-models", models::worker);
    let visual = if lock(&run.visual).source.is_some() {
        lane(&run, "ar-caption-ocr", visual::worker).ok()
    } else {
        None
    };
    if visual.is_none() && lock(&run.visual).source.is_some() {
        run.status(
            Lane::Visual,
            "Speaker indicators are unavailable. Continuing with audio.",
        );
    }
    if model.is_err() {
        run.status(Lane::Audio, "Cannot start caption model worker.");
    } else if std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| stream::pump(&run))).is_err()
    {
        run.status(Lane::Audio, "Caption audio stopped. Restart captions.");
    }
    run.stop();
    if let Ok(worker) = model {
        let _ = worker.join();
    }
    if let Some(worker) = visual {
        let _ = worker.join();
    }
}
