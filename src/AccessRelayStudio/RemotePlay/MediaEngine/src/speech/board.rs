//! Native 20 ms shortcut polling and serial cue playback. The control plane
//! only attempts a bounded send. No key, file, device or model I/O runs there.
use super::{response, settings, wire};
use crate::{
    abi::ffi_guard,
    audio::playback,
    control::bus::Port,
    d3d12::{qpc_frequency, qpc_now},
    engine::{Error, invalid, state},
    platform::{Apartment, Handle},
};
use serde::Deserialize;
use serde_json::json;
use std::{
    collections::{HashMap, HashSet, VecDeque},
    fs::File,
    path::PathBuf,
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering::*},
        mpsc::{self, Receiver, SyncSender},
    },
    thread,
};
use windows::Win32::UI::Input::{
    KeyboardAndMouse::GetAsyncKeyState,
    XboxController::{XINPUT_STATE, XInputGetState},
};

type Id = [u8; 16];
const DUCK: Id = 0xfbe47365cdbc4499b757b600b9ba8423_u128.to_be_bytes();
pub(crate) const MAX_QUEUE: usize = 64;
const IGNORE_KEYS: u32 = 1;
const BLOCKED: u32 = 2;
const BUSY: &str = "Stop speech or live voice on this destination before playing a sound.";

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Clip {
    id: String,
    name: String,
    duration_ms: usize,
    binding: i32,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Config {
    directory: PathBuf,
    destination: String,
    output: String,
    enabled: bool,
    sounds: Vec<Clip>,
}
struct Catalog {
    directory: PathBuf,
    destination: String,
    output: String,
    enabled: bool,
    sounds: HashMap<Id, Clip>,
    keys: Vec<(i32, Id)>,
    pad: bool,
}
impl Config {
    fn prepare(self) -> Result<Catalog, Error> {
        if !self.directory.is_absolute()
            || !matches!(self.destination.as_str(), "headphones" | "virtual" | "xbox")
            || self.output.contains('\0')
            || self.output.len() > 4096
        {
            return Err(invalid("soundboard destination"));
        }
        let mut sounds = HashMap::new();
        let mut keys = Vec::new();
        let mut used = HashSet::new();
        for clip in self.sounds {
            if clip.id.len() != 32
                || clip.name.len() > 1024
                || !(100..=30000).contains(&clip.duration_ms)
            {
                return Err(invalid("soundboard clip"));
            }
            let id = u128::from_str_radix(&clip.id, 16)
                .map_err(|_| invalid("soundboard ID"))?
                .to_be_bytes();
            if clip.binding != 0 {
                let key = clip.binding;
                let valid = matches!(key,48..=57|65..=90|96..=105|112..=119|121..=123)
                    || key < 0
                        && key.unsigned_abs() <= 32768
                        && key.unsigned_abs().is_power_of_two();
                if !valid || !used.insert(key) {
                    return Err(invalid("soundboard shortcut"));
                }
                if self.enabled {
                    keys.push((key, id));
                }
            }
            if id == [0; 16] || sounds.insert(id, clip).is_some() {
                return Err(invalid("soundboard ID"));
            }
        }
        Ok(Catalog {
            directory: self.directory,
            destination: self.destination,
            output: self.output,
            enabled: self.enabled,
            sounds,
            pad: keys.iter().any(|(key, _)| *key < 0),
            keys,
        })
    }
}
struct Script {
    owner: Weak<Port>,
    epoch: u64,
    at: i64,
    id: Id,
    stop: u64,
}
impl Script {
    fn current(&self) -> bool {
        self.owner
            .upgrade()
            .is_some_and(|p| p.alive() && p.epoch.load(Acquire) == self.epoch)
    }
}
struct Cue {
    id: Id,
    owner: Option<Script>,
    preview: Option<Vec<f32>>,
}
struct Queue {
    catalog: Arc<Catalog>,
    pending: VecDeque<Cue>,
    playing: Option<String>,
    error: String,
    scripted: bool,
}
struct Board {
    ticket: u64,
    stop: AtomicBool,
    flags: AtomicU32,
    generation: AtomicU64,
    interrupt: AtomicU64,
    scripts: SyncSender<Script>,
    lost: AtomicBool,
    poll: Handle,
    play: Handle,
    queue: Mutex<Queue>,
}
static BOARD: Mutex<Option<Arc<Board>>> = Mutex::new(None);

pub(crate) fn play_scripts(port: &Arc<Port>, epoch: u64, at: i64, ids: &[Id]) -> usize {
    let Ok(board) = BOARD.try_lock() else {
        return 0;
    };
    let Some(board) = board.as_ref() else {
        return 0;
    };
    if board.stop.load(Acquire) || board.flags.load(Acquire) & BLOCKED != 0 {
        return 0;
    }
    // One interrupt barrier for the whole sample. A stop during submission
    // invalidates its remaining cues too. Never skip ahead on a full FIFO.
    let stop = board.interrupt.load(Acquire);
    let mut accepted = 0;
    for &id in ids {
        let script = Script { owner: Arc::downgrade(port), epoch, at, id, stop };
        if board.scripts.try_send(script).is_err() {
            board.lost.store(true, Release);
            break;
        }
        accepted += 1;
    }
    board.poll.signal();
    accepted
}
impl Board {
    fn open(ticket: u64, catalog: Catalog) -> Result<Arc<Self>, Error> {
        let (scripts, rx) = mpsc::sync_channel(MAX_QUEUE);
        let board = Arc::new(Self {
            ticket,
            stop: AtomicBool::new(false),
            flags: AtomicU32::new(0),
            generation: AtomicU64::new(1),
            interrupt: AtomicU64::new(1),
            scripts,
            lost: AtomicBool::new(false),
            poll: Handle::event(false).ok_or_else(|| state("No shortcut event"))?,
            play: Handle::event(false).ok_or_else(|| state("No playback event"))?,
            queue: Mutex::new(Queue {
                catalog: Arc::new(catalog),
                pending: VecDeque::with_capacity(MAX_QUEUE),
                playing: None,
                error: String::new(),
                scripted: false,
            }),
        });
        let poller = board.clone();
        thread::Builder::new()
            .name("ar-board-input".into())
            .spawn(move || poller.listen(rx))
            .map_err(|_| state("Cannot start soundboard input"))?;
        let player = board.clone();
        if thread::Builder::new()
            .name("ar-board-play".into())
            .spawn(move || player.output())
            .is_err()
        {
            board.close();
            return Err(state("Cannot start soundboard playback"));
        }
        Ok(board)
    }
    fn reset(&self, q: &mut Queue) {
        self.generation.fetch_add(1, AcqRel);
        q.pending.clear();
        q.playing = None;
        q.scripted = false;
    }
    fn stop_playing(&self) {
        let mut q = self.queue.lock().unwrap();
        self.interrupt.fetch_add(1, AcqRel);
        self.reset(&mut q);
        q.error.clear();
    }
    fn close(&self) {
        self.stop.store(true, Release);
        self.stop_playing();
        self.poll.signal();
        self.play.signal();
    }
    fn enqueue(
        &self,
        cue: Cue,
        scripted: bool,
        source: Option<&Arc<Catalog>>,
    ) -> Result<(), Error> {
        let mut q = self.queue.lock().unwrap();
        if self.stop.load(Acquire)
            || source.is_some_and(|s| !Arc::ptr_eq(s, &q.catalog))
            || cue
                .owner
                .as_ref()
                .is_some_and(|s| self.interrupt.load(Acquire) != s.stop)
        {
            return Ok(());
        }
        if self.flags.load(Acquire) & BLOCKED != 0 {
            return Err(state(BUSY));
        }
        if cue.preview.is_none() && !q.catalog.sounds.contains_key(&cue.id) {
            return Err(state("Sound no longer available."));
        }
        if !scripted {
            self.interrupt.fetch_add(1, AcqRel);
            self.reset(&mut q);
        } else if !q.scripted {
            self.reset(&mut q);
        }
        if q.pending.len() >= MAX_QUEUE {
            return Err(state("The sound queue is full."));
        }
        q.scripted = scripted;
        q.error.clear();
        q.pending.push_back(cue);
        self.play.signal();
        Ok(())
    }
    fn listen(&self, rx: Receiver<Script>) {
        let mut current = None;
        let mut down = HashSet::with_capacity(80);
        while !self.stop.load(Acquire) {
            if self.lost.swap(false, AcqRel) {
                self.queue.lock().unwrap().error = "The sound queue is full.".into();
            }
            for script in rx.try_iter().take(MAX_QUEUE) {
                let age = qpc_now() - script.at;
                if !(0..=qpc_frequency()).contains(&age) || !script.current() {
                    continue;
                }
                let owner = script.owner.clone();
                let cue = Cue {
                    id: script.id,
                    owner: Some(script),
                    preview: None,
                };
                if let Err((_, message)) = self.enqueue(cue, true, None) {
                    if let Some(port) = owner.upgrade() {
                        port.events_lost.fetch_add(1, Relaxed);
                    }
                    self.queue.lock().unwrap().error = message;
                }
            }
            let catalog = self.queue.lock().unwrap().catalog.clone();
            let prime = current
                .as_ref()
                .is_none_or(|old| !Arc::ptr_eq(old, &catalog));
            if prime {
                down.clear();
                current = Some(catalog.clone());
            }
            if !catalog.keys.is_empty() {
                let buttons = if catalog.pad { buttons() } else { 0 };
                if let Some(id) = pressed(&catalog.keys, &mut down, buttons, |code| unsafe {
                    GetAsyncKeyState(code) < 0
                }) && !prime
                    && self.flags.load(Acquire) == 0
                    && let Err((_, message)) = self.enqueue(
                        Cue {
                            id,
                            owner: None,
                            preview: None,
                        },
                        false,
                        Some(&catalog),
                    )
                {
                    self.queue.lock().unwrap().error = message;
                }
            }
            self.poll.wait(if catalog.keys.is_empty() {
                u32::MAX
            } else {
                20
            });
        }
    }
    fn output(&self) {
        let mut cached_duck = None;
        while !self.stop.load(Acquire) {
            let (cue, catalog, generation) = {
                let mut q = self.queue.lock().unwrap();
                let Some(cue) = q.pending.pop_front() else {
                    drop(q);
                    self.play.wait(u32::MAX);
                    continue;
                };
                let name = q
                    .catalog
                    .sounds
                    .get(&cue.id)
                    .map_or("Preview", |clip| &clip.name)
                    .to_string();
                q.playing = Some(name);
                (cue, q.catalog.clone(), self.generation.load(Acquire))
            };
            let cancelled = || {
                self.stop.load(Acquire)
                    || self.generation.load(Acquire) != generation
                    || cue.owner.as_ref().is_some_and(|s| !s.current())
            };
            let result = (|| {
                if cancelled() {
                    return Ok(());
                }
                let _mta = Apartment::mta().ok_or("Cannot initialize soundboard playback.")?;
                let clip;
                let (samples, destination) = if let Some(preview) = cue.preview.as_deref() {
                    (preview, "headphones")
                } else if cue.id == DUCK {
                    (
                        cached_duck.get_or_insert_with(quack).as_slice(),
                        catalog.destination.as_str(),
                    )
                } else {
                    clip = read(&catalog, cue.id)?;
                    (clip.as_slice(), catalog.destination.as_str())
                };
                playback::play(samples, destination, &catalog.output, cancelled)
            })();
            let mut q = self.queue.lock().unwrap();
            if self.generation.load(Acquire) == generation {
                q.playing = None;
                if let Err(error) = result
                    && !cancelled()
                {
                    self.reset(&mut q);
                    q.error = error;
                }
                if q.pending.is_empty() {
                    q.scripted = false;
                }
            }
        }
    }
}
fn buttons() -> i32 {
    let mut bits = 0;
    for i in 0..4 {
        let mut state = XINPUT_STATE::default();
        if unsafe { XInputGetState(i, &mut state) } == 0 {
            let p = state.Gamepad;
            bits |= i32::from(p.wButtons.0 & 0xf3ff)
                | i32::from(p.bLeftTrigger > 30) << 10
                | i32::from(p.bRightTrigger > 30) << 11;
        }
    }
    bits
}
fn pressed(
    keys: &[(i32, Id)],
    down: &mut HashSet<i32>,
    buttons: i32,
    key_down: impl Fn(i32) -> bool,
) -> Option<Id> {
    let mut selected = None;
    for &(code, id) in keys {
        let held = if code > 0 {
            key_down(code)
        } else {
            buttons & -code != 0
        };
        if !held {
            down.remove(&code);
        } else if down.insert(code) {
            selected = Some(id);
        }
    }
    selected
}
fn read(catalog: &Catalog, id: Id) -> Result<Vec<f32>, String> {
    const INVALID: &str = "The saved sound is unavailable or damaged.";
    let clip = catalog.sounds.get(&id).ok_or(INVALID)?;
    let file = catalog
        .directory
        .join(format!("{:032x}.pcm", u128::from_be_bytes(id)));
    let mut file = File::open(file).map_err(|_| INVALID)?;
    let count = clip.duration_ms * 48;
    if file.metadata().map_err(|_| INVALID)?.len() != count as u64 * 4 {
        return Err(INVALID.into());
    }
    let mut samples = vec![0.; count];
    wire::read_f32(&mut file, &mut samples)?;
    Ok(samples)
}

// Preserve the seeded starter cue. Generated once on first play, off the input thread.
fn quack() -> Vec<f32> {
    const MAX: i32 = i32::MAX;
    let mut seed = [0; 56];
    let mut prior = 161803398 - 73;
    seed[55] = prior;
    let mut next = 1;
    for i in 1..55 {
        let at = i * 21 % 55;
        seed[at] = next;
        next = prior - next;
        if next < 0 {
            next += MAX;
        }
        prior = seed[at];
    }
    for _ in 0..4 {
        for i in 1..56 {
            let previous = seed[1 + (i + 30) % 55];
            seed[i] -= previous;
            if seed[i] < 0 {
                seed[i] += MAX;
            }
        }
    }
    let (mut phase, mut jitter) = (0_f64, 0.);
    (0..460 * 48)
        .map(|i| {
            let index = 1 + i % 55;
            let mut random = seed[index] - seed[1 + (i + 21) % 55];
            if random < 0 {
                random += MAX;
            }
            seed[index] = random;
            let noise = 2. * f64::from(random) / f64::from(MAX) - 1.;
            let t = i as f64 / 48000.;
            jitter = 0.93 * jitter + 0.07 * noise;
            let pitch = 205. + 115. * (1. - (-t * 48.).exp()) - 320. * t
                + 32. * jitter
                + 4. * (130. * t).sin();
            phase += std::f64::consts::TAU * pitch / 48000.;
            let envelope = (1. - (-t * 180.).exp()) / (1. + ((t - 0.315) * 44.).exp());
            let mut value = 0.;
            for h in 1..=19 {
                let h = h as f64;
                let hz = pitch * h;
                let gain = (-((hz - 850. - 320. * (-12. * t).exp()) / 330.).powi(2)).exp()
                    + 0.7 * (-((hz - 1670.) / 420.).powi(2)).exp()
                    + 0.25 * (-((hz - 3100.) / 650.).powi(2)).exp();
                value += gain * (h * phase + 0.2 * h * h).sin();
            }
            (0.72
                * envelope
                * (0.85 + 0.15 * (phase / 2.).sin())
                * (0.52 * value + 0.09 * noise).tanh()) as f32
        })
        .collect()
}

fn owner(ticket: u64) -> Result<Arc<Board>, Error> {
    BOARD
        .lock()
        .map_err(|_| state("Soundboard unavailable"))?
        .as_ref()
        .filter(|b| b.ticket == ticket)
        .cloned()
        .ok_or_else(|| state("Soundboard closed"))
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_board_config_v1(ticket: u64, data: *const u8, len: usize) -> i32 {
    ffi_guard(|| {
        if ticket == 0 {
            return Err(invalid("soundboard owner"));
        }
        let cfg: Config = unsafe { settings(data, len, 4 << 20) }?;
        let catalog = cfg.prepare()?;
        let mut current = BOARD.lock().map_err(|_| state("Soundboard unavailable"))?;
        if let Some(board) = current.as_ref().filter(|b| b.ticket == ticket) {
            let mut q = board
                .queue
                .lock()
                .map_err(|_| state("Soundboard unavailable"))?;
            board.interrupt.fetch_add(1, AcqRel);
            board.reset(&mut q);
            q.catalog = Arc::new(catalog);
            q.error.clear();
            board.poll.signal();
        } else {
            let board = Board::open(ticket, catalog)?;
            if let Some(previous) = current.replace(board) {
                previous.close();
            }
        }
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_board_action_v1(
    ticket: u64,
    action: u32,
    flags: u32,
    id: *const u8,
    pcm: *const f32,
    count: usize,
) -> i32 {
    ffi_guard(|| {
        if action == 2 {
            let mut current = BOARD.lock().map_err(|_| state("Soundboard unavailable"))?;
            if current.as_ref().is_some_and(|s| s.ticket == ticket)
                && let Some(board) = current.take()
            {
                board.close();
            }
            return Ok(());
        }
        let board = owner(ticket)?;
        match action {
            0 if flags & !(IGNORE_KEYS | BLOCKED) == 0 => {
                let old = board.flags.swap(flags, AcqRel);
                if old & BLOCKED == 0 && flags & BLOCKED != 0 {
                    board.stop_playing();
                }
                board.poll.signal();
            }
            1 => board.stop_playing(),
            3 | 4 if !id.is_null() => {
                let id = unsafe { std::ptr::read(id.cast::<Id>()) };
                board.enqueue(
                    Cue {
                        id,
                        owner: None,
                        preview: None,
                    },
                    action == 4,
                    None,
                )?;
            }
            5 if !pcm.is_null() && (4800..=1440000).contains(&count) => {
                let preview = unsafe { std::slice::from_raw_parts(pcm, count) }.to_owned();
                if preview.iter().any(|x| !x.is_finite()) {
                    return Err(invalid("sound preview"));
                }
                board.enqueue(
                    Cue {
                        id: [0; 16],
                        owner: None,
                        preview: Some(preview),
                    },
                    false,
                    None,
                )?;
            }
            _ => return Err(invalid("soundboard action")),
        }
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_board_status_v1(
    ticket: u64,
    out: *mut u8,
    size: usize,
    written: *mut usize,
) -> i32 {
    ffi_guard(|| {
        let board = owner(ticket)?;
        let q = board
            .queue
            .lock()
            .map_err(|_| state("Soundboard unavailable"))?;
        let status = json!({"enabled":q.catalog.enabled,"busy":q.playing.is_some() || !q.pending.is_empty(),
            "playing":q.playing,"error":q.error});
        drop(q);
        unsafe { response(out, size, written, status) }
    })
}

#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn primed_keyboard_and_controller_require_release_before_retrigger() {
        let keys = [(65, [1; 16]), (-1024, [2; 16])];
        let mut down = HashSet::new();
        let _ = pressed(&keys, &mut down, 1024, |_| true);
        assert_eq!(pressed(&keys, &mut down, 1024, |_| true), None);
        assert_eq!(pressed(&keys, &mut down, 0, |_| false), None);
        assert_eq!(pressed(&keys, &mut down, 0, |_| true), Some([1; 16]));
        assert_eq!(pressed(&keys, &mut down, 1024, |_| true), Some([2; 16]));
        assert_eq!(pressed(&keys, &mut down, 1024, |_| true), None);
    }
    #[test]
    fn cue_is_finite_and_exactly_460ms() {
        let pcm = quack();
        assert_eq!(pcm.len(), 460 * 48);
        assert!(pcm.iter().all(|x| x.is_finite() && x.abs() <= 1.));
        assert!(pcm.iter().any(|x| x.abs() > 0.01));
    }
}
