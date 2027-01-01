//! Physical input is produced independently of the report/deadline owner. Topology queries
//! and opening overlapping reads run on a separate worker. Ignore stale device snapshots.
mod gameinput;
mod hid;
mod inventory;
mod keys;
mod sdl;
mod windows_input;
use windows_input::{Guide, WindowsPad};

use super::{
    Pad,
    input::{CoPilot, Paddles, Sample},
    ms_ticks,
};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    platform::{Handle, Timer},
};
use gameinput::GameInput;
use hid::{Driver, Hid};
use inventory::Presence;
use keys::Keyboard;
use sdl::Sdl;
use std::{
    path::PathBuf,
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicU64, Ordering::*},
        mpsc::{self, Receiver, SyncSender, TrySendError},
    },
    thread::{self, JoinHandle},
};

#[repr(C)]
#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub struct Hardware {
    pub vendor: u16,
    pub product: u16,
}
#[repr(C)]
#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub struct Binding {
    pub id: Hardware,
    pub container: [u8; 16],
    pub flags: u32,
}
impl Binding {
    pub fn enabled(&self) -> bool {
        self.flags & 1 != 0
    }
    pub fn wireless(&self) -> bool {
        self.flags & 2 != 0
    }
    fn keypad(&self) -> bool {
        self.flags & 4 != 0
    }
    fn xbox(&self) -> bool {
        self.id.vendor == 0x045e
    }
    fn elite(&self) -> bool {
        self.xbox() && matches!(self.id.product, 0x02e3 | 0x0b00 | 0x0b05 | 0x0b22)
    }
    pub fn valid(&self, local: bool) -> bool {
        if !self.enabled() {
            return *self == Self::default();
        }
        self.flags & !7 == 0
            && self.id.vendor != 0
            && self.container != [0; 16]
            && self.container
                != [
                    0, 0, 0, 0, 0, 0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255,
                ]
            && (!self.keypad() || self.elite())
            && !(local && self.xbox() && self.id.product == 0x028e)
    }
}
pub struct Configuration {
    pub editor: isize,
    pub generation: u64,
    pub app: PathBuf,
    pub devices: [Binding; 2],
    pub owners: CoPilot,
    pub switch_id: String,
    pub switches: [u32; 19],
}
impl Configuration {
    pub fn valid(&self, local: bool) -> bool {
        let [p, c] = self.devices;
        p.valid(local)
            && c.valid(local)
            && (!c.enabled() || (p.enabled() && p.container != c.container && !c.keypad()))
            && self.owners.primary_only & self.owners.companion_only == 0
            && (self.owners.primary_only | self.owners.companion_only) & !0xf3ff == 0
            && self
                .switches
                .iter()
                .all(|&m| m.count_ones() <= 1 && m & !(super::CONTROLS & !super::PADDLES) == 0)
            && if self.switch_id.is_empty() {
                self.switches == [0; 19]
            } else {
                self.switch_id.len() == 64
                    && self.switch_id.bytes().all(|b| b.is_ascii_hexdigit())
                    && self.switches != [0; 19]
            }
    }
}
#[derive(Clone, Copy, Default)]
pub struct Frame {
    pub raw: Sample,
    pub navigation: Pad,
    pub connected: u32,
    // Candidate primary buttons on the exact sample that lost a companion.
    // This private reader-to-controller field is outside the exported Sample ABI.
    pub continuing_primary: u16,
    pub loss: u64,
}
pub struct Vibration {
    pub epoch: u64,
    pub until: i64,
    pub strength: u16,
}
pub struct Reader {
    pub rx: Receiver<Frame>,
    pub overflows: Arc<AtomicU64>,
    pub suppressed: Arc<AtomicBool>,
    pub active: Arc<AtomicBool>,
    pub cues: SyncSender<Vibration>,
    wake: Arc<Handle>,
    stop: Arc<AtomicBool>,
    worker: Option<JoinHandle<()>>,
}
struct Feed {
    output: SyncSender<Frame>,
    overflows: Arc<AtomicU64>,
    wake: Arc<Handle>,
    stop: Arc<AtomicBool>,
    notify: Arc<Handle>,
    suppressed: Arc<AtomicBool>,
    active: Arc<AtomicBool>,
    cues: Receiver<Vibration>,
}
impl Reader {
    pub fn start(cfg: Configuration, notify: Arc<Handle>) -> Option<Self> {
        let wake = Arc::new(Handle::event(false)?);
        let stop = Arc::new(AtomicBool::new(false));
        let suppressed = Arc::new(AtomicBool::new(false));
        let active = Arc::new(AtomicBool::new(false));
        let overflows = Arc::new(AtomicU64::new(0));
        let (output, rx) = mpsc::sync_channel(16);
        let (cues, cue_reader) = mpsc::sync_channel(4);
        let feed = Feed {
            output,
            overflows: overflows.clone(),
            wake: wake.clone(),
            notify: notify.clone(),
            stop: stop.clone(),
            suppressed: suppressed.clone(),
            active: active.clone(),
            cues: cue_reader,
        };
        let worker = thread::Builder::new()
            .name("ar-input".into())
            .spawn(move || {
                let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| feed.run(cfg)));
                notify.signal();
            })
            .ok()?;
        Some(Self {
            rx,
            overflows,
            suppressed,
            active,
            cues,
            wake,
            stop,
            worker: Some(worker),
        })
    }
    pub fn set_active(&self, value: bool) {
        if self.active.swap(value, AcqRel) != value {
            self.wake.signal();
        }
    }
    pub fn suppress(&self, value: bool) {
        self.suppressed.store(value, Release);
        self.wake.signal();
    }
    pub fn shutdown(&self) {
        self.stop.store(true, Release);
        self.wake.signal();
    }
}
impl Drop for Reader {
    fn drop(&mut self) {
        self.shutdown();
        if let Some(t) = self.worker.take() {
            let _ = t.join();
        }
    }
}

struct Scan {
    revision: usize,
    presence: [Presence; 2],
    raw: [Option<Hid>; 2],
}
struct Inventory {
    request: Option<SyncSender<(usize, [bool; 2])>>,
    result: Receiver<Scan>,
    worker: Option<JoinHandle<()>>,
}
impl Inventory {
    fn new(devices: [Binding; 2], wake: Arc<Handle>) -> Option<Self> {
        let (request, input) = mpsc::sync_channel::<(usize, [bool; 2])>(1);
        let (tx, result) = mpsc::sync_channel(1);
        let worker = thread::Builder::new()
            .name("ar-device-scan".into())
            .spawn(move || {
                while let Ok((revision, need)) = input.recv() {
                    let presence = inventory::scan([&devices[0], &devices[1]]);
                    let raw = std::array::from_fn(|i| {
                        if need[i] && presence[i].present && devices[i].xbox() {
                            Hid::open(&devices[i])
                        } else {
                            None
                        }
                    });
                    if tx
                        .try_send(Scan {
                            revision,
                            presence,
                            raw,
                        })
                        .is_ok()
                    {
                        wake.signal();
                    }
                }
            })
            .ok()?;
        Some(Self {
            request: Some(request),
            result,
            worker: Some(worker),
        })
    }
}
impl Drop for Inventory {
    fn drop(&mut self) {
        self.request.take();
        if let Some(t) = self.worker.take() {
            let _ = t.join();
        }
    }
}
#[derive(Default)]
struct Slot {
    fallback: Option<WindowsPad>,
    presence: Presence,
    raw: Option<Hid>,
}
#[derive(Default, Clone, Copy)]
struct Reading {
    pad: Pad,
    paddles: u8,
    token: usize,
    kind: u8,
}
impl Slot {
    fn read(
        &mut self,
        index: usize,
        b: Binding,
        game: Option<&GameInput>,
        sdl: Option<&mut Sdl>,
    ) -> Option<Reading> {
        if !self.presence.present {
            return None;
        }
        if !b.xbox() {
            let (pad, paddles, id) = sdl?.read(index)?;
            return Some(Reading {
                pad,
                paddles,
                token: id as usize,
                kind: 3,
            });
        }
        let bg = if self.presence.unique {
            game.and_then(|g| g.read(b.id))
        } else {
            None
        };
        if let Some(hid) = &mut self.raw {
            match hid.poll() {
                Ok(Some(pad)) => {
                    return Some(Reading {
                        pad,
                        paddles: bg.map_or(0, |g| g.1),
                        token: bg.map_or(0, |g| g.2),
                        kind: 1,
                    });
                }
                Err(()) => {
                    self.raw = None;
                    return None;
                }
                Ok(None) => {}
            }
        }
        bg.map(|(pad, paddles, token)| Reading {
            pad,
            paddles,
            token,
            kind: 2,
        })
        .or_else(|| {
            if !self.presence.unique {
                return None;
            }
            let target = self.fallback.as_ref()?;
            let Some(pad) = target.read() else {
                self.fallback = None;
                return None;
            };
            Some(Reading {
                pad,
                kind: 4,
                ..Default::default()
            })
        })
    }
}
#[derive(Default)]
struct Composition {
    identity: [(u8, usize); 2],
    switch_revision: u64,
    epoch: u64,
    profile: bool,
    paddles: Paddles,
}
impl Composition {
    fn compose(
        &mut self,
        cfg: &Configuration,
        readings: [Option<Reading>; 2],
        key: (u8, u8, bool, u32),
        revision: u64,
        driver: Option<(u8, u8, bool)>,
        now: i64,
    ) -> Frame {
        let [primary, companion] = readings;
        let connected = u32::from(primary.is_some())
            | (u32::from(companion.is_some()) << 1)
            | (u32::from(key.2) << 2);
        let identity = readings.map(|p| p.map_or((0, 0), |r| (r.kind, r.token)));
        let companion_left = cfg.devices[1].enabled()
            && identity[0].0 != 0
            && identity[0] == self.identity[0]
            && self.identity[1].0 != 0
            && identity[1].0 == 0
            && revision == self.switch_revision;
        let changed =
            identity != self.identity || revision != self.switch_revision || self.epoch == 0;
        if changed {
            self.identity = identity;
            self.switch_revision = revision;
            self.epoch = self.epoch.wrapping_add(1).max(1);
            self.paddles = Paddles::default();
            self.profile = false;
        }
        let navigation = primary.map_or(Pad::default(), |r| r.pad);
        let physical = readings.map(|x| {
            x.map(|r| Pad {
                buttons: r.pad.buttons & 0xf3ff,
                ..r.pad
            })
        });
        let mut pad = if cfg.devices[1].enabled() {
            cfg.owners.merge(physical[0], physical[1])
        } else {
            physical[0].unwrap_or_default()
        };
        if key.2 && key.3 != 0 {
            pad.press(key.3);
            for opposed in [3, 12] {
                if pad.buttons & opposed == opposed {
                    pad.buttons &= !opposed;
                }
            }
        }
        let mut held = 0;
        let mut taps = 0;
        if let Some(source) = primary {
            let (hardware, pressed, profile) = driver.unwrap_or_default();
            if self.profile && !profile {
                self.paddles = Paddles::default();
            }
            self.profile = profile;
            let direct = if profile {
                0
            } else {
                source.paddles | hardware
            };
            (held, taps) = self.paddles.read(direct | pressed, key.0, key.1);
            held &= direct | key.0;
            if changed {
                taps = 0;
            }
        } else {
            self.paddles = Paddles::default();
        }
        Frame {
            raw: Sample {
                at: now,
                device_epoch: self.epoch,
                pad,
                held,
                taps,
                connected: u8::from(connected != 0),
                wireless: u8::from(primary.is_some() && cfg.devices[0].wireless()),
            },
            navigation,
            connected,
            continuing_primary: if companion_left {
                // Exclude Guide, menu chords and buttons assigned only to the other player.
                navigation.buttons & 0xf3ff & !0x30 & !cfg.owners.companion_only
            } else {
                0
            },
            loss: 0,
        }
    }
}
impl Feed {
    fn run(self, cfg: Configuration) -> Option<()> {
        let hz = qpc_frequency();
        let timer = Timer::new(hz)?;
        let has_pad = cfg.devices[0].enabled();
        let apartment = crate::platform::Apartment::mta();
        let guide = cfg.devices[0].xbox().then(Guide::new).flatten();
        let scanner = if has_pad {
            Some(Inventory::new(cfg.devices, self.wake.clone())?)
        } else {
            None
        };
        let permanent = !cfg.switch_id.is_empty() || cfg.devices[0].keypad();
        let open_keyboard = || {
            Keyboard::open(
                cfg.generation,
                cfg.devices[0].keypad(),
                cfg.switch_id.clone(),
                cfg.switches,
            )
        };
        let mut keyboard = if permanent {
            Some(open_keyboard()?)
        } else {
            None
        };
        let game = cfg
            .devices
            .iter()
            .any(|b| b.enabled() && b.xbox())
            .then(|| GameInput::open(self.wake.clone()))
            .flatten();
        let mut sdl = cfg
            .devices
            .iter()
            .any(|b| b.enabled() && !b.xbox())
            .then(|| Sdl::new(&cfg.app))
            .flatten();
        let mut driver = None::<Driver>;
        let mut slots = [Slot::default(), Slot::default()];
        let mut next = 0;
        let mut revision = 0;
        let mut composition = Composition::default();
        let mut next_driver = 0;
        while !self.stop.load(Acquire) {
            let start = qpc_now();
            if !permanent {
                if keys::requested(cfg.generation) {
                    if keyboard.is_none() {
                        keyboard = open_keyboard();
                    }
                } else {
                    keyboard = None;
                }
            }
            let key = keyboard
                .as_mut()
                .map(|k| k.sample(self.suppressed.load(Acquire) || keys::editing(cfg.editor)))
                .unwrap_or_default();
            let change = game.as_ref().map_or(0, GameInput::revision);
            if change != revision {
                revision = change;
                next = 0;
                // Until the physical inventory confirms the replacement, no ID-only binding is safe.
                for slot in &mut slots {
                    slot.presence.unique = false;
                    slot.fallback = None;
                }
            }
            if let Some(s) = sdl.as_ref() {
                s.update();
            }
            if let Some(scan) = &scanner {
                match scan.result.try_recv() {
                    Ok(found) if found.revision == revision => {
                        for (i, raw) in found.raw.into_iter().enumerate() {
                            let slot = &mut slots[i];
                            slot.presence = found.presence[i];
                            if !slot.presence.unique {
                                slot.fallback = None;
                            } else if apartment.is_some()
                                && slot.fallback.is_none()
                                && cfg.devices[i].xbox()
                            {
                                slot.fallback = WindowsPad::find(cfg.devices[i].id);
                            }
                            if !slot.presence.present {
                                slot.raw = None;
                                if let Some(s) = sdl.as_mut() {
                                    s.forget(i);
                                }
                            } else if cfg.devices[i].xbox() {
                                if slot.raw.is_none() {
                                    slot.raw = raw;
                                }
                            } else if let Some(s) = sdl.as_mut() {
                                s.bind(i, &cfg.devices[i]);
                            }
                        }
                    }
                    Err(mpsc::TryRecvError::Disconnected) => return None,
                    _ => {}
                }
                if start >= next || keyboard.as_ref().is_some_and(|k| k.changed) {
                    next = start + hz / 2;
                    let need = std::array::from_fn(|i| slots[i].raw.is_none());
                    let _ = scan.request.as_ref()?.try_send((revision, need));
                }
            }
            if cfg.devices[0].elite() && slots[0].presence.unique {
                if driver.is_none() && start >= next_driver {
                    driver = Driver::open();
                    next_driver = start + hz * 2;
                }
                if driver.as_mut().is_some_and(|d| d.refresh().is_err()) {
                    driver = None;
                    next_driver = start + hz;
                }
            } else {
                driver = None;
            }
            let mut readings = std::array::from_fn(|i| {
                slots[i].read(i, cfg.devices[i], game.as_ref(), sdl.as_mut())
            });
            if let Some(r) = &mut readings[0]
                && guide.as_ref().is_some_and(Guide::down)
            {
                r.pad.buttons |= 0x400;
            }
            let paddles = driver.as_mut().and_then(|d| d.sample(cfg.devices[0].id));
            let before = composition.epoch;
            let mut frame = composition.compose(
                &cfg,
                readings,
                key,
                keyboard.as_ref().map_or(0, |k| k.revision),
                paddles,
                qpc_now(),
            );
            if before != composition.epoch {
                if let Some(s) = sdl.as_mut() {
                    s.vibrate(0, 0);
                }
                if let Some(w) = slots[0].fallback.as_mut() {
                    w.expire(i64::MAX);
                }
            }
            if let Some(w) = slots[0].fallback.as_mut() {
                w.expire(frame.raw.at);
            }
            for cue in self.cues.try_iter().take(4) {
                if cue.epoch == composition.epoch && (cue.strength == 0 || cue.until > frame.raw.at)
                {
                    let duration = (cue.until.saturating_sub(frame.raw.at).saturating_mul(1000)
                        / hz)
                        .clamp(0, 5000);
                    if let Some(w) = slots[0].fallback.as_mut() {
                        w.set(cue.strength, cue.until);
                    } else if let Some(s) = sdl.as_mut() {
                        s.vibrate(cue.strength, duration as u32);
                    }
                }
            }
            let idle = frame.connected == 0 && !self.active.load(Acquire) && keyboard.is_none();
            frame.loss = self.overflows.load(Acquire);
            match self.output.try_send(frame) {
                Ok(()) => {}
                Err(TrySendError::Full(_)) => {
                    self.overflows.fetch_add(1, AcqRel);
                }
                Err(TrySendError::Disconnected(_)) => break,
            }
            self.notify.signal();
            let until = start + ms_ticks(if idle { 100.0 } else { 4.0 }, hz);
            if !timer.wait(&self.wake, qpc_now(), until) {
                break;
            }
        }
        Some(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn reject_ambiguous_local_virtual_identity() {
        let xbox = Binding {
            id: Hardware {
                vendor: 0x045e,
                product: 0x028e,
            },
            container: [1; 16],
            flags: 1,
        };
        assert!(!xbox.valid(true));
        assert!(xbox.valid(false));
    }
    #[test]
    fn companion_loss_marks_only_the_same_primary_and_only_once() {
        let cfg = Configuration {
            editor: 0,
            generation: 1,
            app: PathBuf::new(),
            devices: [Binding { flags: 1, ..Default::default() }; 2],
            owners: CoPilot { companion_only: 0x2000, ..Default::default() },
            switch_id: String::new(),
            switches: [0; 19],
        };
        let primary = Reading {
            pad: Pad { buttons: 0x3430, ..Default::default() },
            kind: 2,
            token: 7,
            ..Default::default()
        };
        let companion = Reading { token: 8, ..primary };
        let pair = [Some(primary), Some(companion)];
        let mut state = Composition::default();
        let mut read = |at, readings, revision| {
            state.compose(&cfg, readings, (0, 0, false, 0), revision, None, at)
        };
        let both = read(10, pair, 1);
        let left = read(14, [Some(primary), None], 1);
        assert_ne!(both.raw.device_epoch, left.raw.device_epoch);
        assert_eq!(left.continuing_primary, 0x1000);
        assert_eq!(read(18, [Some(primary), None], 1).continuing_primary, 0);
        assert_eq!(read(22, pair, 1).continuing_primary, 0);
        let replacement = Reading { token: 9, ..primary };
        assert_eq!(read(26, [Some(replacement), None], 1).continuing_primary, 0);
        read(30, pair, 1);
        assert_eq!(read(34, [Some(primary), None], 2).continuing_primary, 0);
        read(38, pair, 2);
        assert_eq!(read(42, [None, Some(companion)], 2).continuing_primary, 0);
    }
    #[test]
    fn switch_tap_and_guide_do_not_cross_owners() {
        let cfg = Configuration {
            editor: 0,
            generation: 1,
            app: PathBuf::new(),
            devices: [Binding::default(); 2],
            owners: CoPilot::default(),
            switch_id: "F".repeat(64),
            switches: [1; 19],
        };
        let mut merge = Composition::default();
        let read = Reading {
            pad: Pad {
                buttons: 0x402,
                ..Default::default()
            },
            kind: 1,
            ..Default::default()
        };
        let first = merge.compose(&cfg, [Some(read), None], (0, 0, true, 1), 1, None, 1);
        assert_eq!(first.navigation.buttons, 0x402);
        assert_eq!(first.raw.pad.buttons, 0);
        let second = merge.compose(&cfg, [None, None], (0, 0, true, 1), 1, None, 2);
        assert_ne!(first.raw.device_epoch, second.raw.device_epoch);
        assert_eq!(second.raw.pad.buttons, 1);
    }
}
