//! Installed policy companions cannot send input. The live path consists of
//! borrowed typed records on a separate latest-only worker.
use super::{
    Arc, Capture, Display, Image, Job, Latest, Mutex, Ocr, Poses, Result, Tag, Worker, ms_ticks,
    qpc_frequency, qpc_now,
};
use crate::{
    control::{
        bus::{Command, Port, SignalFrame},
        input::Intent,
        scripts::actions::{Bank, Spec},
    },
    engine::{Error, invalid, state},
    live_v3::{FAULT, HAS_POSE, HAS_TEXT, INVALID, Line, MAX_LINES, Region, Request, SCENE, Span},
    motion_v1::*,
    platform::Library,
    vision::model::image::Thumbnail,
};
use serde::Deserialize;
use std::{ffi::c_void, path::PathBuf, sync::atomic::Ordering::*};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Setup {
    id: String,
    role: u32,
    path: PathBuf,
    settings: serde_json::Value,
    slot: Option<usize>,
    actions: Vec<Spec>,
}
struct Policy {
    _module: Library,
    info: Info,
    observe: Observe,
    close: Close,
    handle: usize,
    slot: Option<usize>,
}
impl Drop for Policy {
    fn drop(&mut self) {
        unsafe { (self.close)(self.handle as *mut c_void) }
    }
}
impl Policy {
    fn open(s: Setup, keys: Vec<String>) -> std::result::Result<Self, Error> {
        let module = Library::bundled(&s.path)
            .ok_or_else(|| state("Cannot load the installed policy library"))?;
        let get: Resolve = unsafe { module.proc(c"ar_policy_v1") }
            .ok_or_else(|| invalid("native policy entry point"))?;
        let mut api = Api::default();
        if unsafe { get(VERSION, size_of::<Api>(), &mut api) } != 0
            || api.version != VERSION
            || api.info_size as usize != size_of::<Info>()
            || api.request_size as usize != size_of::<Input>()
            || api.response_size as usize != size_of::<Decision>()
        {
            return Err(invalid("native policy ABI"));
        }
        let (Some(open), Some(observe), Some(close)) = (api.open, api.observe, api.close) else {
            return Err(invalid("incomplete native policy ABI"));
        };
        let config = serde_json::to_vec(
            &serde_json::json!({"id":s.id,"settings":s.settings,"role":s.role,"actions":keys}),
        )
        .map_err(|_| invalid("native policy settings"))?;
        let mut info = Info::default();
        let mut handle = std::ptr::null_mut();
        if unsafe { open(config.as_ptr(), config.len(), &mut info, &mut handle) } != 0
            || handle.is_null()
        {
            return Err(invalid("native policy rejected the settings"));
        }
        let policy = Self {
            _module: module,
            info,
            observe,
            close,
            handle: handle as usize,
            slot: s.slot,
        };
        if !policy.info.valid(s.role) || policy.info.identity.read().ok() != Some(s.id.as_str()) {
            return Err(invalid("installed native policy identity or role"));
        }
        Ok(policy)
    }
    fn call(&mut self, q: &Input) -> Result<Decision> {
        let mut d = Decision::default();
        let rc = unsafe { (self.observe)(self.handle as *mut c_void, q, &mut d) };
        if rc != 0 || !d.valid(q, &self.info) {
            return Err(FAULT);
        }
        Ok(d)
    }
}
#[derive(Default)]
pub(crate) struct Policies {
    control: Option<Policy>,
    signals: Vec<Policy>,
    bank: Bank,
}
impl Policies {
    pub fn stage(&mut self, bytes: &[u8]) -> std::result::Result<(), Error> {
        let mut s: Setup = serde_json::from_slice(bytes).map_err(|_| invalid("policy request"))?;
        if s.id.is_empty()
            || s.id.len() > 96
            || !s
                .id
                .bytes()
                .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == b'-')
            || !matches!(s.role, HOLD | PILOT | SIGNAL)
            || !s.settings.is_object()
            || (s.role == SIGNAL) != s.slot.is_some()
            || s.slot.is_some_and(|n| n >= 32)
            || (s.role != PILOT && !s.actions.is_empty())
        {
            return Err(invalid("policy declaration"));
        }
        if s.role == SIGNAL {
            if self
                .signals
                .iter()
                .any(|p| p.slot == s.slot || p.info.identity.read().ok() == Some(s.id.as_str()))
            {
                return Err(invalid("duplicate pose signal provider or slot"));
            }
            self.signals.push(Policy::open(s, Vec::new())?);
            return Ok(());
        }
        if self.control.is_some() {
            return Err(invalid("duplicate policy for this role"));
        }
        let (bank, keys) = Bank::prepare(std::mem::take(&mut s.actions))?;
        let is_pilot = s.role == PILOT;
        let policy = Policy::open(s, keys)?;
        if is_pilot {
            self.bank = bank;
        }
        self.control = Some(policy);
        Ok(())
    }
    pub fn drives(&self) -> bool {
        self.control.is_some()
    }
    pub fn pilot(&self) -> bool {
        self.control
            .as_ref()
            .is_some_and(|p| p.info.roles & PILOT != 0)
    }
    pub fn empty(&self) -> bool {
        self.control.is_none() && self.signals.is_empty()
    }
    pub fn signal(&self) -> bool {
        !self.signals.is_empty()
    }
}
#[derive(Default)]
struct Hud {
    tag: Tag,
    owner: u64,
    ends: [u32; 8],
    lines: Vec<Line>,
}
// Completed OCR may contain a stop marker or the last scoreboard update.
// Keep one completed sample until a pose from this run can consume it. The
// producer skips a redundant scan instead of overwriting an unread result.
#[derive(Default)]
struct TextFeed(Mutex<Option<Arc<Hud>>>);
enum Reading {
    AwaitPose,
    Observe(Option<Arc<Hud>>),
}
impl TextFeed {
    fn pending(&self, owner: u64, tag: Tag) -> Result<bool> {
        let slot = self.0.lock().map_err(|_| FAULT)?;
        Ok(slot
            .as_ref()
            .is_some_and(|h| h.owner == owner && h.tag.matches(tag)))
    }
    fn publish(&self, sample: &Arc<Hud>) -> Result<()> {
        let mut slot = self.0.lock().map_err(|_| FAULT)?;
        if slot
            .as_ref()
            .is_some_and(|h| h.owner == sample.owner && h.tag.matches(sample.tag))
        {
            return Err(FAULT);
        }
        *slot = Some(sample.clone());
        Ok(())
    }
    fn read(&self, owner: u64, tag: Tag) -> Result<Reading> {
        let mut slot = self.0.lock().map_err(|_| FAULT)?;
        let Some(h) = slot
            .as_ref()
            .filter(|h| h.owner == owner && h.tag.matches(tag))
        else {
            return Ok(Reading::Observe(None));
        };
        if h.tag.meta.capture > tag.meta.capture {
            return Ok(Reading::AwaitPose);
        }
        Ok(Reading::Observe(slot.take()))
    }
}

fn same_run(job: &Job, c: &Capture, d: &Display) -> bool {
    c.running()
        && job.tag.owner == c.port.epoch.load(Acquire)
        && job.tag.revision == d.revision()
        && job.tag.meta.epoch == c.source.load(Acquire)
        && job.owner.id == c.port.policy_owner.load(Acquire)
        && job.tag.meta.capture >= job.owner.since
}

fn can_publish(decision: &Decision, role: u32, age: i64, hz: i64, current: bool) -> bool {
    // A stop cannot actuate a control. The arbiter still validates the owner,
    // epoch and timestamp before it releases that particular run.
    age >= 0
        && (decision.flags & STOP != 0
            || role == PILOT && decision.flags & OFFLINE == 0
            || current && age <= hz / 5)
}

fn read_hud(
    cap: Arc<Capture>,
    display: Arc<Display>,
    info: Info,
    mut ocr: Ocr,
    feed: Arc<TextFeed>,
) -> Result<Worker> {
    let mut pool: [Arc<Hud>; 3] = std::array::from_fn(|_| {
        Arc::new(Hud {
            lines: Vec::with_capacity(MAX_LINES),
            ..Default::default()
        })
    });
    let mut scratch = Thumbnail::default();
    let mut lines = Vec::with_capacity(64);
    Worker::start("ar-background-hud", cap, display, 64, move |job, c, d| {
        if !same_run(job, c, d) || feed.pending(job.owner.id, job.tag)? {
            return Ok(());
        }
        let Some(slot) = pool.iter_mut().find(|s| Arc::strong_count(s) == 1) else {
            d.reject();
            return Ok(());
        };
        let cancel = || {
            !job.current(c, d)
                || c.port.policy_owner.load(Acquire) != job.owner.id
                || d.urgent.load(Acquire) > qpc_now()
        };
        let value = Arc::get_mut(slot).ok_or(FAULT)?;
        value.tag = job.tag;
        value.owner = job.owner.id;
        value.lines.clear();
        let image = Image::from(job.frame.as_ref());
        for (i, &crop) in info.hud[..info.hud_count as usize].iter().enumerate() {
            if cancel() {
                return Ok(());
            }
            crate::vision::model::ocr::crop(image, crop, &mut scratch).map_err(|_| FAULT)?;
            lines.clear();
            if !ocr
                .read(scratch.image(), &mut lines, cancel)
                .map_err(|_| FAULT)?
            {
                return Ok(());
            }
            if value.lines.len() + lines.len() > MAX_LINES {
                return Err(FAULT);
            }
            value.lines.extend_from_slice(&lines);
            value.ends[i] = value.lines.len() as u32;
        }
        if same_run(job, c, d) {
            feed.publish(slot)?;
        }
        Ok(())
    })
}

fn clear_signals(slot: &Mutex<SignalFrame>) {
    // A capture gap can preserve the control epoch. Wait out any reader or
    // writer on this worker so an unexpired pre-gap value cannot survive.
    *slot.lock().unwrap_or_else(|e| e.into_inner()) = SignalFrame::default();
}

fn publish_signals(
    slot: &Mutex<SignalFrame>,
    snapshot: SignalFrame,
    current: impl FnOnce() -> bool,
) -> Result<()> {
    let mut target = slot.lock().map_err(|_| FAULT)?;
    // Analysis advances the revision before clearing the slot. A worker
    // waiting behind that clear must validate its job after acquiring it.
    if current() {
        *target = snapshot;
    }
    Ok(())
}

pub(super) struct Lane {
    port: Arc<Port>,
    policy: Worker,
    hud: Option<Worker>,
    last_hud: i64,
    pub(super) area: Region,
    pub(super) signals: bool,
}
impl Drop for Lane {
    fn drop(&mut self) {
        self.port.policy_roles.store(0, Release);
        self.port.policy_until.store(0, Release);
        self.policy.queue.close();
        if let Some(h) = &self.hud {
            h.queue.close();
        }
        if let Ok(mut actions) = self.port.actions.lock() {
            let worker = actions.take();
            drop(actions);
            drop(worker);
        }
        // Join the writer before the final clear, while no signal lock is held.
        if let Some(thread) = self.policy.thread.take() {
            let _ = thread.join();
        }
        clear_signals(&self.port.signals);
    }
}
impl Lane {
    pub(super) fn queue(&self) -> Arc<Latest<Job>> {
        self.policy.queue.clone()
    }
    pub(super) fn reset(&mut self) {
        self.last_hud = 0;
        self.policy.queue.take();
        if let Some(h) = &self.hud {
            h.queue.take();
        }
        clear_signals(&self.port.signals);
    }
    pub(super) fn lost(&self) -> u64 {
        self.policy.queue.lost.load(Relaxed)
            + self.hud.as_ref().map_or(0, |h| h.queue.lost.load(Relaxed))
    }
    pub(super) fn offer_hud(&mut self, job: Job, hz: i64) {
        if job.owner.role == PILOT
            && let Some(w) = &self.hud
            && (self.last_hud == 0 || job.tag.meta.capture - self.last_hud >= ms_ticks(400., hz))
        {
            let at = job.tag.meta.capture;
            if w.queue.offer(job) {
                self.last_hud = at;
            }
        }
    }
    pub(super) fn start(
        cap: Arc<Capture>,
        display: Arc<Display>,
        mut providers: Policies,
        ocr: Option<Ocr>,
    ) -> Result<Option<Self>> {
        if providers.empty() {
            return Ok(None);
        }
        let hz = qpc_frequency();
        let port = cap.port.clone();
        let info = providers.control.as_ref().map(|p| p.info);
        let roles = info.map_or(0, |i| i.roles);
        let signals = providers.signal();
        let area = info.map_or(Region::FULL, |i| i.area);
        let feed = Arc::new(TextFeed::default());
        let hud = if let Some(i) = info.filter(|i| i.roles & PILOT != 0) {
            Some(read_hud(
                cap.clone(),
                display.clone(),
                i,
                ocr.ok_or(INVALID)?,
                feed.clone(),
            )?)
        } else {
            None
        };
        let bank = std::mem::take(&mut providers.bank)
            .start()
            .map_err(|_| FAULT)?;
        let policy = Worker::start("ar-policy", cap, display, 32, move |job, c, d| {
            let poses = job.poses.as_ref().ok_or(INVALID)?;
            if job.movement
                && (job.owner.id != c.port.policy_owner.load(Acquire)
                    || job.tag.meta.capture < job.owner.since)
            {
                return Ok(());
            }
            if let Some(p) = &mut providers.control
                && job.movement
                && p.info.roles & job.owner.role != 0
                && let Reading::Observe(hud) = feed.read(job.owner.id, job.tag)?
            {
                let decision = observe(p, job, c, d, poses, hud.as_deref(), hz)?;
                // Durable results belong to this observation even if inference
                // used the rest of its input budget. Never replay the input.
                let completed = qpc_now();
                if decision.event.count != 0 && completed >= decision.capture && same_run(job, c, d)
                {
                    c.port.journal.post(
                        crate::journal::Header {
                            generation: c.port.generation,
                            epoch: decision.epoch,
                            token: decision.owner,
                            captured: decision.capture,
                            at: completed,
                            kind: crate::journal::POLICY_EVENT,
                            ..Default::default()
                        },
                        &decision.event.bytes[..decision.event.count as usize],
                    );
                }
                // A controller stop may be visible immediately after send.
                // Publish the corresponding result before a reader can sample it.
                let mut latest = c.port.policy_result.lock().map_err(|_| FAULT)?;
                let current = job.current(c, d) && !feed.pending(job.owner.id, job.tag)?;
                let now = qpc_now();
                if same_run(job, c, d)
                    && can_publish(
                        &decision,
                        job.owner.role,
                        now - decision.capture,
                        hz,
                        current,
                    )
                {
                    if c.port.send(
                        job.tag.owner,
                        now,
                        Command::Move(Intent::new(&decision, roles)),
                    ) {
                        *latest = Some(decision);
                        drop(latest);
                        if job.owner.role == PILOT
                            && current
                            && now - decision.capture <= hz / 5
                            && decision.guides.count != 0
                        {
                            d.guides.pilot_drawing(
                                job.tag.owner,
                                job.tag.revision,
                                job.tag.meta,
                                decision.owner,
                                &decision.guides,
                                hz,
                            );
                        }
                    }
                } else {
                    d.reject();
                }
            }
            if signals && job.current(c, d) {
                let mut snapshot = SignalFrame::new(job.tag.owner);
                for p in &mut providers.signals {
                    if !job.current(c, d) {
                        return Ok(());
                    }
                    let r = observe(p, job, c, d, poses, None, hz)?;
                    if r.flags & (HAS_SIGNAL | STOP) == HAS_SIGNAL {
                        let until = r.signal_at.saturating_add(ms_ticks(320., hz));
                        snapshot.set(p.slot.ok_or(INVALID)?, r.signal_at, until, r.signal);
                    }
                }
                publish_signals(&c.port.signals, snapshot, || {
                    job.current(c, d) && job.owner.id == c.port.policy_owner.load(Acquire)
                })?;
            }
            Ok(())
        })?;
        *port.actions.lock().map_err(|_| FAULT)? = bank;
        *port.policy_result.lock().map_err(|_| FAULT)? = None;
        port.policy_roles.store(u64::from(roles), Release);
        Ok(Some(Self {
            port,
            policy,
            hud,
            last_hud: 0,
            area,
            signals,
        }))
    }
}
fn observe(
    p: &mut Policy,
    job: &Job,
    c: &Capture,
    d: &Display,
    poses: &Poses,
    hud: Option<&Hud>,
    hz: i64,
) -> Result<Decision> {
    let m = job.tag.meta;
    let owner = if p.slot.is_some() {
        Owner {
            id: job.tag.revision,
            since: 1,
            role: SIGNAL,
            ..Default::default()
        }
    } else {
        job.owner
    };
    let mut q = Input {
        owner,
        epoch: job.tag.owner,
        revision: job.tag.revision,
        frequency: hz,
        subject_id: job.subject.0,
        subject_index: job.subject.1,
        guide_mask: if owner.role == PILOT && d.guides.enabled() {
            d.guides
                .pilot_mask(p.info.identity.read().unwrap_or_default())
        } else {
            0
        },
        ..Default::default()
    };
    if q.owner.action.at > m.capture {
        q.owner.action = Default::default();
    }
    let r = &mut q.frame;
    *r = Request {
        op: SCENE,
        generation: c.port.generation as i64,
        sequence: m.sequence,
        capture: m.capture,
        width: m.width as u32,
        height: m.height as u32,
        source_width: m.width as u32,
        source_height: m.height as u32,
        stride: (m.width * 4) as u32,
        pixels: Span::of(&job.frame.pixels),
        region: Region::FULL,
        people: Span::of(&poses.people),
        pose_capture: m.capture,
        pose_ms: poses.elapsed,
        pose_token: job.context.token,
        context: job.context,
        provider: poses.provider,
        ..Default::default()
    };
    r.context.flags |= HAS_POSE;
    if let Some(h) = hud {
        q.hud_capture = h.tag.meta.capture;
        q.line_ends = h.ends;
        r.context.flags |= HAS_TEXT;
        r.lines = Span::of(&h.lines);
    }
    let objects = d.read_objects(job.tag, r, p.slot.map_or(1, |n| n + 2), hz);
    if let Some(o) = &objects {
        r.objects = Span::of(&o.items);
    }
    p.call(&q)
}

#[cfg(test)]
mod cases {
    use super::*;

    #[test]
    fn missing_or_mistyped_policy_configuration_fails_before_loading() {
        // A relative path is deliberately unloadable. Assert the request
        // error itself so a later loader failure cannot make this test pass.
        let setup = serde_json::json!({
            "id":"fixture", "role":PILOT, "path":"unused.dll", "settings":{}, "actions":[]
        });
        let mut policies = Policies::default();
        for field in ["id", "role", "path", "settings", "actions"] {
            let mut missing = setup.clone();
            missing.as_object_mut().unwrap().remove(field);
            let bytes = serde_json::to_vec(&missing).unwrap();
            assert_eq!(policies.stage(&bytes), Err(invalid("policy request")));
            assert!(policies.empty());
        }
        let mut bad = setup;
        bad["settings"] = serde_json::Value::Null;
        let bytes = serde_json::to_vec(&bad).unwrap();
        assert_eq!(policies.stage(&bytes), Err(invalid("policy declaration")));
        assert!(policies.empty());
    }

    #[test]
    fn pilot_replies_require_current_owner_and_bounded_records_and_guides() {
        let mut info = Info {
            roles: PILOT,
            area: Region::FULL,
            hud: [Region::FULL; 8],
            hud_count: 1,
            ..Default::default()
        };
        info.identity.put("fixture").unwrap();
        let pixels = [0; 4];
        let input = Input {
            owner: Owner {
                id: 14,
                role: PILOT,
                since: 100,
                ..Default::default()
            },
            epoch: 7,
            revision: 3,
            frequency: 1000,
            frame: Request {
                op: SCENE,
                generation: 9,
                sequence: 16,
                capture: 300,
                width: 1,
                height: 1,
                source_width: 1,
                source_height: 1,
                stride: 4,
                pixels: Span::of(&pixels),
                context: crate::live_v3::Context {
                    flags: HAS_POSE,
                    ..Default::default()
                },
                pose_capture: 299,
                region: Region::FULL,
                ..Default::default()
            },
            guide_mask: 1,
            ..Default::default()
        };
        assert!(unsafe { input.validate(&info) }.is_ok());
        let mut valid = Decision::default();
        valid.stamp(&input);
        valid.event.count = valid.event.bytes.len() as u32;
        valid.guides.count = valid.guides.paths.len() as u32;
        for (index, path) in valid.guides.paths.iter_mut().enumerate() {
            path.end = ((index + 1) * 8) as u16;
        }
        assert!(valid.valid(&input, &info));
        for invalid in [
            Decision { sequence: valid.sequence - 1, ..valid },
            Decision { capture: valid.capture - 1, ..valid },
            Decision { owner: valid.owner + 1, ..valid },
            Decision { revision: valid.revision + 1, ..valid },
            Decision { epoch: valid.epoch + 1, ..valid },
            Decision { generation: valid.generation + 1, ..valid },
        ] {
            assert!(!invalid.valid(&input, &info));
        }
        let mut invalid = valid;
        invalid.event.count += 1;
        assert!(!invalid.valid(&input, &info));
        let mut invalid = valid;
        invalid.guides.count += 1;
        assert!(!invalid.valid(&input, &info));
        let mut invalid = valid;
        invalid.guides.paths.last_mut().unwrap().end += 1;
        assert!(!invalid.valid(&input, &info));
    }

    fn pose(at: i64) -> Tag {
        let mut tag = Tag {
            owner: 8,
            revision: 4,
            ..Default::default()
        };
        tag.meta.epoch = 3;
        tag.meta.capture = at;
        tag
    }

    #[test]
    fn capture_gap_fences_delayed_signals_without_changing_control_epoch() {
        let slot = Mutex::new(SignalFrame::default());
        let revision = std::sync::atomic::AtomicU64::new(4);
        let before_gap = revision.load(Acquire);
        let frame = |value| {
            let mut frame = SignalFrame::new(8);
            frame.set(0, 100, 420, value);
            frame
        };
        let read = || slot.lock().unwrap().sample(8, 150, 150).values[0];
        publish_signals(&slot, frame(-1.), || true).unwrap();
        assert_eq!(read(), -1.);
        revision.fetch_add(1, AcqRel);
        clear_signals(&slot);
        assert_eq!(read(), 0.);
        publish_signals(&slot, frame(1.), || true).unwrap();
        publish_signals(&slot, frame(-1.), || {
            assert!(slot.try_lock().is_err());
            revision.load(Acquire) == before_gap
        })
        .unwrap();
        assert_eq!(read(), 1.);
    }

    #[test]
    fn unread_hud_survives_late_poses_and_cannot_cross_owners() {
        let slot = TextFeed::default();
        let sample = Arc::new(Hud {
            tag: pose(1300),
            owner: 19,
            ..Default::default()
        });
        slot.publish(&sample).unwrap();
        assert!(slot.pending(19, pose(1700)).unwrap());
        assert!(
            slot.publish(&Arc::new(Hud {
                tag: pose(1700),
                owner: 19,
                ..Default::default()
            }))
            .is_err()
        );
        assert!(matches!(slot.read(19, pose(1299)), Ok(Reading::AwaitPose)));
        assert!(matches!(
            slot.read(20, pose(1800)),
            Ok(Reading::Observe(None))
        ));
        let mut another_source = pose(1850);
        another_source.meta.epoch += 1;
        assert!(matches!(
            slot.read(19, another_source),
            Ok(Reading::Observe(None))
        ));
        let Reading::Observe(Some(delivered)) = slot.read(19, pose(3500)).unwrap() else {
            panic!("The policy must see even a delayed safety marker.");
        };
        assert!(Arc::ptr_eq(&delivered, &sample));
        assert!(!slot.pending(19, pose(3500)).unwrap());
    }

    #[test]
    fn expired_actions_cannot_be_issued_but_terminal_results_can_stop() {
        let mut d = Decision {
            flags: OFFLINE | ACTIVE | TRIGGER,
            ..Default::default()
        };
        assert!(can_publish(&d, PILOT, 200, 1000, true));
        assert!(!can_publish(&d, PILOT, 201, 1000, true));
        assert!(!can_publish(&d, PILOT, 100, 1000, false));
        d.flags = STOP | PROGRESS;
        assert!(can_publish(&d, PILOT, 350, 1000, false));
        assert!(!can_publish(&d, PILOT, -1, 1000, true));
    }
}
