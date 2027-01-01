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
    RwLock, Weak,
    mpsc::{self, Receiver, SyncSender},
};
const BUDGET: u64 = 96 << 20;
const CAPACITY: u64 = 1024;

struct Link {
    serial: u64,
    mode: AtomicU64,
    // Capture, input and frame producers may all read concurrently. A pixel
    // demand check must not prevent a simultaneous poll from being recorded.
    listener: RwLock<Weak<Sink>>,
}
impl Default for Link {
    fn default() -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(1);
        Self {
            serial: NEXT.fetch_add(1, Relaxed),
            mode: AtomicU64::new(0),
            listener: RwLock::new(Weak::new()),
        }
    }
}
impl Link {
    fn get(&self) -> Option<Arc<Sink>> {
        if self.mode.load(Acquire) == 0 {
            return None;
        }
        let sink = self.listener.try_read().ok()?.upgrade()?;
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
        if let Ok(mut weak) = previous.listener.write()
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
            .write()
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
            if let Ok(mut weak) = link.listener.write()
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
        let link = &self.0[1];
        let mode = link.mode.load(Acquire);
        if mode != u64::from(IMAGES) && mode != u64::from(TRAINING) {
            return false;
        }
        // The writer holds its guard while draining. Stop requesting readback
        // on pause, but keep the training interlock until the guard is gone.
        link.get()
            .is_some_and(|s| matches!(s.job.cfg.mode, IMAGES | TRAINING))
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
            if (i == 1 && s.job.cfg.mode != TRAINING)
                || (raw.at > 0 && raw.at < s.job.start)
                || (before > 0 && before < s.job.start)
            {
                continue;
            }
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
        if let Some(s) = self.0[1].get()
            && matches!(s.job.cfg.mode, IMAGES | CLIPS)
            && at >= s.job.start
        {
            s.event(Item::Decision(at, accepted));
        }
    }
    pub fn trigger(&self, e: &Evidence) {
        let at = e.context.trigger_at;
        if at <= 0 || self.0[1].mode.load(Acquire) != u64::from(CLIPS) {
            return;
        }
        if let Some(s) = self.0[1].get()
            && s.job.cfg.mode == CLIPS
            && at >= s.job.start
            && at > s.job.counts.press.fetch_max(at, Relaxed)
        {
            s.event(Item::Trigger(Trigger {
                owner: e.epoch,
                context: e.context,
                // The controller freezes up to half a second before a press.
                // A new clip session has no consent for earlier polls.
                history: e
                    .history
                    .iter()
                    .copied()
                    .filter(|p| p.at >= s.job.start)
                    .collect(),
            }));
        }
    }
    pub fn receipt(&self, owner: u64, r: Receipt) {
        if self.0[1].mode.load(Acquire) == u64::from(CLIPS)
            && let Some(s) = self.0[1].get()
            && s.job.cfg.mode == CLIPS
            && r.press >= s.job.start
        {
            s.event(Item::Receipt(owner, r));
        }
    }
    pub fn feedback(&self, h: crate::journal::Header, body: &[u8]) {
        if self.0[1].mode.load(Acquire) == u64::from(CLIPS)
            && let Some(s) = self.0[1].get()
            && s.job.cfg.mode == CLIPS
            && h.captured >= s.job.start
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
        let mut context = input.context;
        // A fresh frame can still refer to a frozen press or poll from the
        // previous session. Do not export that historical controller sample.
        if context.trigger_at < s.job.start {
            context.trigger_at = 0;
        }
        if context.input < s.job.start {
            context.flags &= !crate::live_v3::CONNECTED;
            context.paddles = 0;
        }
        let entry = Observation {
            meta: m,
            owner: input.epoch,
            at,
            micros,
            context,
            requested: c
                .port
                .latest
                .try_lock()
                .ok()
                .map(|v| *v)
                .filter(|v| v.at >= s.job.start),
            previous: input.receipt.filter(|r| r.press >= s.job.start),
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::vision::model::Models;

    const START: i64 = 100;

    fn capture() -> Arc<Capture> {
        let (port, _commands) = Port::create(1).unwrap();
        Capture::new(port, None, false, true).unwrap()
    }

    // Only the producer side, no writer, file, codec or capture thread.
    fn sink(c: &Arc<Capture>, mode: u32) -> (Arc<Sink>, Inlet) {
        open(&Arc::new(Job {
            cfg: Config {
                ticket: u64::from(mode) + 10,
                mode,
                id: "fixture".into(),
                root: Default::default(),
                created: String::new(),
                gst: Default::default(),
                hwnd: 0,
                pid: 0,
                title: String::new(),
                encoding: String::new(),
                plugin: None,
                context: Value::Null,
                duration_ms: 0,
                bytes: 0,
            },
            start: START,
            manual: None,
            port: c.port.clone(),
            source: None,
            capture: Some(c.clone()),
            stop: AtomicBool::new(false),
            counts: Default::default(),
            status: Default::default(),
        }))
    }

    #[test]
    fn pressure_rolls_back_reservations_and_retains_metadata() {
        let c = capture();
        let (s, rx) = sink(&c, IMAGES);
        let taps = &c.port.recordings;
        let _guard = taps.attach(1, &s).unwrap();
        let counts = &s.job.counts;
        let mut first = s.reserve(BUDGET - 8, true).unwrap();
        let second = s.reserve(4, true).unwrap();
        assert!(s.reserve(4, true).is_none()); // image slots full
        assert!(first.extend(4));
        assert!(!first.extend(1));
        assert!(s.reserve(1, false).is_none()); // bytes full
        assert_eq!(counts.memory.load(Relaxed), BUDGET);
        assert_eq!(counts.queued.load(Relaxed), 2);

        let display = Display::new(&mut Models::default(), false, true, false);
        let frame = Arc::new(Frame {
            meta: Metadata {
                capture: START,
                width: 1,
                height: 1,
                ..Default::default()
            },
            pixels: vec![0; 4],
            ..Default::default()
        });
        let input = Evidence {
            context: Context {
                flags: crate::live_v3::CONNECTED,
                input: START - 1,
                trigger_at: START - 1,
                ..Default::default()
            },
            receipt: Some(Receipt {
                press: START - 1,
                ..Default::default()
            }),
            ..Default::default()
        };
        taps.frame(
            &c,
            &display,
            &frame,
            &input,
            &Reply::default(),
            None,
            &[],
            START,
            0,
            true,
            false,
            false,
        );
        let Item::Frame(o, None) = rx.try_recv().unwrap().item else {
            panic!("expected observation without retained pixels");
        };
        assert_eq!(o.meta.capture, START);
        assert_eq!(o.context.trigger_at, 0);
        assert_eq!(o.context.flags & crate::live_v3::CONNECTED, 0);
        assert!(o.previous.is_none());
        assert_eq!(Arc::strong_count(&frame), 1);
        drop((first, second));
        assert_eq!(counts.images.load(Relaxed), 0);
        assert_eq!(counts.memory.load(Relaxed), 0);

        let full: Vec<_> = (0..CAPACITY)
            .map(|_| s.reserve(0, false).unwrap())
            .collect();
        taps.decision(START, true);
        assert_eq!(counts.events.load(Relaxed), 1);
        drop(full);
        assert_eq!(counts.queued.load(Relaxed), 0);
        drop(rx);
        taps.decision(START, true);
        assert_eq!(counts.events.load(Relaxed), 2);
        assert_eq!(counts.queued.load(Relaxed), 0);
    }

    #[test]
    fn only_the_current_capture_and_consented_clip_history_are_recorded() {
        let c = capture();
        let taps = &c.port.recordings;
        let (s, rx) = sink(&c, CLIPS);
        let guard = taps.attach(1, &s).unwrap();
        assert!(!taps.pixels());
        assert_eq!(taps.diagnostic_ticket(&capture(), START), 0);
        assert_eq!(taps.diagnostic_ticket(&c, START - 1), 0);
        assert_eq!(taps.diagnostic_ticket(&c, START), s.job.cfg.ticket);
        let mut e = Evidence::default();
        e.context.trigger_at = START - 1;
        e.history.extend([START - 1, START].map(|at| Poll {
            at,
            ..Default::default()
        }));
        taps.trigger(&e);
        taps.decision(START - 1, true);
        taps.receipt(
            1,
            Receipt {
                press: START - 1,
                ..Default::default()
            },
        );
        taps.feedback(
            crate::journal::Header {
                captured: START - 1,
                ..Default::default()
            },
            b"{}",
        );
        assert!(rx.try_recv().is_err());
        e.context.trigger_at = START;
        taps.trigger(&e);
        taps.trigger(&e);
        let Item::Trigger(t) = rx.try_recv().unwrap().item else {
            panic!("expected trigger")
        };
        assert_eq!(t.history.len(), 1);
        assert_eq!(t.history[0].at, START);
        let pending = s.reserve(16, false).unwrap();
        s.job.pause();
        assert!(!s.send(pending, Item::Decision(START, true)));
        assert_eq!(s.job.counts.memory.load(Relaxed), 0);
        assert_eq!(taps.diagnostic_ticket(&c, START), 0);
        assert!(rx.try_recv().is_err());
        drop(guard);
        let (next, _) = sink(&c, IMAGES);
        let _guard = taps.attach(1, &next).unwrap();
        assert_eq!(taps.diagnostic_ticket(&c, START), next.job.cfg.ticket);
        assert!(taps.pixels());
        next.job.pause();
        assert!(!taps.pixels());
        assert_eq!(taps.diagnostic_ticket(&c, START), 0);
    }

    #[test]
    fn stopping_a_take_ends_input_and_pixel_demand_before_unlocking_training() {
        let c = capture();
        let taps = &c.port.recordings;
        let (s, rx) = sink(&c, TRAINING);
        let submit = |at| {
            taps.input(
                Sample {
                    at,
                    ..Default::default()
                },
                Pad::default(),
                true,
                false,
                at,
                true,
            )
        };
        submit(START);
        let guard = taps.attach(1, &s).unwrap();
        assert!(taps.training() && taps.pixels());
        assert_eq!(taps.diagnostic_ticket(&c, START), 0);
        submit(START - 1);
        let reader = taps.0[1].listener.read().unwrap();
        submit(START);
        drop(reader);
        assert!(matches!(rx.try_recv().unwrap().item, Item::Input(i) if i.raw.at == START));
        s.job.pause();
        submit(START + 1);
        assert!(taps.training() && !taps.pixels());
        drop(guard);
        assert!(!taps.training() && !taps.pixels());
        submit(START + 2);
        assert!(rx.try_recv().is_err());
    }
}
