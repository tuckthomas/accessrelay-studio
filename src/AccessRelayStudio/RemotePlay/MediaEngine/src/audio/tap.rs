//! A single explicit caption source. Producers never wait for the consumer.
//! Selection, stream generation and packet ages are separate from UI state.
use super::{
    SAMPLE_RATE,
    capture::{BATCH, Capture, Decimator, duration},
};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    platform::Apartment,
};
use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex, RwLock, Weak,
        atomic::{AtomicBool, AtomicU64, Ordering::*},
        mpsc,
    },
    thread::{self, JoinHandle},
    time::Duration,
};

const CAPACITY: usize = 128;
static SOURCE: RwLock<Weak<Feed>> = RwLock::new(Weak::new());
static ACTIVE: AtomicBool = AtomicBool::new(false);
static NEXT: AtomicU64 = AtomicU64::new(1);

pub(super) fn generation() -> u64 {
    NEXT.fetch_add(1, Relaxed)
}
pub(crate) enum Source {
    Xbox,
    Loopback(Option<String>),
}
#[derive(Clone)]
pub(crate) struct Packet {
    pub generation: u64,
    pub outbound: bool,
    pub first: i64,
    pub end: i64,
    pub len: usize,
    pub pcm: [i16; 960],
}
struct LoopbackClock {
    stream: u64,
    gaps: u64,
}

impl LoopbackClock {
    fn observe(&mut self, feed: &Feed, gaps: u64) {
        if self.gaps != gaps {
            // Rotate even when the device reports a gap inside one drain.
            // Older packets can still precede this packet in the mailbox.
            self.stream = generation();
            feed.lost.fetch_add(gaps.saturating_sub(self.gaps), Relaxed);
            self.gaps = gaps;
        }
    }
}

struct Feed {
    id: u64,
    xbox: bool,
    queue: Mutex<VecDeque<Packet>>,
    lost: AtomicU64,
    stop: AtomicBool,
    started: i64,
    error: Mutex<Option<String>>,
}
impl Feed {
    fn offer(&self, generation: u64, outbound: bool, end: i64, samples: &[i16]) {
        if samples.is_empty() || end <= self.started || self.stop.load(Acquire) {
            return;
        }
        if samples.len() > 960 || end - duration(samples.len(), 16_000) < self.started {
            self.lost.fetch_add(1, Relaxed);
            return;
        }
        let Ok(mut q) = self.queue.try_lock() else {
            self.lost.fetch_add(1, Relaxed);
            return;
        };
        if q.len() >= CAPACITY {
            q.pop_front();
            self.lost.fetch_add(1, Relaxed);
        }
        let mut packet = Packet {
            generation,
            outbound,
            first: end - duration(samples.len(), 16_000),
            end,
            len: samples.len(),
            pcm: [0; 960],
        };
        packet.pcm[..samples.len()].copy_from_slice(samples);
        q.push_back(packet);
    }
    fn capture(
        &self,
        id: Option<String>,
        ready: mpsc::SyncSender<Result<(), String>>,
    ) -> Result<(), String> {
        let _apt = Apartment::mta().ok_or("Windows audio initialization failed.")?;
        let mut input = Capture::loopback(id.as_deref().unwrap_or(""))?;
        if ready.send(Ok(())).is_err() {
            return Ok(());
        }
        let mut clock = LoopbackClock { stream: generation(), gaps: 0 };
        while !self.stop.load(Acquire) {
            input.read(|samples, end, gaps| {
                clock.observe(self, gaps);
                self.offer(clock.stream, false, end, samples);
                Ok(())
            })?;
            clock.observe(self, input.discontinuities());
            thread::park_timeout(Duration::from_millis(4));
        }
        Ok(())
    }
}

pub(crate) struct Subscription {
    feed: Arc<Feed>,
    thread: Option<JoinHandle<()>>,
}
impl Subscription {
    pub(crate) fn open(source: Source) -> Result<Self, String> {
        let feed = Arc::new(Feed {
            id: generation(),
            xbox: matches!(&source, Source::Xbox),
            queue: Mutex::new(VecDeque::with_capacity(CAPACITY)),
            lost: AtomicU64::new(0),
            stop: AtomicBool::new(false),
            started: qpc_now(),
            error: Mutex::new(None),
        });
        {
            let mut current = SOURCE.write().map_err(|_| "Caption source unavailable.")?;
            if current.upgrade().is_some() {
                return Err("Stop the selected caption source before starting another.".into());
            }
            *current = Arc::downgrade(&feed);
            ACTIVE.store(true, Release);
        }
        let mut s = Self { feed, thread: None };
        if let Source::Loopback(id) = source {
            let live = s.feed.clone();
            let (tx, rx) = mpsc::sync_channel(1);
            s.thread = Some(
                thread::Builder::new()
                    .name("ar-caption-loopback".into())
                    .spawn(move || {
                        if let Err(e) = live.capture(id, tx.clone()) {
                            let _ = tx.try_send(Err(e.clone()));
                            if let Ok(mut err) = live.error.lock() {
                                *err = Some(e);
                            }
                        }
                    })
                    .map_err(|e| e.to_string())?,
            );
            match rx.recv_timeout(Duration::from_secs(5)) {
                Ok(result) => result?,
                Err(_) => {
                    // An endpoint driver can stall in activation. Fence the
                    // reader immediately; it exits when COM hands control back.
                    s.feed.stop.store(true, Release);
                    s.thread.take();
                    return Err("Playback loopback capture did not start.".into());
                }
            }
        }
        Ok(s)
    }
    pub(crate) fn lost(&self) -> u64 {
        self.feed.lost.load(Relaxed)
    }
    pub(crate) fn pop(&self) -> Result<Option<Packet>, String> {
        if self.thread.as_ref().is_some_and(|t| t.is_finished()) {
            let reason = self.feed.error.lock().ok().and_then(|s| s.clone());
            return Err(reason.unwrap_or_else(|| "Playback loopback capture stopped.".into()));
        }
        let Ok(mut q) = self.feed.queue.try_lock() else {
            return Ok(None);
        };
        let now = qpc_now();
        let hz = qpc_frequency();
        while let Some(p) = q.pop_front() {
            if now - p.end <= 2 * hz {
                return Ok(Some(p));
            }
            self.feed.lost.fetch_add(1, Relaxed);
        }
        Ok(None)
    }
}
impl Drop for Subscription {
    fn drop(&mut self) {
        self.feed.stop.store(true, Release);
        if let Ok(mut current) = SOURCE.write() {
            if current.ptr_eq(&Arc::downgrade(&self.feed)) {
                ACTIVE.store(false, Release);
                *current = Weak::new();
            }
        }
        if let Some(t) = self.thread.take() {
            t.thread().unpark();
            let _ = t.join();
        }
    }
}

fn current() -> Option<Arc<Feed>> {
    if !ACTIVE.load(Acquire) {
        return None;
    }
    SOURCE.try_read().ok()?.upgrade()
}

pub(super) struct XboxFeed(Arc<Feed>);
pub(super) fn xbox() -> Option<XboxFeed> {
    current().filter(|f| f.xbox).map(XboxFeed)
}
impl XboxFeed {
    pub fn id(&self) -> u64 {
        self.0.id
    }
    pub fn incoming(&self, stream: u64, end: i64, pcm: &[i16]) {
        self.0.offer(stream, false, end, pcm);
    }
}

/// One reference path per live utterance. Resampler history must not leak
/// between different caption sessions, output devices or mute generations.
pub(super) struct Outbound {
    id: u64,
    subscription: u64,
    decimator: Decimator,
    last_end: i64,
}
impl Default for Outbound {
    fn default() -> Self {
        Self {
            id: generation(),
            subscription: 0,
            decimator: Default::default(),
            last_end: 0,
        }
    }
}
impl Outbound {
    pub fn offer(&mut self, samples: &[f32], end: i64) {
        let Some(feed) = current() else { return };
        if self.subscription != feed.id || end - self.last_end > qpc_frequency() / 2 {
            *self = Self::default();
            self.subscription = feed.id;
        }
        let mut pcm = [0i16; 960];
        let mut start = 0;
        while start < samples.len() {
            let stop = (start + BATCH).min(samples.len());
            let n = self.decimator.convert(&samples[start..stop], &mut pcm);
            if n != 0 {
                let tick = (end - duration(samples.len() - stop, SAMPLE_RATE))
                    .max(self.last_end + duration(n, 16_000));
                feed.offer(self.id, true, tick, &pcm[..n]);
                self.last_end = tick;
            }
            start = stop;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn source(xbox: bool) -> Feed {
        Feed {
            id: generation(),
            xbox,
            queue: Mutex::new(VecDeque::with_capacity(CAPACITY)),
            lost: 0.into(),
            stop: false.into(),
            started: 0,
            error: Mutex::new(None),
        }
    }

    #[test]
    fn loopback_changes_generation_before_delivering_a_post_gap_packet() {
        let feed = source(false);
        let mut clock = LoopbackClock { stream: generation(), gaps: 0 };
        let span = duration(160, 16_000);
        for (i, gaps) in [0, 0, 2, 2].into_iter().enumerate() {
            clock.observe(&feed, gaps);
            feed.offer(clock.stream, false, (i + 1) as i64 * span, &[7; 160]);
        }
        assert_eq!(feed.lost.load(Relaxed), 2);
        let q = feed.queue.lock().unwrap();
        assert_eq!(q.len(), 4);
        assert_eq!(q[0].generation, q[1].generation);
        assert_ne!(q[1].generation, q[2].generation);
        assert_eq!(q[2].generation, q[3].generation);
    }

    #[test]
    fn caption_queue_bounds_pressure_and_fences_stopped_sources() {
        let feed = source(true);
        let span = duration(160, 16_000);
        for index in 1..=CAPACITY + 1 {
            feed.offer(
                index as u64,
                index % 2 == 1,
                span * index as i64,
                &[12; 160],
            );
        }
        assert_eq!(feed.lost.load(Relaxed), 1);
        feed.stop.store(true, Release);
        feed.offer(99, true, span * (CAPACITY + 2) as i64, &[21; 160]);
        let queue = feed.queue.lock().unwrap();
        assert_eq!(queue.len(), CAPACITY);
        let first = queue.front().unwrap();
        assert_eq!(first.generation, 2);
        assert!(!first.outbound);
        assert_eq!(first.end - first.first, span);
        assert_eq!(first.pcm[first.len - 1], 12);
        assert_eq!(queue.back().unwrap().generation, (CAPACITY + 1) as u64);
    }
}
