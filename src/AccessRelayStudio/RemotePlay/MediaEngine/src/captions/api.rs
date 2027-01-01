//! V1 accepts small control messages and returns deltas at Studio's display
//! cadence. No callbacks, borrowed handles or audio buffers cross this ABI.
use super::{
    Options, Run, Setup, below_normal,
    fusion::{Delta, Friend, Transcript},
    lock, supervise, visual,
};
use crate::{
    abi::ffi_guard,
    engine::{Error, invalid, state},
};
use serde::{Deserialize, Serialize};
use std::{
    path::Path,
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicU64, Ordering::*},
    },
    thread,
};

struct Desired {
    active: Option<Arc<Run>>,
    closing: bool,
}
struct Manager {
    id: u64,
    desired: Mutex<Desired>,
    wake: Condvar,
    transcript: Arc<Mutex<Transcript>>,
}
static SERVICE: Mutex<Option<Arc<Manager>>> = Mutex::new(None);
static OWNERSHIP: Mutex<()> = Mutex::new(());
static IDS: AtomicU64 = AtomicU64::new(1);

fn lookup(id: u64) -> Result<Arc<Manager>, Error> {
    lock(&SERVICE)
        .as_ref()
        .filter(|s| s.id == id)
        .cloned()
        .ok_or_else(|| state("Caption session expired."))
}

impl Manager {
    fn supervisor(self: Arc<Self>) {
        below_normal();
        loop {
            let mut next = lock(&self.desired);
            while !next.closing && next.active.as_ref().is_none_or(|r| r.stopped()) {
                next = self.wake.wait(next).unwrap_or_else(|e| e.into_inner());
            }
            if next.closing {
                return;
            }
            let Some(run) = next.active.clone() else {
                continue;
            };
            drop(next);
            // A newly created document may race asynchronous retirement of
            // its predecessor. Only the background supervisor waits here.
            let _ownership = lock(&OWNERSHIP);
            if !run.stopped() {
                supervise(run);
            }
        }
    }

    fn command(&self, c: Command) -> Result<bool, Error> {
        let mut next = lock(&self.desired);
        if next.closing {
            return Err(state("Caption session expired."));
        }
        match c {
            Command::Stop => {
                if let Some(old) = next.active.take() {
                    old.stop();
                }
            }
            Command::Reset { friends } => {
                if next.active.is_some() {
                    return Err(state("Stop captions before changing voice profiles."));
                }
                lock(&self.transcript).reset(friends).map_err(state)?;
            }
            Command::Manage {
                action,
                id,
                name,
                target,
            } => {
                return lock(&self.transcript)
                    .manage(&action, id, &name, target)
                    .map_err(state);
            }
            Command::Start { setup } => {
                if !valid(&setup) {
                    return Err(invalid("caption configuration."));
                }
                if let Some(old) = next.active.take() {
                    old.stop();
                }
                next.active = Some(Run::new(*setup, self.transcript.clone()));
                self.wake.notify_one();
            }
            Command::Visual { source } => {
                if !source.valid() {
                    return Err(invalid("speaker source."));
                }
                let run = next
                    .active
                    .as_ref()
                    .ok_or_else(|| state("Captions are off."))?;
                let mut visual = lock(&run.visual);
                let Some(old) = visual.source.as_ref() else {
                    return Err(state("Speaker indicators are off."));
                };
                let replaced = !old.same_identity(&source);
                if old != &source {
                    run.visual_revision.fetch_add(1, AcqRel);
                    visual.source = Some(source);
                    if replaced {
                        visual.timeline = Default::default();
                    }
                }
            }
            Command::Options { options } => {
                let run = next
                    .active
                    .as_ref()
                    .ok_or_else(|| state("Captions are off."))?;
                let start = run.setup.options;
                if !options.valid()
                    || options.loopback != start.loopback
                    || options.local != start.local
                    || options.recognition != start.recognition
                    || (options.require_indicator && lock(&run.visual).source.is_none())
                {
                    return Err(invalid("live caption options."));
                }
                *lock(&run.options) = options;
            }
        }
        Ok(false)
    }
}

fn valid(s: &Setup) -> bool {
    let Ok(exe) = std::env::current_exe() else {
        return false;
    };
    let Some(app) = exe.parent() else {
        return false;
    };
    let host = app.join("accessrelay_speech_host.exe");
    let assets = app.join("Assets/SpeakerDetection");
    let args = &s.speech.args;
    let speech = s.speech.path == host
        && s.speech.cwd == app
        && args.len() == 9
        && args[0] == "--studio-transcribe-v1"
        && args[1] == "--engine"
        && Path::new(&args[2]).is_absolute()
        && args[3] == "--family"
        && !args[4].is_empty()
        && args[5] == "--model"
        && Path::new(&args[6]).is_absolute()
        && args[7] == "--language"
        && (1..=16).contains(&args[8].len())
        && args[8]
            .bytes()
            .all(|b| b.is_ascii_alphabetic() || b == b'-');
    s.options.valid()
        && speech
        && s.speaker.as_ref().is_none_or(|l| {
            s.options.recognition
                && l.path == host
                && l.cwd == assets
                && l.args.len() == 2
                && l.args[0] == "--studio-speaker-embed-v1"
                && Path::new(&l.args[1]).is_absolute()
        })
        && s.vad
            .as_ref()
            .is_none_or(|v| v == &assets.join("segmentation.onnx"))
        && s.visual
            .as_ref()
            .map_or(!s.options.require_indicator, visual::Source::valid)
}

#[derive(Deserialize)]
#[serde(tag = "op", rename_all = "lowercase", deny_unknown_fields)]
enum Command {
    Start {
        setup: Box<Setup>,
    },
    Stop,
    Reset {
        friends: Vec<Friend>,
    },
    Options {
        options: Options,
    },
    Visual {
        source: visual::Source,
    },
    Manage {
        action: String,
        id: u32,
        name: String,
        target: u32,
    },
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_caption_create_v1(id: *mut u64) -> i32 {
    ffi_guard(|| {
        if id.is_null() || !id.is_aligned() {
            return Err(invalid("caption handle."));
        }
        let mut current = lock(&SERVICE);
        if current.is_some() {
            return Err(state("Close the current caption session first."));
        }
        let service = Arc::new(Manager {
            id: IDS.fetch_add(1, Relaxed),
            desired: Mutex::new(Desired {
                active: None,
                closing: false,
            }),
            wake: Condvar::new(),
            transcript: Arc::new(Mutex::new(Transcript::default())),
        });
        let worker = service.clone();
        thread::Builder::new()
            .name("ar-caption-audio".into())
            .spawn(move || worker.supervisor())
            .map_err(|_| state("Cannot start caption service."))?;
        unsafe {
            *id = service.id;
        }
        *current = Some(service);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_caption_command_v1(
    id: u64,
    bytes: *const u8,
    len: usize,
    pins_changed: *mut u8,
) -> i32 {
    ffi_guard(|| {
        if bytes.is_null() || pins_changed.is_null() || !(1..=16 * 1024 * 1024).contains(&len) {
            return Err(invalid("caption message."));
        }
        let service = lookup(id)?;
        let command = serde_json::from_slice(unsafe { std::slice::from_raw_parts(bytes, len) })
            .map_err(|_| invalid("caption command."))?;
        let changed = service.command(command)?;
        unsafe {
            *pins_changed = u8::from(changed);
        }
        Ok(())
    })
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Snapshot<'a> {
    status: &'static str,
    stopped: bool,
    dropped: u64,
    queued: usize,
    transcript: Option<Delta<'a>>,
}

fn snapshot(service: &Manager, since: u64) -> Result<Vec<u8>, Error> {
    let desired = lock(&service.desired);
    let (status, stopped, dropped, queued) = if let Some(run) = &desired.active {
        let status = lock(&run.status)
            .iter()
            .copied()
            .find(|msg| !msg.is_empty())
            .unwrap_or("Audio only");
        (
            status,
            run.stopped(),
            run.dropped.load(Relaxed),
            lock(&run.pending).len(),
        )
    } else {
        ("Off", false, 0, 0)
    };
    let doc = lock(&service.transcript);
    let event = Snapshot {
        status,
        stopped,
        dropped,
        queued,
        transcript: doc.delta(since),
    };
    serde_json::to_vec(&event).map_err(|_| state("Cannot read caption updates."))
}

unsafe fn write(
    bytes: &[u8],
    out: *mut u8,
    capacity: usize,
    written: *mut usize,
) -> Result<(), Error> {
    if written.is_null() || !written.is_aligned() || out.is_null() || bytes.len() > 64 * 1024 * 1024
    {
        return Err(invalid("caption buffer."));
    }
    unsafe {
        *written = bytes.len();
        if bytes.len() <= capacity {
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), out, bytes.len());
        }
    }
    Ok(())
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_caption_snapshot_v1(
    id: u64,
    since: u64,
    out: *mut u8,
    capacity: usize,
    written: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let service = lookup(id)?;
        let bytes = snapshot(&service, since)?;
        unsafe { write(&bytes, out, capacity, written) }
    })
}

// Deliberately distinct API for the DPAPI persistence adapter. Display polling
// has neither an "include embeddings" flag nor a code path to this payload.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_caption_friends_v1(
    id: u64,
    out: *mut u8,
    capacity: usize,
    written: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let service = lookup(id)?;
        let pinned = lock(&service.transcript).friends();
        let mut bytes =
            serde_json::to_vec(&pinned).map_err(|_| state("Cannot save speaker changes."))?;
        let result = unsafe { write(&bytes, out, capacity, written) };
        bytes.fill(0);
        result
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_caption_close_v1(id: u64) -> i32 {
    ffi_guard(|| {
        let mut current = lock(&SERVICE);
        let service = current
            .as_ref()
            .filter(|s| s.id == id)
            .ok_or_else(|| state("Caption session expired."))?;
        {
            let mut desired = lock(&service.desired);
            if let Some(run) = desired.active.take() {
                run.stop();
            }
            desired.closing = true;
            service.wake.notify_one();
        }
        *current = None;
        Ok(())
    })
}

#[cfg(test)]
mod snapshot_checks;

#[cfg(test)]
mod visual_checks;

#[cfg(test)]
mod checks {
    use super::super::{
        Launch, SelfMode,
        checks::{chunk, line, options},
    };
    use super::*;
    use serde_json::Value;

    // No supervisor, global SERVICE, worker process or device is opened.
    fn start(model: &str) -> Command {
        let exe = std::env::current_exe().unwrap();
        let app = exe.parent().unwrap();
        Command::Start {
            setup: Box::new(Setup {
                options: options(SelfMode::Suppress),
                speech: Launch {
                    path: app.join("accessrelay_speech_host.exe"),
                    cwd: app.into(),
                    args: vec![
                        "--studio-transcribe-v1".into(),
                        "--engine".into(),
                        app.join("Engine").to_string_lossy().into_owned(),
                        "--family".into(),
                        "whisper".into(),
                        "--model".into(),
                        app.join(model).to_string_lossy().into_owned(),
                        "--language".into(),
                        "en".into(),
                    ],
                    env: Default::default(),
                },
                speaker: None,
                vad: None,
                visual: None,
            }),
        }
    }

    #[test]
    fn model_switch_keeps_finals_and_fences_late_text_and_embeddings() {
        let manager = Manager {
            id: 1,
            desired: Mutex::new(Desired {
                active: None,
                closing: false,
            }),
            wake: Condvar::new(),
            transcript: Arc::default(),
        };
        let view = |since| {
            serde_json::from_slice::<Value>(&snapshot(&manager, since).unwrap()).unwrap()
        };
        let current = || lock(&manager.desired).active.clone().unwrap();
        manager.command(start("first")).unwrap();
        let old = current();
        old.accept(&chunk(1, true), line(1, true), &[1., 0.]);
        old.accept(&chunk(2, false), line(2, false), &[]);
        old.offer(chunk(2, true));
        let first = view(0);
        assert_eq!(first["queued"], 1);
        assert_eq!(first["transcript"]["retained"], serde_json::json!([1, 2]));
        let since = first["transcript"]["revision"].as_u64().unwrap();
        assert!(manager.command(Command::Reset { friends: vec![] }).is_err());
        let mut changed = old.setup.options;
        changed.loopback = true;
        assert!(manager.command(Command::Options { options: changed }).is_err());
        assert!(!old.stopped());

        manager.command(start("second")).unwrap();
        let new = current();
        assert!(old.stopped() && !new.stopped());
        assert!(lock(&old.pending).is_empty());
        old.accept(&chunk(2, true), line(2, true), &[0., 1.]);
        old.offer(chunk(3, true));
        assert!(lock(&old.pending).is_empty());
        new.accept(&chunk(4, true), line(4, true), &[1., 0.]);
        let update = view(since);
        let doc = &update["transcript"];
        assert_eq!(doc["retained"], serde_json::json!([1, 4]));
        assert_eq!(doc["lines"].as_array().unwrap().len(), 1);
        assert_eq!(doc["lines"][0]["id"], 4);
        assert_eq!(doc["lines"][0]["speaker"], "Speaker 1");
        assert_eq!(doc["speakers"].as_array().unwrap().len(), 1);
        let revision = doc["revision"].as_u64().unwrap();
        assert!(view(revision)["transcript"].is_null());

        manager.command(Command::Stop).unwrap();
        manager.command(Command::Reset { friends: vec![] }).unwrap();
        new.accept(&chunk(5, true), line(5, true), &[0., 1.]);
        let reset = view(revision);
        assert_eq!(reset["status"], "Off");
        assert_eq!(reset["transcript"]["retained"], serde_json::json!([]));
        assert_eq!(reset["transcript"]["speakers"], serde_json::json!([]));
    }
}
