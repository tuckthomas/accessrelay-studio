//! Queues reserve before cloning a frame. File ownership never reaches a producer.
use super::*;
use crate::{
    control::{
        Pad,
        bus::{Evidence, Snapshot},
        input::Sample,
        scheduler::Receipt,
    },
    live_v3::{Context, Poll, Reply},
    video::Picture,
    vision::{
        frame::{Frame, Metadata},
        model::{
            Display,
            workers::{Detections, Poses, Scene},
        },
    },
};
use std::sync::{
    Weak,
    mpsc::{self, Receiver, SyncSender},
};
const BUDGET: u64 = 96 << 20;
const CAPACITY: u64 = 1024;

struct Link {
    serial: u64,
    mode: AtomicU64,
    listener: Mutex<Weak<Sink>>,
}
impl Default for Link {
    fn default() -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(1);
        Self {
            serial: NEXT.fetch_add(1, Relaxed),
            mode: AtomicU64::new(0),
            listener: Mutex::new(Weak::new()),
        }
    }
}
impl Link {
    fn get(&self) -> Option<Arc<Sink>> {
        if self.mode.load(Acquire) == 0 {
            return None;
        }
        let sink = self.listener.try_lock().ok()?.upgrade()?;
        if sink.job.stop.load(Acquire) {
            None
        } else {
            Some(sink)
        }
    }
}
#[derive(Default)]
pub(crate) struct Taps([Arc<Link>; 2]);
pub(super) struct Guard {
    links: Vec<Arc<Link>>,
    sink: Arc<Sink>,
}
impl Guard {
    // A new controller owner can replace only the input link. Keep the media
    // link pinned to the exact source chosen when the recording started.
    pub fn replace_input(&mut self, taps: &Taps) -> Result<(), crate::engine::Error> {
        let Some(old) = self.links.first() else {
            return Err(state("Missing game input link"));
        };
        if Arc::ptr_eq(old, &taps.0[0]) || self.sink.job.stop.load(Acquire) {
            return Ok(());
        }
        let sink = self.sink.clone();
        self.link(taps, 0, &sink)?;
        let previous = self.links.swap_remove(0);
        if let Ok(mut weak) = previous.listener.lock()
            && weak.ptr_eq(&Arc::downgrade(&sink))
        {
            previous.mode.store(0, Release);
            *weak = Weak::new();
        }
        Ok(())
    }
    pub fn link(
        &mut self,
        taps: &Taps,
        index: usize,
        sink: &Arc<Sink>,
    ) -> Result<(), crate::engine::Error> {
        let link = &taps.0[index];
        let mut weak = link
            .listener
            .lock()
            .map_err(|_| state("Recorder listener unavailable"))?;
        if weak.upgrade().is_some() {
            return Err(state("This recording source already has a listener"));
        }
        *weak = Arc::downgrade(sink);
        self.links.push(link.clone());
        link.mode.store(u64::from(sink.job.cfg.mode), Release);
        Ok(())
    }
}
impl Drop for Guard {
    fn drop(&mut self) {
        for link in &self.links {
            if let Ok(mut weak) = link.listener.lock()
                && weak.ptr_eq(&Arc::downgrade(&self.sink))
            {
                link.mode.store(0, Release);
                *weak = Weak::new();
            }
        }
    }
}
#[derive(Clone, Copy)]
pub(super) struct Input {
    pub controller: u64,
    pub raw: Sample,
    pub sent: i64,
    pub output: Pad,
    pub accepted: bool,
    pub deadline: bool,
    pub before: i64,
    pub live: bool,
}
pub(super) struct Observation {
    pub meta: Metadata,
    pub owner: u64,
    pub at: i64,
    pub micros: u64,
    pub context: Context,
    pub requested: Option<Snapshot>,
    pub previous: Option<Receipt>,
    pub result: Reply,
    pub court: Vec<crate::live_v3::Point>,
    pub fresh: bool,
    pub submitted: bool,
    pub queued: bool,
    pub pose: Option<Box<Poses>>,
    pub scene: Option<Arc<Scene>>,
    pub objects: Option<Arc<Detections>>,
}
pub(super) struct Trigger {
    pub owner: u64,
    pub context: Context,
    pub history: Vec<Poll>,
}
pub(super) enum Item {
    Packet(Arc<Picture>, u64),
    Input(Input),
    Frame(Box<Observation>, Option<Arc<Frame>>),
    Trigger(Trigger),
    Decision(i64, bool),
    Receipt(u64, Receipt),
    Feedback(crate::journal::Header, Vec<u8>),
}
pub(super) struct Ticket {
    counts: Arc<Counters>,
    bytes: u64,
    image: bool,
}
impl Ticket {
    fn extend(&mut self, bytes: u64) -> bool {
        if self
            .counts
            .memory
            .fetch_update(Relaxed, Relaxed, |n| {
                (n + bytes <= BUDGET).then_some(n + bytes)
            })
            .is_err()
        {
            return false;
        }
        self.bytes += bytes;
        true
    }
}
impl Drop for Ticket {
    fn drop(&mut self) {
        self.counts.queued.fetch_sub(1, Relaxed);
        self.counts.memory.fetch_sub(self.bytes, Relaxed);
        if self.image {
            self.counts.images.fetch_sub(1, Relaxed);
        }
    }
}
pub(super) struct Queued {
    pub item: Item,
    pub at: i64,
    pub _ticket: Ticket,
}
pub(super) struct Sink {
    job: Arc<Job>,
    last_pose: AtomicI64,
    tx: SyncSender<Queued>,
}
pub(super) type Inlet = Receiver<Queued>;
pub(super) fn open(job: &Arc<Job>) -> (Arc<Sink>, Inlet) {
    let (tx, rx) = mpsc::sync_channel(CAPACITY as usize);
    (
        Arc::new(Sink {
            job: job.clone(),
            last_pose: AtomicI64::new(0),
            tx,
        }),
        rx,
    )
}
impl Sink {
    fn reserve(&self, bytes: u64, image: bool) -> Option<Ticket> {
        let c = &self.job.counts;
        c.queued
            .fetch_update(Relaxed, Relaxed, |n| (n < CAPACITY).then_some(n + 1))
            .ok()?;
        let mut t = Ticket {
            counts: c.clone(),
            bytes: 0,
            image: false,
        };
        c.memory
            .fetch_update(Relaxed, Relaxed, |n| {
                (n + bytes <= BUDGET).then_some(n + bytes)
            })
            .ok()?;
        t.bytes = bytes;
        if image {
            c.images
                .fetch_update(Relaxed, Relaxed, |n| (n < 2).then_some(n + 1))
                .ok()?;
            t.image = true;
        }
        Some(t)
    }
    fn send(&self, t: Ticket, item: Item) -> bool {
        !self.job.stop.load(Acquire)
            && self
                .tx
                .try_send(Queued {
                    item,
                    at: qpc_now(),
                    _ticket: t,
                })
                .is_ok()
    }
    fn event(&self, value: Item) {
        if !self.reserve(0, false).is_some_and(|t| self.send(t, value)) {
            self.job.counts.events.fetch_add(1, Relaxed);
        }
    }
}
impl Taps {
    pub(super) fn attach(
        &self,
        index: usize,
        sink: &Arc<Sink>,
    ) -> Result<Guard, crate::engine::Error> {
        let mut g = Guard {
            links: Vec::with_capacity(2),
            sink: sink.clone(),
        };
        g.link(self, index, sink)?;
        Ok(g)
    }
    pub fn pixels(&self) -> bool {
        self.0[1].mode.load(Acquire) == u64::from(IMAGES) || self.training()
    }
    pub fn training(&self) -> bool {
        self.0[1].mode.load(Acquire) == u64::from(TRAINING)
    }
    pub(crate) fn diagnostic_ticket(&self, capture: &Capture, at: i64) -> u64 {
        let mode = self.0[1].mode.load(Acquire);
        if mode != u64::from(IMAGES) && mode != u64::from(CLIPS) {
            return 0;
        }
        self.0[1]
            .get()
            .filter(|s| {
                matches!(s.job.cfg.mode, IMAGES | CLIPS)
                    && at >= s.job.start
                    && s.job
                        .capture
                        .as_ref()
                        .is_some_and(|c| std::ptr::eq(capture, c.as_ref()))
            })
            .map_or(0, |s| s.job.cfg.ticket)
    }
    pub fn packet(&self, picture: &Arc<Picture>, serial: u64) {
        for link in &self.0 {
            if let Some(s) = link.get() {
                if picture.timing.exit_qpc < s.job.start {
                    continue;
                }
                if !s
                    .reserve(picture.au.annex_b.len() as u64, false)
                    .is_some_and(|t| s.send(t, Item::Packet(picture.clone(), serial)))
                {
                    s.job.counts.packets.fetch_add(1, Relaxed);
                    s.job.counts.idr.store(true, Release);
                }
            }
        }
    }
    pub fn input(
        &self,
        raw: Sample,
        output: Pad,
        accepted: bool,
        deadline: bool,
        before: i64,
        live: bool,
    ) {
        for (i, link) in self.0.iter().enumerate() {
            if i == 1 && !self.training() {
                continue;
            }
            let Some(s) = link.get() else { continue };
            let sent = qpc_now();
            let input = Input {
                controller: link.serial,
                raw,
                before,
                live,
                sent,
                output,
                accepted,
                deadline,
            };
            if !s
                .reserve(0, false)
                .is_some_and(|t| s.send(t, Item::Input(input)))
            {
                s.job.counts.inputs.fetch_add(1, Relaxed);
            }
        }
    }
    pub fn decision(&self, at: i64, accepted: bool) {
        if let Some(s) = self.0[1].get() {
            s.event(Item::Decision(at, accepted));
        }
    }
    pub fn trigger(&self, e: &Evidence) {
        let at = e.context.trigger_at;
        if at <= 0 || self.0[1].mode.load(Acquire) != u64::from(CLIPS) {
            return;
        }
        if let Some(s) = self.0[1].get()
            && at >= s.job.start
            && at > s.job.counts.press.fetch_max(at, Relaxed)
        {
            s.event(Item::Trigger(Trigger {
                owner: e.epoch,
                context: e.context,
                history: e.history.clone(),
            }));
        }
    }
    pub fn receipt(&self, owner: u64, r: Receipt) {
        if self.0[1].mode.load(Acquire) == u64::from(CLIPS)
            && let Some(s) = self.0[1].get()
        {
            s.event(Item::Receipt(owner, r));
        }
    }
    pub fn feedback(&self, h: crate::journal::Header, body: &[u8]) {
        if self.0[1].mode.load(Acquire) == u64::from(CLIPS)
            && let Some(s) = self.0[1].get()
        {
            s.event(Item::Feedback(h, body.to_vec()));
        }
    }
    #[allow(clippy::too_many_arguments)]
    pub fn frame(
        &self,
        c: &Capture,
        d: &Display,
        frame: &Arc<Frame>,
        input: &Evidence,
        reply: &Reply,
        tracker: Option<&Reply>,
        court: &[crate::live_v3::Point],
        at: i64,
        micros: u64,
        fresh: bool,
        submitted: bool,
        queued: bool,
    ) {
        let Some(s) = self.0[1].get() else { return };
        let m = frame.meta;
        if m.capture < s.job.start
            || !s
                .job
                .capture
                .as_ref()
                .is_some_and(|v| std::ptr::eq(c, v.as_ref()))
        {
            return;
        }
        let counts = &s.job.counts;
        counts.frames.fetch_add(1, Relaxed);
        let image = matches!(s.job.cfg.mode, IMAGES | TRAINING) || s.job.cfg.hwnd != 0;
        let cost = if image {
            (m.stride() * m.height) as u64
        } else {
            0
        };
        let Some(mut ticket) = s.reserve(cost, image).or_else(|| s.reserve(0, false)) else {
            counts.events.fetch_add(1, Relaxed);
            return;
        };
        let pixels = ticket.image.then(|| frame.clone());
        let hz = qpc_frequency();
        let (pose, scene, objects, _) = if fresh && matches!(s.job.cfg.mode, IMAGES | CLIPS) {
            d.presentation(input.epoch, m, hz)
        } else {
            Default::default()
        };
        // Queue at most one detached copy of a completed pose. Slow writers
        // must never retain the predictor's reusable body samples.
        let pose = pose
            .filter(|p| {
                p.at >= s.job.start
                    && p.at > s.last_pose.load(Acquire)
                    && p.at < m.capture
                    && (!p.shot
                        || (p.token == input.context.token
                            && input.context.flags & crate::live_v3::ARMED != 0
                            && p.at >= input.context.started
                            && at <= p.until
                            && m.capture - p.at <= hz * 110 / 1000))
            })
            .and_then(|p| {
                let bytes = size_of::<Poses>() + std::mem::size_of_val(p.people.as_slice());
                if ticket.extend(bytes as u64) {
                    Some(Box::new((*p).clone()))
                } else {
                    counts.events.fetch_add(1, Relaxed);
                    None
                }
            });
        let pose_at = pose.as_ref().map(|p| p.at);
        let entry = Observation {
            meta: m,
            owner: input.epoch,
            at,
            micros,
            context: input.context,
            requested: c.port.latest.try_lock().ok().map(|v| *v),
            previous: input.receipt,
            result: if s.job.cfg.mode == TRAINING {
                *tracker.unwrap_or(reply)
            } else {
                *reply
            },
            court: if s.job.cfg.mode == TRAINING {
                court.to_vec()
            } else {
                Vec::new()
            },
            fresh,
            submitted,
            queued,
            pose,
            scene: scene.filter(|view| view.poses.at >= s.job.start),
            objects: objects.filter(|view| view.capture >= s.job.start),
        };
        if !s.send(ticket, Item::Frame(Box::new(entry), pixels)) {
            counts.events.fetch_add(1, Relaxed);
        } else if let Some(at) = pose_at {
            s.last_pose.store(at, Release);
        }
    }
}
