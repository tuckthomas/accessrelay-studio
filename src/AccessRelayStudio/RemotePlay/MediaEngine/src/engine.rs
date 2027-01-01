//! Process-wide experimental engine boundary. A numeric handle can only select a live
//! generation. The media pointer is borrowed during open under the host's session gate.
use crate::{
    abi::*,
    control::{
        CONTROLS,
        bus::{Command, Event, Port, Snapshot},
        devices::{Binding, Configuration},
        input::{CoPilot, MotionMode, Navigation, Owner, Settings},
        runtime::{Destination, Runtime, Setup},
        scheduler::Config,
    },
    d3d12::qpc_now,
    session::MediaSession,
    video,
};
use std::{
    ffi::c_void,
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering::*},
    },
};
pub(crate) type Error = (i32, String);
pub(crate) fn invalid(name: &str) -> Error {
    (AR_ERR_INVALID_ARG, format!("Invalid {name}"))
}
pub(crate) fn state(name: &str) -> Error {
    (AR_ERR_STATE, name.into())
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Options {
    pub shot: Config,
    pub devices: [Binding; 2],
    pub deadzones: [f64; 2],
    pub smoothing: [f64; 2],
    pub volume: f64,
    pub strength: f64,
    pub ping_ms: f64,
    pub sticky: u32,
    pub ping_kind: u32,
    pub route: u32,
    pub flags: u32,
    pub primary_only: u16,
    pub companion_only: u16,
    pub owners: [u32; 3],
    pub step: u32,
    pub activate: u32,
    pub debounce: u32,
    pub switches: [u32; 19],
    pub switch_id: [u8; 64],
    pub editor: isize,
}
pub(crate) struct Engine {
    id: u64,
    pub control: Runtime,
    pub practice: Mutex<Option<crate::control::practice::Session>>,
    pub vision: Mutex<crate::vision::pipeline::Manager>,
    pub recordings: Mutex<crate::recording::Manager>,
    pub source: Option<Arc<video::State>>,
    pub(crate) remote: Option<crate::control::route::Remote>,
    pub(crate) local_allowed: bool,
}
impl Engine {
    pub fn port(&self) -> &Arc<Port> {
        &self.control.port
    }
}
static CURRENT: Mutex<Option<Arc<Engine>>> = Mutex::new(None);
static IDS: AtomicU64 = AtomicU64::new(1);
pub(crate) fn engine(id: u64) -> Result<Arc<Engine>, Error> {
    CURRENT
        .lock()
        .map_err(|_| state("Engine registry unavailable"))?
        .as_ref()
        .filter(|e| e.id == id)
        .cloned()
        .ok_or_else(|| state("Session expired"))
}
fn owner(id: u32) -> Result<Owner, Error> {
    match id {
        0 => Ok(Owner::Primary),
        1 => Ok(Owner::Companion),
        2 => Ok(Owner::Strongest),
        _ => Err(invalid("co-pilot axis")),
    }
}
impl Options {
    fn setup(
        self,
        media: Option<&MediaSession>,
        variation: crate::control::variation::Motion,
        scripts: crate::control::scripts::Scripts,
    ) -> Result<Setup, Error> {
        if self.shot.generation > i64::MAX as u64
            || self.flags & !31 != 0
            || self.ping_kind > 3
            || !(0.0..=2000.0).contains(&self.ping_ms)
        {
            return Err(invalid("engine settings"));
        }
        let mut app = std::env::current_exe().map_err(|_| state("Missing application root"))?;
        if !app.pop() || !app.is_absolute() {
            return Err(invalid("application folder"));
        }
        let destination = match self.route {
            0 => Destination::Observe,
            1 if media.is_none() && self.flags & 4 != 0 => Destination::Local,
            2 if self.flags & 4 != 0 => {
                let endpoint = media
                    .and_then(MediaSession::controller_endpoint)
                    .ok_or_else(|| state("No active media endpoint"))?;
                Destination::Stream(endpoint)
            }
            _ => return Err(invalid("destination or exclusive ownership")),
        };
        let owners = CoPilot {
            primary_only: self.primary_only,
            companion_only: self.companion_only,
            left: owner(self.owners[0])?,
            right: owner(self.owners[1])?,
            triggers: owner(self.owners[2])?,
        };
        let switch_id = if self.switch_id == [0; 64] {
            String::new()
        } else {
            std::str::from_utf8(&self.switch_id)
                .map_err(|_| invalid("switch identity"))?
                .to_owned()
        };
        let input = Configuration {
            generation: self.shot.generation,
            editor: self.editor,
            app,
            devices: self.devices,
            owners,
            switch_id,
            switches: self.switches,
        };
        let manual = Settings {
            deadzone: self.deadzones,
            smoothing_ms: self.smoothing,
            sticky: self.sticky,
            reserved: 0,
        };
        let navigation = if self.flags & 2 != 0 {
            Some(
                Navigation::new(
                    (self.step != 0).then_some(self.step),
                    self.activate,
                    i64::from(self.debounce),
                )
                .ok_or_else(|| invalid("switch navigation"))?,
            )
        } else {
            None
        };
        Ok(Setup {
            input,
            manual,
            shot: self.shot,
            variation,
            scripts,
            navigation,
            destination,
            feed: media.map(|s| s.video.measurements.clone()),
            enabled: self.flags & 8 != 0,
            adaptive: self.flags & 1 != 0,
            timing: self.flags & 16 != 0,
            saved: (self.ping_kind != 0).then_some((self.ping_kind, self.ping_ms)),
            volume: self.volume,
            strength: self.strength,
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_open_v2(
    media: *mut c_void,
    cfg: *const Options,
    bytes: usize,
    snapshot_bytes: usize,
    event_bytes: usize,
    variation: *const u8,
    length: usize,
    seed: u64,
    profile: *const u8,
    profile_length: usize,
    out: *mut u64,
) -> i32 {
    ffi_guard(|| {
        if cfg.is_null() || !cfg.is_aligned() || out.is_null() || !out.is_aligned() {
            return Err(invalid("open pointer"));
        }
        unsafe {
            out.write(0);
        }
        if bytes != size_of::<Options>()
            || snapshot_bytes != size_of::<Snapshot>()
            || event_bytes != size_of::<Event>()
        {
            return Err((AR_ERR_ABI_MISMATCH, "Engine structure size mismatch".into()));
        }
        let mut lock = CURRENT
            .lock()
            .map_err(|_| state("Engine registry unavailable"))?;
        if lock.is_some() {
            return Err(state("Another controller session is active"));
        }
        let media = unsafe { media.cast::<MediaSession>().as_ref() };
        let cfg = unsafe { cfg.read() };
        let motion =
            unsafe { crate::control::variation::Motion::read(&cfg.shot, variation, length, seed) }
                .ok_or_else(|| invalid("stroke settings"))?;
        if profile.is_null() || !(1..=64 << 20).contains(&profile_length) {
            return Err(invalid("script profile size"));
        }
        let scripts = crate::control::scripts::Scripts::decode(unsafe {
            std::slice::from_raw_parts(profile, profile_length)
        })?;
        let setup = cfg.setup(media, motion, scripts)?;
        let control = Runtime::start(setup)
            .ok_or_else(|| state("Invalid settings or an active device owner"))?;
        let id = IDS.fetch_add(1, Relaxed);
        *lock = Some(Arc::new(Engine {
            id,
            control,
            practice: Default::default(),
            vision: Default::default(),
            recordings: Default::default(),
            source: media.map(|s| s.video.clone()),
            remote: media.and_then(MediaSession::controller_endpoint),
            local_allowed: media.is_none()
                && cfg.flags & 4 != 0
                && cfg.devices.iter().all(|d| d.valid(true)),
        }));
        if let Some(e) = lock.as_ref() {
            crate::recording::resume_game(e.port());
        }
        unsafe {
            out.write(id);
        }
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn ar_engine_command_v1(
    id: u64,
    generation: u64,
    epoch: u64,
    op: u32,
    value: u64,
) -> i32 {
    ffi_guard(|| {
        let e = engine(id)?;
        let port = e.port();
        if port.generation != generation || !port.alive() {
            return Err(state("Engine generation expired"));
        }
        // Disarm is unconditionally available, including while the command queue is full.
        if op == 12 && value == 0 {
            port.muted.store(true, Release);
            port.revoke();
            return Ok(());
        }
        if op == 1 && value == 0 {
            port.revoke();
            return Ok(());
        }
        if op == 10 && value == 0 {
            port.set_scripts(false);
            return Ok(());
        }
        if op == 2 && value == 1 {
            port.suppressed.store(true, Release);
            port.revoke();
            return Ok(());
        }
        // Only the route coordinator resumes a completed, still-current exchange.
        if op == 14 && value == 0 && !port.destination.pending() {
            port.muted.store(false, Release);
            port.revoke();
            return Ok(());
        }
        if port.epoch.load(Acquire) != epoch {
            return Err(state("Controller ownership changed"));
        }
        let roles = port.policy_roles.load(Acquire) as u32;
        let command = match op {
            1 if value == 1 => Command::Arm(true),
            2 if value == 0 => {
                port.suppressed.store(false, Release);
                port.revoke();
                return Ok(());
            }
            3 if value <= 2 => Command::Menu(value as u32),
            4 if value == 0 => Command::StopMotion,
            5 if value <= 1 && roles & crate::motion_v1::PILOT != 0 => {
                Command::StartMotion(MotionMode::Offline {
                    wireless_remote: value != 0,
                })
            }
            6 if value >> 32 == 0
                && roles & crate::motion_v1::HOLD != 0
                && (roles & crate::motion_v1::PULSE == 0 || value as u32 == crate::control::LT)
                && (value as u32).count_ones() == 1
                && value as u32 & !CONTROLS == 0 =>
            {
                Command::StartMotion(MotionMode::Hold {
                    control: value as u32,
                    right: roles & crate::motion_v1::RIGHT != 0,
                    allow_manual: roles & crate::motion_v1::ALLOW_MANUAL != 0,
                    pulses: roles & crate::motion_v1::PULSE != 0,
                })
            }
            7 if value == 0 => Command::PreviewCue,
            8 if value != 0 => Command::Profile(value),
            9 if value == 0 => {
                port.reviews
                    .store(epoch, std::sync::atomic::Ordering::Release);
                return Ok(());
            }
            10 if value == 1 => {
                port.set_scripts(true);
                return Ok(());
            }
            11 if value == 0 => Command::Guide,
            13 if value >> 45 != 0 => Command::Trial(value),
            _ => return Err(invalid("controller command")),
        };
        if !port.send(epoch, qpc_now(), command) {
            return Err((AR_ERR_QUEUE_FULL, "Command rejected".into()));
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_read_v1(
    id: u64,
    snapshot: *mut Snapshot,
    after: u64,
    events: *mut Event,
    capacity: usize,
    count: *mut usize,
) -> i32 {
    ffi_guard(|| {
        if snapshot.is_null()
            || !snapshot.is_aligned()
            || count.is_null()
            || !count.is_aligned()
            || capacity > 128
            || capacity != 0 && (events.is_null() || !events.is_aligned())
        {
            return Err(invalid("snapshot destination"));
        }
        let e = engine(id)?;
        let port = e.port();
        // A zero-capacity read is the health probe and may use a null pointer.
        let batch = if capacity == 0 {
            &mut []
        } else {
            unsafe { std::slice::from_raw_parts_mut(events.cast(), capacity) }
        };
        let (latest, used) = read_snapshot(port, after, batch)?;
        unsafe {
            snapshot.write(latest);
            count.write(used);
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub extern "C" fn ar_engine_stop_v1(id: u64) -> i32 {
    ffi_guard(|| {
        let e = engine(id)?;
        e.port().shutdown();
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub extern "C" fn ar_engine_close_v1(id: u64) -> i32 {
    ffi_guard(|| {
        let mut lock = CURRENT
            .lock()
            .map_err(|_| state("Engine registry unavailable"))?;
        if lock.as_ref().is_none_or(|e| e.id != id) {
            return Err(state("Engine session expired"));
        }
        let e = lock.take().unwrap();
        drop(lock);
        // Other readers may still hold Arc<Engine>. Join the actual writer
        // before managed code releases its peer or USB ownership lease.
        e.control.close();
        drop(e);
        Ok(())
    })
}

fn read_snapshot(
    port: &Port,
    after: u64,
    out: &mut [std::mem::MaybeUninit<Event>],
) -> Result<(Snapshot, usize), Error> {
    let mut latest = *port
        .latest
        .lock()
        .map_err(|_| state("Snapshot unavailable"))?;
    if !port.alive() {
        latest.status = 0x8000_0000;
        latest.output = Default::default();
    }
    let epoch = port.epoch.load(Acquire);
    if latest.epoch != epoch {
        latest.status &= !15;
        latest.output = Default::default();
        latest.epoch = epoch;
        latest.trial_phase = 0;
        latest.trial_key = 0;
    }
    if port.muted.load(Acquire) || port.destination.pending() {
        latest.status &= !15;
        latest.output = Default::default();
    }
    if !port.scripts_enabled.load(Acquire) {
        latest.status &= !(1 << 10);
    }
    let ring = port
        .events
        .lock()
        .map_err(|_| state("Event history unavailable"))?;
    let mut used = 0;
    for event in ring.iter().filter(|x| x.sequence > after).take(out.len()) {
        out[used].write(*event);
        used += 1;
    }
    Ok((latest, used))
}

#[cfg(test)]
mod telemetry_checks;

#[cfg(test)]
mod read_layout_checks {
    use super::*;

    #[test]
    fn snapshot_buffers_must_be_aligned_before_owner_lookup() {
        let mut snapshot = Snapshot::default();
        let mut event = Event::default();
        let mut count = usize::MAX;
        let s = &raw mut snapshot;
        let e = &raw mut event;
        let n = &raw mut count;
        for (out, events, length) in [
            (s.cast::<u8>().wrapping_add(1).cast(), e, n),
            (s, e.cast::<u8>().wrapping_add(1).cast(), n),
            (s, e, n.cast::<u8>().wrapping_add(1).cast()),
        ] {
            assert_eq!(
                unsafe { ar_engine_read_v1(0, out, 0, events, 1, length) },
                AR_ERR_INVALID_ARG
            );
        }
        assert_eq!(count, usize::MAX);
    }
}
