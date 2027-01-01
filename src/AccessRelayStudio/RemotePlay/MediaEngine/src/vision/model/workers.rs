//! Session-owned background work. A replacement frame can evict a waiting job.
//! A displayed result retains an immutable slot until the last reader is done.
use super::{
    Models,
    image::Image,
    objects::{Batch, Objects, Policy},
    ocr::Ocr,
    pose::{Hand, HandPatch, Hands, Pose},
};
use crate::{
    control::{bus::Evidence, elapsed_ms, ms_ticks},
    d3d12::{qpc_frequency, qpc_now},
    live_v3::*,
    vision::{
        capture::Capture,
        frame::{Frame, Latest, Metadata},
        provider::{Observation, Provider},
    },
};
use std::{
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicI64, AtomicU32, AtomicU64, Ordering::*},
    },
    thread::{self, JoinHandle},
};

#[path = "selection.rs"]
mod selection;
use selection::Selection;
#[path = "object_metrics.rs"]
pub(crate) mod object_metrics;
use object_metrics::{Counters, Queued};
#[path = "feedback.rs"]
mod feedback;
#[path = "hands.rs"]
mod hands;
#[path = "motion.rs"]
pub(crate) mod motion;

type Result<T> = std::result::Result<T, i32>;
#[derive(Clone, Copy, Default)]
struct Tag {
    owner: u64,
    revision: u64,
    meta: Metadata,
}
impl Tag {
    fn matches(&self, tag: Tag) -> bool {
        tag.revision == self.revision
            && tag.owner == self.owner
            && tag.meta.epoch == self.meta.epoch
            && tag.meta.width == self.meta.width
            && tag.meta.height == self.meta.height
    }
}
// A recorded press can request one scene sweep whenever the player model
// has gone idle. Ordinary poses never wait for diagnostic work to finish.
#[derive(Default)]
struct Sweep {
    requested: Option<(u64, i64)>,
    last: i64,
    occupied: Arc<()>,
}
#[derive(Default, Clone)]
struct Diagnostic {
    ticket: u64,
    wide: bool,
    occupied: Option<Arc<()>>,
}
impl Sweep {
    fn due(&mut self, ticket: u64, token: i64, requested: bool, at: i64, hz: i64) -> bool {
        if ticket == 0 || token <= 0 {
            return false;
        }
        if requested {
            self.requested = Some((ticket, token));
            return false;
        }
        self.requested == Some((ticket, token))
            && self.idle()
            && (self.last == 0 || elapsed_ms(at, self.last, hz) >= 100.)
    }
    fn idle(&self) -> bool {
        Arc::strong_count(&self.occupied) == 1
    }
    fn region(last_whole: i64, focus: Option<(Focus, i64)>, at: i64, hz: i64) -> Region {
        // Like the overlay, keep a recent close view between whole-frame
        // refreshes. A cached subject marker never labels another capture.
        if last_whole > 0
            && at > last_whole
            && elapsed_ms(at, last_whole, hz) < 450.
            && let Some((recent, when)) = focus
            && at >= when
            && elapsed_ms(at, when, hz) < 1500.
        {
            recent.region
        } else {
            Region::FULL
        }
    }
    fn reserve(&self, ticket: u64, post_anchor: bool, wide: bool) -> Diagnostic {
        Diagnostic {
            // A normal provider request may outlive the recording. It only
            // holds a place so a sweep cannot displace a queued shot sample.
            ticket: if post_anchor || wide { ticket } else { 0 },
            wide,
            occupied: (ticket != 0).then(|| self.occupied.clone()),
        }
    }
}
#[derive(Clone)]
struct Job {
    tag: Tag,
    frame: Arc<Frame>,
    context: Context,
    until: i64,
    focus: Focus,
    movement: bool,
    shot: bool,
    diagnostic: Diagnostic,
    owner: crate::motion_v1::Owner,
    poses: Option<Arc<Poses>>,
    subject: (i64, u32),
}
impl Job {
    fn current(&self, c: &Capture, d: &Display) -> bool {
        c.running()
            && self.tag.owner == c.port.epoch.load(Acquire)
            && self.tag.revision == d.revision.load(Acquire)
            && self.tag.meta.epoch == c.source.load(Acquire)
            && (self.diagnostic.ticket == 0
                || (d.selection.enabled.load(Acquire)
                    && self.diagnostic.ticket
                        == c.port
                            .recordings
                            .diagnostic_ticket(c, self.tag.meta.capture)))
            && qpc_now() <= self.until
            && (if self.shot {
                self.context.token == d.priority.load(Acquire)
            } else {
                d.priority.load(Acquire) == 0
            })
    }
}
#[derive(Clone, Default)]
pub(crate) struct Poses {
    tag: Tag,
    pub at: i64,
    pub sequence: i64,
    pub until: i64,
    pub token: i64,
    pub elapsed: f64,
    pub people: Vec<Person>,
    pub hand: OnceLock<(Hand, f64)>,
    pub provider: Text<96>,
    pub shot: bool,
    diagnostic: u64,
    pub region: Region,
}
#[derive(Default)]
pub(crate) struct Scene {
    pub poses: Arc<Poses>,
    pub assessment: Assessment,
    pub tracks: Vec<Tracked>,
}
#[derive(Default)]
pub(crate) struct Detections {
    tag: Tag,
    pub model: Text<128>,
    pub capture: i64,
    pub sequence: i64,
    pub completed: i64,
    pub items: Vec<Detection>,
}
pub(crate) struct Display {
    pub guides: crate::vision::guides::Overlay,
    revision: AtomicU64,
    priority: AtomicI64,
    urgent: AtomicI64,
    pub failed: AtomicU32,
    pub rejected: AtomicU64,
    pub pose_count: AtomicU64,
    pub object_count: AtomicU64,
    pub pose_us: AtomicU64,
    pub object_us: AtomicU64,
    pub gaps: AtomicU64,
    pub preferences: Mutex<Option<(i64, Vec<u8>)>>,
    pub demand: AtomicI64,
    prediction: Mutex<Option<Arc<Poses>>>,
    pub poses: Mutex<Option<Arc<Poses>>>,
    pub scene: Mutex<Option<Arc<Scene>>>,
    pub selection: Selection,
}
impl Display {
    pub(crate) fn revision(&self) -> u64 {
        self.revision.load(Acquire)
    }
    pub(crate) fn caption_busy(&self) -> bool {
        self.priority.load(Acquire) != 0 || self.urgent.load(Acquire) > qpc_now()
    }
    pub fn new(models: &mut Models, tracking: bool, deferred: bool, enabled: bool) -> Arc<Self> {
        Arc::new(Self {
            guides: Default::default(),
            revision: AtomicU64::new(1),
            priority: AtomicI64::new(0),
            urgent: AtomicI64::new(0),
            failed: AtomicU32::new(0),
            rejected: AtomicU64::new(0),
            pose_count: AtomicU64::new(0),
            object_count: AtomicU64::new(0),
            pose_us: AtomicU64::new(0),
            object_us: AtomicU64::new(0),
            gaps: AtomicU64::new(0),
            preferences: Default::default(),
            demand: AtomicI64::new(0),
            prediction: Mutex::new(None),
            poses: Mutex::new(None),
            scene: Mutex::new(None),
            selection: Selection::new(models, tracking, deferred, enabled),
        })
    }
    fn tag(&self, owner: u64, meta: Metadata) -> Tag {
        Tag {
            owner,
            revision: self.revision.load(Acquire),
            meta,
        }
    }
    // A late optional completion may enrich its own sample only. It must
    // never replace a newer pose or become a prediction for another frame.
    fn present(&self, sample: &Arc<Poses>) {
        if let Ok(mut latest) = self.poses.lock()
            && sample.tag.revision == self.revision.load(Acquire)
            && latest.as_ref().is_none_or(|old| old.at < sample.at)
        {
            *latest = Some(sample.clone());
        }
    }
    pub(crate) fn presentation(
        &self,
        epoch: u64,
        m: Metadata,
        hz: i64,
    ) -> (
        Option<Arc<Poses>>,
        Option<Arc<Scene>>,
        Option<Arc<Detections>>,
        u32,
    ) {
        let tag = self.tag(epoch, m);
        let fresh =
            |p: &Poses| p.tag.matches(tag) && p.at <= m.capture && m.capture - p.at <= hz * 6 / 5;
        let poses = self
            .poses
            .try_lock()
            .ok()
            .and_then(|p| p.clone())
            .filter(|p| fresh(p));
        let scene = self
            .scene
            .try_lock()
            .ok()
            .and_then(|p| p.clone())
            .filter(|s| fresh(&s.poses));
        let mut r = Request {
            capture: m.capture,
            ..Default::default()
        };
        let objects = self.read_objects(tag, &mut r, usize::MAX, hz);
        (poses, scene, objects, r.object_state)
    }
    fn reject(&self) {
        self.rejected.fetch_add(1, Relaxed);
    }
    fn read_objects(
        &self,
        tag: Tag,
        r: &mut Request,
        role: usize,
        hz: i64,
    ) -> Option<Arc<Detections>> {
        let now = qpc_now();
        let at = r.capture;
        self.object_snapshot((role != usize::MAX).then_some(role), r, now, |v, policy| {
            v.tag.matches(tag)
                && v.capture <= at
                && elapsed_ms(now, v.capture, hz) <= policy.age
                && elapsed_ms(at, v.capture, hz) <= policy.skew
        })
    }
}
struct Worker<T = Job> {
    queue: Arc<Latest<T>>,
    thread: Option<JoinHandle<()>>,
}
impl Worker {
    fn start(
        name: &str,
        cap: Arc<Capture>,
        display: Arc<Display>,
        failure: u32,
        work: impl FnMut(&Job, &Capture, &Display) -> Result<()> + Send + 'static,
    ) -> Result<Self> {
        Self::spawn(name, cap, display, failure, Job::current, work)
    }
}
impl<T: Send + 'static> Worker<T> {
    fn spawn(
        name: &str,
        cap: Arc<Capture>,
        display: Arc<Display>,
        failure: u32,
        current: fn(&T, &Capture, &Display) -> bool,
        mut work: impl FnMut(&T, &Capture, &Display) -> Result<()> + Send + 'static,
    ) -> Result<Self> {
        let queue = Latest::<T>::new().ok_or(FAULT)?;
        let jobs = queue.clone();
        let thread = thread::Builder::new()
            .name(name.into())
            .stack_size(4 << 20)
            .spawn(move || {
                let status =
                    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| -> Result<()> {
                        while cap.running() && !jobs.closed() {
                            let Some(job) = jobs.wait(50) else { continue };
                            if !current(&job, &cap, &display) {
                                display.reject();
                                continue;
                            }
                            work(&job, &cap, &display)?;
                        }
                        Ok(())
                    }));
                if cap.running() && !jobs.closed() && !matches!(status, Ok(Ok(()))) {
                    display.failed.fetch_or(failure, Release);
                    cap.port.emit(
                        qpc_now(),
                        crate::control::bus::FAILURE,
                        10 + failure,
                        cap.port.epoch.load(Acquire),
                        0,
                    );
                }
                jobs.close();
            })
            .map_err(|_| FAULT)?;
        Ok(Self {
            queue,
            thread: Some(thread),
        })
    }
}
impl<T> Drop for Worker<T> {
    fn drop(&mut self) {
        self.queue.close();
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

struct Inference {
    tag: Tag,
    until: i64,
    frames: Batch,
    detector: Arc<selection::Detector>,
    model: Text<128>,
    changed: i64,
}
impl Inference {
    fn current(&self, c: &Capture, d: &Display) -> bool {
        c.running()
            && qpc_now() <= self.until
            && d.priority.load(Acquire) == 0
            && self.tag.owner == c.port.epoch.load(Acquire)
            && self.tag.revision == d.revision.load(Acquire)
            && self.tag.meta.epoch == c.source.load(Acquire)
            && d.selection.accepts(&self.detector, self.changed)
    }
}
fn object_workers(
    cap: Arc<Capture>,
    display: Arc<Display>,
) -> Result<(Worker<Queued<Job>>, Worker<Queued<Inference>>)> {
    let mut slots = std::array::from_fn::<_, 11, _>(|_| {
        Arc::new(Detections {
            items: Vec::with_capacity(64),
            ..Default::default()
        })
    });
    let hz = qpc_frequency();
    let inference = Worker::<Queued<Inference>>::spawn(
        "ar-object",
        cap.clone(),
        display.clone(),
        2,
        |q, c, d| q.claim(q.value.current(c, d)),
        move |queued, cap, d| {
            let job = &queued.value;
            let Some(slot) = slots.iter_mut().find(|x| Arc::strong_count(x) == 1) else {
                queued.metrics.inference_drop();
                d.reject();
                return Ok(());
            };
            let dest = Arc::get_mut(slot).ok_or(FAULT)?;
            let start = qpc_now();
            let mut detector = job.detector.model.lock().map_err(|_| FAULT)?;
            if detector.infer(&job.frames, &mut dest.items).is_err() {
                if cap.running()
                    && d.selection.accepts(&job.detector, job.changed)
                    && detector.recover_cpu()
                {
                    d.selection.on_cpu(&job.detector);
                } else {
                    // A cancelled or failed old Run cannot poison its replacement.
                    job.detector.failed.store(true, Release);
                }
                return Ok(());
            }
            drop(detector);
            dest.tag = job.tag;
            dest.model = job.model;
            dest.capture = job.tag.meta.capture;
            dest.sequence = job.tag.meta.sequence;
            dest.completed = qpc_now();
            queued.metrics.completed(start, dest.completed);
            d.object_count.fetch_add(1, Relaxed);
            d.object_us.fetch_add(
                (elapsed_ms(dest.completed, start, hz) * 1000.) as u64,
                Relaxed,
            );
            if !job.current(cap, d) {
                queued.metrics.stale();
                d.reject();
                return Ok(());
            }
            let mut results = job.detector.results.lock().map_err(|_| FAULT)?;
            if results.len() == 8 {
                results.pop_front();
            }
            results.push_back(slot.clone());
            Ok(())
        },
    )?;
    let queue = inference.queue.clone();
    let admission = Worker::<Queued<Job>>::spawn(
        "ar-object-thumbnails",
        cap,
        display,
        2,
        |q, c, d| q.claim(q.value.current(c, d)),
        move |queued, cap, d| {
            let job = &queued.value;
            let Some((owner, policy, changed)) = d.selection.work(job.tag.meta.capture) else {
                queued.metrics.stale();
                return Ok(());
            };
            if owner.failed.load(Acquire) || !Arc::ptr_eq(&owner.metrics, &queued.metrics) {
                queued.metrics.stale();
                return Ok(());
            }
            let result = owner.sampler.lock().map_err(|_| FAULT)?.select(
                Image::from(job.frame.as_ref()),
                job.tag.meta.capture,
                hz,
                (job.tag.revision, changed),
            );
            match result {
                Ok(Some(frames)) if job.current(cap, d) => {
                    queue.offer(Queued::inference(
                        Inference {
                            tag: job.tag,
                            until: job.until,
                            frames,
                            detector: owner,
                            model: policy.id,
                            changed,
                        },
                        queued.metrics.clone(),
                    ));
                }
                Ok(None) => {
                    d.gaps.fetch_add(1, Relaxed);
                }
                Ok(_) => {
                    queued.metrics.stale();
                    d.reject();
                }
                Err(_) => owner.failed.store(true, Release),
            }
            Ok(())
        },
    )?;
    Ok((admission, inference))
}

struct Body {
    policies: Option<Arc<Latest<Job>>>,
    primary: Option<Pose>,
    movement: Option<Pose>,
    hands: hands::Lane,
    scene: Option<Provider>,
    cuda: [bool; 2],
    revision: u64,
    hz: i64,
    filtered: Vec<Person>,
    // A predictor, a displayed sample, up to three scenes, two hand jobs
    // and one movement job can each retain a different immutable sample.
    poses: [Arc<Poses>; 10],
    scenes: [Arc<Scene>; 3],
}
impl Body {
    fn work(&mut self, job: &Job, cap: &Capture, d: &Display) -> Result<()> {
        d.selection.attach(self)?;
        let m = job.tag.meta;
        let slot = if job.movement && self.movement.is_some() {
            1
        } else {
            0
        };
        let runner = if slot == 1 {
            self.movement.as_mut().unwrap()
        } else {
            self.primary.as_mut().ok_or(FAULT)?
        };
        let Some(target) = self.poses.iter_mut().find(|x| Arc::strong_count(x) == 1) else {
            d.reject();
            return Ok(());
        };
        let p = Arc::get_mut(target).ok_or(FAULT)?;
        let image = Image::from(job.frame.as_ref());
        if !job.diagnostic.wide && runner.pace.due() && !runner.backups.is_empty() {
            if let Some(rank) = runner.step_down(self.cuda[slot]) {
                d.selection.pose_changed(slot, rank);
            }
            if !job.current(cap, d) {
                d.reject();
                return Ok(());
            }
        }
        let start = qpc_now();
        if runner.live(image, job.focus.region, &mut p.people).is_err() {
            if job.diagnostic.wide {
                d.reject();
                return Ok(());
            }
            if cap.running()
                && let Some(rank) = runner.step_down(self.cuda[slot])
            {
                d.selection.pose_changed(slot, rank);
                d.reject();
                return Ok(());
            }
            return Err(FAULT);
        }
        let ended = qpc_now();
        if !job.diagnostic.wide {
            runner.pace.sample(elapsed_ms(ended, start, self.hz));
        }
        p.tag = job.tag;
        p.at = m.capture;
        p.sequence = m.sequence;
        p.token = job.context.token;
        p.until = job.until;
        p.elapsed = elapsed_ms(ended, start, self.hz);
        p.shot = job.shot;
        p.diagnostic = job.diagnostic.ticket;
        p.region = job.focus.region;
        let _ = p.hand.take();
        p.provider.put(if self.cuda[slot] {
            "CUDAExecutionProvider+CPU-operators"
        } else {
            "CPUExecutionProvider"
        })?;
        d.pose_count.fetch_add(1, Relaxed);
        d.pose_us.fetch_add((p.elapsed * 1000.) as u64, Relaxed);
        if !job.current(cap, d) || job.shot && !job.diagnostic.wide && p.elapsed > 105. {
            d.reject();
            return Ok(());
        }
        // Give time-sensitive predictions the body immediately. Scene analysis and
        // optional hand inference cannot hold up a pending release.
        if job.shot && job.diagnostic.ticket == 0 {
            *d.prediction.lock().map_err(|_| FAULT)? = Some(target.clone());
        }
        // A diagnostic sweep can be the first pose after a reset. A failing
        // optional scene provider must not take down the body worker.
        if self.revision != job.tag.revision
            && let Some(provider) = &mut self.scene
        {
            let reset = Observation::new(Request {
                op: RESET,
                generation: cap.port.generation as i64,
                sequence: m.sequence,
                capture: m.capture,
                ..Default::default()
            });
            if provider.observe(&reset).is_ok() {
                self.revision = job.tag.revision;
            } else {
                self.scene = None;
                d.failed.fetch_or(4, Release);
            }
        }
        let mut scene_result = None;
        if let Some(provider) = &mut self.scene {
            let thumb = runner.thumb.image();
            let context = if job.diagnostic.wide {
                Context::default()
            } else {
                job.context
            };
            let mut r = Request {
                generation: cap.port.generation as i64,
                op: SCENE,
                sequence: m.sequence,
                capture: m.capture,
                context,
                source_width: m.width as u32,
                source_height: m.height as u32,
                width: thumb.w as u32,
                height: thumb.h as u32,
                stride: (thumb.w * 4) as u32,
                region: job.focus.region,
                pose_capture: m.capture,
                pose_token: context.token,
                pose_ms: target.elapsed,
                provider: target.provider,
                ..Default::default()
            };
            r.context.flags |= HAS_POSE;
            if job.focus.has_subject != 0 {
                r.context.flags |= HAS_SUBJECT;
                r.subject = job.focus.subject;
            }
            let objects = d.read_objects(job.tag, &mut r, 0, self.hz);
            let mut obs = Observation::new(r);
            obs.people = &target.people;
            obs.pixels = thumb.pixels;
            if let Some(o) = &objects {
                obs.objects = &o.items;
            }
            match provider.observe(&obs) {
                Ok(out) => {
                    if let Some(slot) = self.scenes.iter_mut().find(|x| Arc::strong_count(x) == 1) {
                        let scene = Arc::get_mut(slot).ok_or(FAULT)?;
                        scene.tracks.clear();
                        scene.tracks.extend_from_slice(out.tracks);
                        scene.assessment = out.reply.scene;
                        scene_result = Some(slot);
                    }
                }
                Err(_) => {
                    self.scene = None;
                    d.failed.fetch_or(4, Release);
                }
            }
        }
        if !job.current(cap, d) {
            d.reject();
            return Ok(());
        }
        let mut pending_hand = false;
        if !job.movement && !job.diagnostic.wide && self.hands.active() {
            let filtered = &mut self.filtered;
            filtered.clear();
            // Shot requests are already localized to the shooter's crop.
            // For overlays retain the scene's subject/spectator filtering.
            let selected = if !job.shot
                && let Some(scene) = scene_result.as_ref()
            {
                let live = scene
                    .tracks
                    .iter()
                    .filter(|t| t.flags & 3 == 1 && t.index >= 0);
                let subject = live.clone().any(|t| t.role == 1);
                filtered.extend(
                    live.filter(|t| !subject || t.role == 1)
                        .filter_map(|t| target.people.get(t.index as usize))
                        .copied(),
                );
                filtered.as_slice()
            } else {
                &target.people
            };
            pending_hand = self.hands.offer(image, target, selected, &job.diagnostic);
        }
        if !job.current(cap, d) {
            d.reject();
            return Ok(());
        }
        if !pending_hand && !job.diagnostic.wide {
            d.present(target);
        }
        if !job.shot
            && let Some(queue) = &self.policies
        {
            let mut next = job.clone();
            next.poses = Some(target.clone());
            if let Some(scene) = &scene_result
                && let Some(subject) = scene.tracks.iter().find(|t| {
                    t.flags & 3 == 1
                        && t.index >= 0
                        && t.role == 1
                        && (t.index as usize) < target.people.len()
                })
            {
                next.subject = (subject.id, subject.index as u32 + 1);
            }
            queue.offer(next);
        }
        if let Some(slot) = scene_result {
            Arc::get_mut(slot).ok_or(FAULT)?.poses = target.clone();
            *d.scene.lock().map_err(|_| FAULT)? = Some(slot.clone());
        }
        Ok(())
    }
}

pub(crate) struct Analysis {
    pub court: Vec<Point>,
    display: Arc<Display>,
    poses: Option<Worker>,
    objects: Option<Worker<Queued<Job>>>,
    inference: Option<Worker<Queued<Inference>>>,
    grading: Option<Worker>,
    policies: Option<motion::Lane>,
    probe: Arc<feedback::Probe>,
    acquisition: Option<Pose>,
    ocr: Option<Ocr>,
    lines: Vec<Line>,
    hz: i64,
    last_used: i64,
    last_shot: i64,
    last_token: i64,
    sweep: Sweep,
    last_whole: i64,
    last_overlay: i64,
    last_object: i64,
    last_object_seen: Option<(Arc<Counters>, Metadata)>,
    last_focus: Option<(Focus, i64)>,
    overlay: bool,
    has_scene: bool,
}
impl Analysis {
    pub fn start(
        cap: Arc<Capture>,
        display: Arc<Display>,
        models: &mut Models,
        scene: Option<Provider>,
        policy: Option<Provider>,
        tracking: bool,
        overlay: bool,
    ) -> Result<Self> {
        let hz = qpc_frequency();
        let has_scene = scene.is_some();
        let (objects, inference) = if display.selection.supported {
            let (admission, worker) = object_workers(cap.clone(), display.clone())?;
            (Some(admission), Some(worker))
        } else {
            (None, None)
        };
        let probe = Arc::new(feedback::Probe::default());
        let grading = if let Some(provider) = policy {
            Some(feedback::start(
                cap.clone(),
                display.clone(),
                provider,
                models.ocr.take().ok_or(INVALID)?,
                probe.clone(),
            )?)
        } else {
            None
        };
        let acquisition = if tracking {
            models.primary.take()
        } else {
            None
        };
        let policies = motion::Lane::start(
            cap.clone(),
            display.clone(),
            std::mem::take(&mut models.policies),
            models.hud.take(),
        )?;
        let poses = if display.selection.supported {
            let mut body = Body {
                policies: policies.as_ref().map(|l| l.queue()),
                primary: models.primary.take(),
                movement: models.movement.take(),
                hands: hands::Lane::new(cap.clone(), display.clone(), models.hands.take(), hz),
                scene,
                revision: 0,
                cuda: models.cuda,
                hz,
                filtered: Vec::with_capacity(40),
                poses: std::array::from_fn(|_| {
                    Arc::new(Poses {
                        people: Vec::with_capacity(40),
                        ..Default::default()
                    })
                }),
                scenes: std::array::from_fn(|_| {
                    Arc::new(Scene {
                        tracks: Vec::with_capacity(MAX_TRACKS),
                        ..Default::default()
                    })
                }),
            };
            Some(Worker::start(
                "ar-pose",
                cap,
                display.clone(),
                1,
                move |job, cap, d| body.work(job, cap, d),
            )?)
        } else {
            None
        };
        Ok(Self {
            display,
            poses,
            objects,
            inference,
            acquisition,
            grading,
            policies,
            probe,
            court: Vec::with_capacity(MAX_POLYGON),
            ocr: models.ocr.take(),
            lines: Vec::with_capacity(64),
            hz,
            last_used: 0,
            last_token: 0,
            sweep: Sweep::default(),
            last_shot: 0,
            last_whole: 0,
            last_overlay: 0,
            last_object: 0,
            last_object_seen: None,
            last_focus: None,
            overlay,
            has_scene,
        })
    }
    pub fn reset(&mut self) {
        self.display.revision.fetch_add(1, AcqRel);
        self.display.priority.store(0, Release);
        for worker in [&self.poses, &self.grading].into_iter().flatten() {
            worker.queue.take();
        }
        if let Some(queued) = self.objects.as_ref().and_then(|w| w.queue.take()) {
            queued.claim(false);
        }
        if let Some(queued) = self.inference.as_ref().and_then(|w| w.queue.take()) {
            queued.claim(false);
        }
        self.probe.reset();
        self.display.urgent.store(0, Release);
        if let Some(p) = &mut self.policies {
            p.reset();
        }
        self.last_used = 0;
        self.last_token = 0;
        self.sweep.requested = None;
        self.sweep.last = 0;
        self.last_shot = 0;
        self.last_whole = 0;
        self.last_overlay = 0;
        self.last_object = 0;
        self.last_object_seen = None;
        self.last_focus = None;
        self.lines.clear();
        if let Ok(mut l) = self.display.prediction.lock() {
            l.take();
        }
        if let Ok(mut l) = self.display.poses.lock() {
            l.take();
        }
        if let Ok(mut l) = self.display.scene.lock() {
            l.take();
        }
        self.display.selection.clear();
    }
    pub fn take_pose(&mut self, owner: u64, m: Metadata, r: &mut Request) -> Option<Arc<Poses>> {
        let c = &mut r.context;
        let token = if c.flags & ARMED != 0 { c.token } else { 0 };
        self.display.priority.store(token, Release);
        if token == 0 || c.anchor != 0 || !self.display.selection.enabled.load(Acquire) {
            return None;
        }
        let p = self.display.prediction.try_lock().ok()?.clone()?;
        if !p.shot
            || p.diagnostic != 0
            || p.token != token
            || p.at <= self.last_used
            || p.at < c.started
            || p.at >= m.capture
            || !p.tag.matches(self.display.tag(owner, m))
            || qpc_now() > p.until
            || m.capture > p.until
            || elapsed_ms(m.capture, p.at, self.hz) > 110.
        {
            return None;
        }
        self.last_used = p.at;
        c.flags |= HAS_POSE;
        r.pose_capture = p.at;
        r.pose_token = p.token;
        r.pose_ms = p.elapsed;
        r.provider = p.provider;
        Some(p)
    }
    fn diagnostic_region(&self, tag: Tag, token: i64) -> Region {
        let recent = self.display.poses.try_lock().ok().and_then(|p| p.clone());
        let Some(sample) = recent.filter(|p| {
            p.shot
                && p.token == token
                && p.tag.matches(tag)
                && p.at <= tag.meta.capture
                && tag.meta.capture - p.at <= self.hz
        }) else {
            return Region::FULL;
        };
        let Some(player) = HandPatch::subject(sample.region, &sample.people) else {
            return Region::FULL;
        };
        let b = player.bounds;
        Region {
            left: (b.left + b.width * 0.5 - 0.20).clamp(0., 0.60),
            top: (b.top + b.height - 0.56).clamp(0., 0.36),
            width: 0.40,
            height: 0.64,
        }
    }
    pub fn object_out_of_order(&self, m: Metadata) {
        // The pipeline rejects duplicate captures before detection can see
        // them. Only count a regression within this detector's source.
        if let Some((metrics, prior)) = &self.last_object_seen
            && m.epoch == prior.epoch
            && m.width == prior.width
            && m.height == prior.height
            && m.capture <= prior.capture
        {
            metrics.out_of_order();
        }
    }
    pub fn schedule(&mut self, cap: &Capture, frame: &Arc<Frame>, input: &Evidence, r: &Reply) {
        let m = frame.meta;
        let at = m.capture;
        let context = input.context;
        let token = if context.flags & ARMED != 0 {
            context.token
        } else {
            0
        };
        let tag = self.display.tag(input.epoch, m);
        let now = qpc_now();
        let mut aligned = false;
        let movement = input.movement.id != 0;
        let enabled = self.display.selection.enabled.load(Acquire);
        let recording = if enabled && token > 0 {
            cap.port.recordings.diagnostic_ticket(cap, at)
        } else {
            0
        };
        let requested = r.flags & REQUEST_POSE != 0;
        let diagnostic = recording != 0 && context.anchor > 0;
        let wide = recording != 0
            && self.has_scene
            && self.display.failed.load(Acquire) & 4 == 0
            && self.sweep.due(recording, token, requested, at, self.hz);
        let signals = enabled && self.policies.as_ref().is_some_and(|p| p.signals);
        let overlay =
            self.overlay || signals || movement || self.display.demand.load(Acquire) >= now;
        let detector = if token == 0 && (enabled || movement) && self.objects.is_some() {
            self.display.selection.scheduled(movement, signals)
        } else {
            None
        };
        if cap.gpu {
            // A GPU-only frame can precede an enable or demand edge. Request
            // pixels for subsequent captures before considering any CPU jobs.
            let pose = enabled && (overlay || diagnostic || wide || token > 0 && requested);
            cap.set_model_demand(movement || pose || detector.is_some(), at, self.hz);
        }
        if movement
            && token == 0
            && !frame.pixels.is_empty()
            && let Some(p) = &mut self.policies
        {
            p.offer_hud(
                Job {
                    tag,
                    frame: frame.clone(),
                    context,
                    focus: Focus::default(),
                    until: at + ms_ticks(1250., self.hz),
                    movement,
                    shot: false,
                    diagnostic: Default::default(),
                    owner: input.movement,
                    poses: None,
                    subject: (0, 0),
                },
                self.hz,
            );
        }
        self.display.priority.store(token, Release);
        if self.display.guides.enabled() {
            let pilot = if input.movement.role == crate::motion_v1::PILOT {
                input.movement.id
            } else {
                0
            };
            self.display.guides.offer(
                frame,
                tag.owner,
                tag.revision,
                pilot,
                self.display.caption_busy(),
                self.hz,
            );
        }
        if let Some(w) = &self.grading
            && !frame.pixels.is_empty()
        {
            self.probe.sample(Image::from(frame.as_ref()), at);
            if token == 0 {
                w.queue.offer(Job {
                    tag,
                    frame: frame.clone(),
                    owner: input.movement,
                    poses: None,
                    subject: (0, 0),
                    context,
                    focus: Focus::default(),
                    until: at + ms_ticks(500., self.hz),
                    movement: false,
                    shot: false,
                    diagnostic: Default::default(),
                });
            }
        }
        if r.flags & REQUEST_FOCUS != 0 {
            self.last_focus = Some((r.estimate.focus, at));
        }
        // GPU observers above can read their own regions. Never give the CPU
        // pose and detector paths a texture-only frame from the prior state.
        if frame.pixels.is_empty() {
            self.last_object_seen = None;
            return;
        }
        if (enabled || movement)
            && let Some(pose) = &self.poses
        {
            let decision = r.flags & (FORECAST | INVALIDATE | CONTINUE | WITHDRAW | BACKUP) != 0;
            if token > 0 {
                // Only provider-requested body samples can reach prediction.
                // The scene sweep runs after requests cease on this same press.
                let mut focus = r.estimate.pose;
                let prediction = !decision
                    && requested
                    && context.anchor == 0
                    && elapsed_ms(focus.until, now, self.hz) >= 25.;
                let cadence = if !diagnostic {
                    40.
                } else if self.display.selection.primary_cuda() {
                    12.
                } else {
                    33.
                };
                if wide {
                    focus = Focus {
                        region: Sweep::region(self.last_whole, self.last_focus, at, self.hz),
                        until: at + ms_ticks(250., self.hz),
                        ..Default::default()
                    };
                } else if diagnostic {
                    if !requested {
                        focus = Focus {
                            region: self.diagnostic_region(tag, token),
                            ..Default::default()
                        };
                    }
                    focus.until = at + ms_ticks(110., self.hz);
                }
                if enabled
                    && (prediction || wide || diagnostic && self.sweep.idle())
                    && at >= context.started
                    && now < focus.until
                    && (wide
                        || self.last_token != token
                        || elapsed_ms(at, self.last_shot, self.hz) >= cadence)
                {
                    aligned = pose.queue.offer(Job {
                        tag,
                        frame: frame.clone(),
                        owner: input.movement,
                        poses: None,
                        subject: (0, 0),
                        context,
                        focus,
                        until: focus.until,
                        movement: false,
                        shot: true,
                        diagnostic: self.sweep.reserve(recording, diagnostic, wide),
                    });
                    if aligned && wide {
                        self.sweep.last = at;
                        self.last_overlay = at;
                        if focus.region == Region::FULL {
                            self.last_whole = at;
                        }
                    } else if aligned {
                        self.last_token = token;
                        self.last_shot = at;
                    }
                }
            } else if !decision
                && overlay
                && (self.last_overlay == 0
                    || elapsed_ms(at, self.last_overlay, self.hz)
                        >= if movement { 30. } else { 80. })
            {
                let mut focus = Focus {
                    region: Region::FULL,
                    ..Default::default()
                };
                if !movement
                    && self.has_scene
                    && self.last_whole > 0
                    && elapsed_ms(at, self.last_whole, self.hz) < 450.
                    && let Some((recent, when)) = self.last_focus
                    && elapsed_ms(at, when, self.hz) < 1500.
                {
                    focus = recent;
                    if when != at {
                        focus.has_subject = 0;
                    }
                } else {
                    self.last_whole = at;
                }
                if movement && let Some(l) = &self.policies {
                    focus.region = l.area;
                }
                aligned = pose.queue.offer(Job {
                    tag,
                    frame: frame.clone(),
                    owner: input.movement,
                    poses: None,
                    subject: (0, 0),
                    context,
                    focus,
                    until: at + ms_ticks(250., self.hz),
                    movement,
                    shot: false,
                    diagnostic: Default::default(),
                });
                if aligned {
                    self.last_overlay = at;
                }
            }
        }
        if let Some(object) = &self.objects
            && let Some((policy, metrics)) = detector
        {
            let gap = if aligned { 8. } else { policy.interval };
            if (self.last_object == 0 || elapsed_ms(at, self.last_object, self.hz) >= gap)
                && object.queue.offer(Queued::thumbnail(
                    Job {
                        tag,
                        frame: frame.clone(),
                        owner: input.movement,
                        poses: None,
                        subject: (0, 0),
                        context,
                        focus: Focus::default(),
                        until: at + ms_ticks(policy.age, self.hz),
                        movement,
                        shot: false,
                        diagnostic: Default::default(),
                    },
                    metrics.clone(),
                ))
            {
                self.last_object = at;
            }
            self.last_object_seen = Some((metrics, m));
        } else {
            self.last_object_seen = None;
        }
    }
    pub(crate) fn acquisition_snapshot(&self) -> (&[Person], &[Line]) {
        (
            self.acquisition.as_ref().map_or(&[][..], |p| p.acquired()),
            &self.lines,
        )
    }
    pub fn drops(&self) -> u64 {
        self.display.rejected.load(Relaxed)
            + self
                .inference
                .as_ref()
                .map_or(0, |w| w.queue.lost.load(Relaxed))
            + self.policies.as_ref().map_or(0, |p| p.lost())
            + self
                .objects
                .as_ref()
                .map_or(0, |w| w.queue.lost.load(Relaxed))
            + [&self.poses, &self.grading]
                .into_iter()
                .flatten()
                .map(|w| w.queue.lost.load(Relaxed))
                .sum::<u64>()
    }
    pub fn track(
        &mut self,
        provider: &mut Provider,
        frame: &Frame,
        mut req: Request,
        cap: &Capture,
    ) -> Result<Reply> {
        let image = Image::from(frame);
        req.op = PLAN;
        let plan = provider.observe(&Observation::new(req))?.reply;
        self.lines.clear();
        if plan.flags & READ_TEXT != 0
            && let Some(ocr) = &mut self.ocr
        {
            if !ocr
                .read(image, &mut self.lines, || !cap.running())
                .map_err(|_| FAULT)?
            {
                return Err(STALE);
            }
            req.context.flags |= HAS_TEXT;
        }
        req.op = SEARCH;
        let mut search = Observation::new(req);
        search.lines = &self.lines;
        let area = provider.observe(&search)?.reply;
        let region = (area.flags & HAS_SEARCH != 0).then_some(area.region);
        let people = if let Some(model) = &mut self.acquisition {
            let start = qpc_now();
            let people = model.acquire(image, region).map_err(|_| FAULT)?;
            req.context.flags |= HAS_POSE;
            req.pose_token = req.context.token;
            req.pose_capture = req.capture;
            req.pose_ms = elapsed_ms(qpc_now(), start, self.hz);
            people
        } else {
            &[]
        };
        req.op = TRACK;
        let mut observation = Observation::new(req);
        observation.people = people;
        observation.lines = &self.lines;
        observation.pixels = image.pixels;
        observation.mask = &frame.mask;
        let view = provider.observe(&observation)?;
        self.court.clear();
        self.court.extend_from_slice(view.polygon);
        Ok(view.reply)
    }
}

#[cfg(test)]
mod sweep_checks {
    use super::*;

    #[test]
    fn scene_sweeps_require_a_prior_request_on_the_same_recorded_press_and_idle_worker() {
        let mut sweep = Sweep::default();
        assert!(!sweep.due(0, 5, true, 10, 1000));
        assert!(!sweep.due(9, 5, false, 11, 1000));
        assert!(!sweep.due(9, 5, true, 12, 1000));
        let requested = sweep.reserve(9, false, false);
        assert_eq!(requested.ticket, 0); // actual predictor requests survive recorder stop
        assert!(!sweep.due(9, 5, false, 13, 1000));
        let hands = requested.occupied.clone();
        drop(requested);
        assert!(!sweep.due(9, 5, false, 14, 1000));
        drop(hands);
        assert!(!sweep.due(10, 5, false, 15, 1000));
        assert!(!sweep.due(9, 6, false, 16, 1000));
        assert!(sweep.due(9, 5, false, 20, 1000));
        let scene = sweep.reserve(9, false, true);
        assert!(scene.wide && scene.ticket == 9);
        sweep.last = 20;
        assert!(!sweep.due(9, 5, false, 120, 1000));
        drop(scene);
        assert!(!sweep.due(9, 5, false, 119, 1000));
        assert!(sweep.due(9, 5, false, 120, 1000));
        assert!(!sweep.due(9, 5, true, 121, 1000));
    }

    #[test]
    fn scene_focus_expires_and_periodically_widens() {
        let region = Region {
            left: 0.2,
            top: 0.1,
            width: 0.4,
            height: 0.6,
        };
        let focus = Some((
            Focus {
                region,
                ..Default::default()
            },
            100,
        ));
        assert_eq!(Sweep::region(0, focus, 300, 1000), Region::FULL);
        assert_eq!(Sweep::region(900, focus, 1349, 1000), region);
        assert_eq!(Sweep::region(900, focus, 1350, 1000), Region::FULL);
        assert_eq!(Sweep::region(1500, focus, 1600, 1000), Region::FULL);
        assert_eq!(Sweep::region(1500, None, 1601, 1000), Region::FULL);
    }
}
