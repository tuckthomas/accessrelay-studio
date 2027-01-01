//! Endpoints and codecs have no access to the transport. The session only
//! offers compressed packets and drains bounded, generation-checked output.
use super::{AudioEngine, CaptionCallback, OPUS_FRAME_SAMPLES as FRAME, capture, tap};
use crate::{
    abi::{AR_ERR_INVALID_ARG, AR_ERR_QUEUE_FULL, AR_ERR_STATE, ArMediaTelemetry, ffi_guard},
    d3d12::{qpc_frequency, qpc_now},
    session::{MediaSession, NetworkWake},
};
use std::{
    ffi::c_void,
    sync::{
        Arc, Mutex, OnceLock, Weak,
        atomic::{AtomicBool, AtomicI64, AtomicU8, AtomicU64, Ordering::*},
        mpsc,
    },
    thread::{self, JoinHandle},
    time::Duration,
};

const MAX_OPUS: usize = 1500;
const WAITING: u8 = 0;
const READY: u8 = 1;
const REFUSED: u8 = 2;
static ACTIVE: Mutex<Weak<Link>> = Mutex::new(Weak::new());
static OWNER: AtomicU64 = AtomicU64::new(0);

/// Each direction has one consumer. Only the consumer accesses its Receiver
/// lock, so a simultaneous consumer poll never causes a false queue-full.
struct Queue<T, const N: usize> {
    tx: mpsc::SyncSender<T>,
    rx: Mutex<mpsc::Receiver<T>>,
}
impl<T, const N: usize> Default for Queue<T, N> {
    fn default() -> Self {
        let (tx, rx) = mpsc::sync_channel(N);
        Self {
            tx,
            rx: Mutex::new(rx),
        }
    }
}
impl<T, const N: usize> Queue<T, N> {
    fn push(&self, block: T) -> bool {
        self.tx.try_send(block).is_ok()
    }
    fn pop(&self) -> Option<T> {
        self.rx.try_lock().ok()?.try_recv().ok()
    }
}
#[derive(Default, Clone, Copy)]
struct Stamp {
    epoch: u64,
    id: u64,
    end: i64,
}
struct Opus {
    bytes: [u8; MAX_OPUS],
    len: usize,
    stamp: Stamp,
}
impl Opus {
    fn empty(stamp: Stamp) -> Self {
        Self {
            bytes: [0; MAX_OPUS],
            len: 0,
            stamp,
        }
    }
}
struct Voice {
    pcm: [f32; FRAME],
    stamp: Stamp,
}

#[derive(Default)]
struct Pending {
    buf: Vec<f32>,
    last: u64,
}
impl Pending {
    fn new() -> Self {
        Self {
            buf: Vec::with_capacity(FRAME),
            last: 0,
        }
    }
    fn push(&mut self, link: &Link, epoch: u64, mut input: &[f32]) -> bool {
        let mut ok = true;
        while !input.is_empty() {
            let n = input.len().min(FRAME - self.buf.len());
            self.buf
                .extend(input[..n].iter().copied().map(capture::sanitize));
            input = &input[n..];
            if self.buf.len() != FRAME {
                continue;
            }
            let id = link.sequence.fetch_add(1, Relaxed) + 1;
            let mut pcm = [0.; FRAME];
            pcm.copy_from_slice(&self.buf);
            self.buf.clear();
            let stamp = Stamp {
                epoch,
                id,
                end: qpc_now(),
            };
            if link.valid(epoch) && link.pcm.push(Voice { pcm, stamp }) {
                self.last = id;
                link.queued.fetch_add(FRAME as u64, Relaxed);
                link.wake();
            } else {
                link.rejected.fetch_add(1, Relaxed);
                ok = false;
            }
        }
        ok
    }
}

pub(crate) struct Link {
    generation: u64,
    parent_stop: Arc<AtomicBool>,
    stopped: AtomicBool,
    bound: AtomicBool,
    request: AtomicU64,
    epoch: AtomicU64,
    chat: AtomicU8,
    stream: u64,
    volume: Arc<super::Volume>,
    legacy: Mutex<Pending>,
    caption: Mutex<Option<CaptionCallback>>,
    caption_revision: AtomicU64,
    input: Queue<Opus, 16>,
    pcm: Queue<Voice, 12>,
    tx: Queue<Opus, 12>,
    sequence: AtomicU64,
    next_send: AtomicI64,
    tx_ready: AtomicU64,
    tx_consumed: AtomicU64,
    completed: AtomicU64,
    failed_epoch: AtomicU64,
    received: AtomicU64,
    queued: AtomicU64,
    rejected: AtomicU64,
    dropped: AtomicU64,
    codec: OnceLock<thread::Thread>,
    pub(crate) network: Arc<NetworkWake>,
}

impl Link {
    pub(crate) fn new(generation: u64, parent_stop: Arc<AtomicBool>) -> Arc<Self> {
        Arc::new(Self {
            generation,
            parent_stop,
            stopped: false.into(),
            bound: false.into(),
            request: 0.into(),
            epoch: 0.into(),
            chat: WAITING.into(),
            stream: tap::generation(),
            volume: Arc::default(),
            legacy: Mutex::new(Pending::new()),
            caption: Mutex::new(None),
            caption_revision: 0.into(),
            input: Default::default(),
            pcm: Default::default(),
            tx: Default::default(),
            sequence: 0.into(),
            next_send: 0.into(),
            tx_ready: 0.into(),
            tx_consumed: 0.into(),
            completed: 0.into(),
            failed_epoch: 0.into(),
            received: 0.into(),
            queued: 0.into(),
            rejected: 0.into(),
            dropped: 0.into(),
            codec: OnceLock::new(),
            network: Arc::new(NetworkWake::new()),
        })
    }
    fn wake(&self) {
        if let Some(t) = self.codec.get() {
            t.unpark();
        }
    }
    fn open(&self) -> bool {
        !self.parent_stop.load(Acquire) && !self.stopped.load(Acquire)
    }
    fn active(&self) -> bool {
        self.open() && self.bound.load(Acquire)
    }
    fn valid(&self, epoch: u64) -> bool {
        self.open()
            && self.chat.load(Acquire) == READY
            && if epoch == 0 {
                !self.bound.load(Acquire)
            } else {
                self.bound.load(Acquire) && self.epoch.load(Acquire) == epoch
            }
    }
    fn bind(self: &Arc<Self>) -> Result<(), (i32, String)> {
        let mut route = ACTIVE
            .lock()
            .map_err(|_| (AR_ERR_STATE, "Audio route unavailable.".into()))?;
        if !self.open() {
            return Err((AR_ERR_STATE, "Audio session stopped.".into()));
        }
        if let Some(old) = route.upgrade() {
            if Arc::ptr_eq(&old, self) {
                return Ok(());
            }
            old.invalidate();
        }
        self.bound.store(true, Release);
        *route = Arc::downgrade(self);
        Ok(())
    }
    fn invalidate(&self) {
        self.bound.store(false, Release);
        self.epoch.store(0, Release);
        self.request.store(0, Release);
    }
    fn detach(self: &Arc<Self>) {
        let Ok(mut route) = ACTIVE.lock() else {
            self.invalidate();
            return;
        };
        self.invalidate();
        if route.ptr_eq(&Arc::downgrade(self)) {
            *route = Weak::new();
        }
    }
    pub(crate) fn volume(&self, percent: i32, muted: bool) {
        self.volume.set(percent, muted);
    }
    pub(crate) fn caption(&self, tap: Option<CaptionCallback>) {
        if let Ok(mut callback) = self.caption.lock() {
            *callback = tap;
            self.caption_revision.fetch_add(1, Release);
        }
    }
    pub(crate) fn allow(&self, accepted: bool) {
        self.chat
            .store(if accepted { READY } else { REFUSED }, Release);
        if !accepted {
            self.epoch.store(0, Release);
            if let Ok(mut legacy) = self.legacy.lock() {
                legacy.buf.clear();
            }
        }
    }
    pub(crate) fn managed(&self, input: &[f32]) -> Result<(), (i32, String)> {
        if !self.valid(0) {
            return Err((AR_ERR_STATE, "Managed voice route is closed.".into()));
        }
        if self
            .legacy
            .try_lock()
            .is_ok_and(|mut p| p.push(self, 0, input))
        {
            Ok(())
        } else {
            Err((AR_ERR_QUEUE_FULL, "Media voice queue is full.".into()))
        }
    }
    pub(crate) fn receive(&self, payload: &[u8]) {
        if self.open() && !payload.is_empty() && payload.len() <= MAX_OPUS {
            let mut packet = Opus::empty(Stamp {
                end: qpc_now(),
                epoch: if self.bound.load(Acquire) {
                    self.stream
                } else {
                    0
                },
                id: 0,
            });
            packet.len = payload.len();
            packet.bytes[..payload.len()].copy_from_slice(payload);
            if self.input.push(packet) {
                self.wake();
                return;
            }
        }
        self.dropped.fetch_add(1, Relaxed);
    }
    fn queue_packet(&self, packet: Opus) -> bool {
        let id = packet.stamp.id;
        if !self.tx.push(packet) {
            return false;
        }
        self.tx_ready.store(id, Release);
        self.network.signal();
        true
    }

    pub(crate) fn send_deadline(&self) -> Option<i64> {
        // Only a successfully enqueued Opus packet needs a wakeup. A failed
        // encode can advance completed ahead of an earlier accepted packet.
        (self.tx_ready.load(Acquire) > self.tx_consumed.load(Relaxed))
            .then(|| self.next_send.load(Relaxed))
    }

    pub(crate) fn transmit(&self, send: impl FnMut(&[u8]) -> bool) -> bool {
        self.transmit_at(qpc_now(), send)
    }

    fn transmit_at(&self, now: i64, mut send: impl FnMut(&[u8]) -> bool) -> bool {
        let due = self.next_send.load(Relaxed);
        if now < due {
            return false;
        }
        let mut sent = false;
        for _ in 0..3 {
            let Some(packet) = self.tx.pop() else { break };
            self.tx_consumed.store(packet.stamp.id, Relaxed);
            if self.valid(packet.stamp.epoch)
                && now - packet.stamp.end < qpc_frequency() / 4
                && send(&packet.bytes[..packet.len])
            {
                sent = true;
            } else {
                self.rejected.fetch_add(1, Relaxed);
                if self.valid(packet.stamp.epoch) {
                    self.failed_epoch.store(packet.stamp.epoch, Release);
                }
            }
            self.completed.fetch_max(packet.stamp.id, Release);
            if sent {
                // Keep a 20 ms RTP clock. Limit catch-up to 2 ms per block.
                let step = capture::duration(FRAME, super::SAMPLE_RATE);
                self.next_send
                    .store(due.max(now - step / 10) + step, Relaxed);
                break;
            }
        }
        sent
    }
    pub(crate) fn telemetry(&self, t: &mut ArMediaTelemetry) {
        t.audio_packets = self.received.load(Relaxed);
        t.volume_percent = self.volume.percent.load(Relaxed);
        t.muted = u8::from(self.volume.muted.load(Relaxed));
        t.voice_enabled = u8::from(self.chat.load(Relaxed) == READY);
        t.voice_frames_queued = self.queued.load(Relaxed);
    }
    pub(crate) fn start(self: &Arc<Self>, present: bool, smooth: bool) -> Worker {
        let link = self.clone();
        let worker = thread::Builder::new()
            .name("ar-media-codecs".into())
            .spawn(move || {
                struct Halt(Arc<Link>);
                impl Drop for Halt {
                    fn drop(&mut self) {
                        self.0.stopped.store(true, Release);
                        self.0.detach();
                    }
                }
                let _halt = Halt(link.clone());
                let _ = link.codec.set(thread::current());
                let Ok(mut audio) = AudioEngine::with_volume(present, smooth, link.volume.clone())
                else {
                    return;
                };
                let mut revision = 0;
                let mut outbound = tap::Outbound::default();
                let mut previous_epoch = 0;
                while link.open() {
                    let mut work = false;
                    if let Some(input) = link.input.pop() {
                        work = true;
                        let value = link.caption_revision.load(Acquire);
                        if revision != value {
                            if let Ok(cb) = link.caption.try_lock() {
                                revision = value;
                                audio.captions = Default::default();
                                audio.captions.callback = *cb;
                            }
                        }
                        let stream = if link.active() { input.stamp.epoch } else { 0 };
                        if qpc_now() - input.stamp.end >= qpc_frequency() / 4
                            || audio.decode_at(&input.bytes[..input.len], stream, input.stamp.end)
                                == 0
                        {
                            link.dropped.fetch_add(1, Relaxed);
                        } else {
                            link.received.fetch_add(1, Relaxed);
                        }
                    }
                    if let Some(block) = link.pcm.pop() {
                        work = true;
                        let stamp = block.stamp;
                        let mut packet = Opus::empty(stamp);
                        if link.valid(stamp.epoch) && qpc_now() - stamp.end < qpc_frequency() / 4 {
                            if previous_epoch != stamp.epoch {
                                // A fresh codec cannot leak predictive audio across mute or route changes.
                                let Ok(encoder) = opus_rs::OpusEncoder::new(
                                    super::SAMPLE_RATE as i32,
                                    1,
                                    opus_rs::Application::Voip,
                                ) else {
                                    break;
                                };
                                audio.encoder = encoder;
                                previous_epoch = stamp.epoch;
                                outbound = Default::default();
                            }
                            if let Ok(n) =
                                audio.encoder.encode(&block.pcm, FRAME, &mut packet.bytes)
                            {
                                packet.len = n;
                                if n > 0 && link.valid(stamp.epoch) && link.queue_packet(packet) {
                                    if stamp.epoch != 0 {
                                        outbound.offer(&block.pcm, stamp.end);
                                    }
                                    continue;
                                }
                            }
                        }
                        link.rejected.fetch_add(1, Relaxed);
                        if link.valid(stamp.epoch) {
                            link.failed_epoch.store(stamp.epoch, Release);
                        }
                        link.completed.fetch_max(stamp.id, Release);
                    }
                    if !work {
                        thread::park_timeout(Duration::from_millis(100));
                    }
                }
            })
            .ok();
        if worker.is_none() {
            self.stopped.store(true, Release);
        }
        Worker {
            link: self.clone(),
            worker,
        }
    }
}

pub(crate) struct Worker {
    link: Arc<Link>,
    worker: Option<JoinHandle<()>>,
}
impl Drop for Worker {
    fn drop(&mut self) {
        self.link.stopped.store(true, Release);
        self.link.detach();
        if let Some(worker) = self.worker.take() {
            worker.thread().unpark();
            let _ = worker.join();
        }
    }
}

/// A single live microphone or finite clip may own the Xbox route. Live
/// microphones can follow a new player, but a clip never crosses sessions.
pub(super) struct Xbox {
    owner: u64,
    epoch: u64,
    link: Option<Arc<Link>>,
    pending: Pending,
    live: bool,
}
impl Xbox {
    pub fn new(live: bool, cancelled: impl Fn() -> bool) -> Result<Self, String> {
        let owner = tap::generation();
        let deadline = qpc_now() + qpc_frequency() / 4;
        while OWNER.compare_exchange(0, owner, AcqRel, Acquire).is_err() {
            if cancelled() {
                return Err("Playback cancelled.".into());
            }
            if qpc_now() >= deadline {
                return Err("The Xbox voice route is already in use.".into());
            }
            thread::park_timeout(Duration::from_millis(5));
        }
        Ok(Self {
            owner,
            epoch: 0,
            link: None,
            pending: Pending::new(),
            live,
        })
    }
    pub fn stream(&self) -> u64 {
        self.link.as_ref().map_or(0, |x| x.stream)
    }
    pub fn ready(&mut self) -> Result<bool, String> {
        if self.link.as_ref().is_none_or(|x| !x.active()) {
            if self.link.is_some() && !self.live {
                return Err("The Xbox player disconnected.".into());
            }
            self.pending.buf.clear();
            self.pending.last = 0;
            self.link = ACTIVE
                .lock()
                .ok()
                .and_then(|x| x.upgrade())
                .filter(|x| x.active());
            let Some(link) = &self.link else {
                return if self.live {
                    Ok(false)
                } else {
                    Err("Open Studio’s Xbox player first.".into())
                };
            };
            self.epoch = tap::generation();
            let _ = link
                .chat
                .compare_exchange(REFUSED, WAITING, AcqRel, Acquire);
            link.epoch.store(self.epoch, Release);
            link.request.store(self.owner, Release);
        }
        let Some(link) = &self.link else {
            return Ok(false);
        };
        match link.chat.load(Acquire) {
            READY => Ok(link.valid(self.epoch)),
            REFUSED if !self.live => Err("The Xbox did not accept voice chat.".into()),
            _ => Ok(false),
        }
    }
    pub fn push(&mut self, samples: &[f32]) -> bool {
        self.link.as_ref().is_some_and(|link| {
            link.valid(self.epoch) && self.pending.push(link, self.epoch, samples)
        })
    }
    pub fn drained(&self) -> Result<bool, String> {
        let Some(link) = self.link.as_ref().filter(|x| x.valid(self.epoch)) else {
            return Err("The Xbox voice route closed.".into());
        };
        if self.epoch == link.failed_epoch.load(Acquire) {
            return Err("Xbox voice packet missed its deadline.".into());
        }
        Ok(link.completed.load(Acquire) >= self.pending.last)
    }
    pub fn clear(&mut self) {
        self.pending.buf.clear();
        self.pending.last = 0;
        self.epoch = tap::generation();
        if let Some(link) = &self.link {
            if link.request.load(Acquire) == self.owner {
                link.epoch.store(self.epoch, Release);
            }
        }
    }
}
impl Drop for Xbox {
    fn drop(&mut self) {
        if let Some(link) = &self.link {
            let _ = link.epoch.compare_exchange(self.epoch, 0, AcqRel, Acquire);
            let _ = link
                .request
                .compare_exchange(self.owner, 0, AcqRel, Acquire);
        }
        let _ = OWNER.compare_exchange(self.owner, 0, AcqRel, Acquire);
    }
}

#[repr(C)]
pub struct MediaAudioStatus {
    request: u64,
    queued: u64,
    rejected: u64,
    dropped: u64,
}

/// # Safety
/// The caller owns the media handle under RustMediaPeer's lifetime lock and
/// must provide a writable status record for the duration of this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_audio_route_v1(
    handle: *mut c_void,
    generation: u64,
    mode: u32,
    status: *mut MediaAudioStatus,
    size: usize,
) -> i32 {
    ffi_guard(|| {
        if handle.is_null() || status.is_null() || size != size_of::<MediaAudioStatus>() {
            return Err((AR_ERR_INVALID_ARG, "Invalid audio route record.".into()));
        }
        let link = &unsafe { &*handle.cast::<MediaSession>() }.audio;
        if link.generation != generation {
            return Err((AR_ERR_STATE, "Stale media generation.".into()));
        }
        match mode {
            0 => {}
            1 => link.bind()?,
            2 => link.detach(),
            _ => return Err((AR_ERR_INVALID_ARG, "Invalid audio route action.".into())),
        }
        unsafe {
            status.write(MediaAudioStatus {
                request: link.request.load(Acquire),
                queued: link.queued.load(Relaxed),
                rejected: link.rejected.load(Relaxed),
                dropped: link.dropped.load(Relaxed),
            })
        };
        Ok(())
    })
}

#[cfg(test)]
mod parity;

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bounded_queues_apply_backpressure_without_reordering() {
        let queue = Queue::<u32, 2>::default();
        assert!(queue.push(10));
        assert!(queue.push(11));
        assert!(!queue.push(12));
        assert_eq!(queue.pop(), Some(10));
        assert_eq!(queue.pop(), Some(11));
        assert_eq!(queue.pop(), None);
    }

    #[test]
    fn queued_voice_preempts_coarse_network_waits_without_an_idle_timer() {
        let link = Link::new(17, Arc::new(AtomicBool::new(false)));
        link.allow(true);
        let step = capture::duration(FRAME, super::super::SAMPLE_RATE);
        let coarse = qpc_frequency() / 64;
        let start = qpc_frequency();
        let mut sent = 0;
        // The loopback fixture submits two 20 ms packets every 40 ms. Two
        // coarse ~15.6 ms wakes would miss the second packet's RTP deadline.
        for batch in 0..75 {
            let now = start + batch * 2 * step;
            assert_eq!(link.send_deadline(), None);
            for part in 1..=2 {
                let stamp = Stamp { epoch: 0, id: (batch * 2 + part) as u64, end: now };
                assert!(link.queue_packet(Opus::empty(stamp)));
            }
            let mut send = |_: &[u8]| {
                sent += 1;
                true
            };
            assert!(link.transmit_at(now, &mut send));
            assert!(!link.transmit_at(now + coarse, &mut send));
            let deadline = link
                .send_deadline()
                .expect("queued packet must arm a deadline");
            // Preserve the existing two millisecond catch-up bound. The first
            // packet of each batch was queued at now, just after its due time.
            assert_eq!(deadline, now + step - step / 10);
            assert!(deadline < now + 2 * coarse);
            assert!(!link.transmit_at(deadline - 1, &mut send));
            assert!(link.transmit_at(deadline, send));
        }
        assert_eq!(sent, 150);
        assert_eq!(link.rejected.load(Relaxed), 0);
        assert_eq!(link.send_deadline(), None);
    }

    #[test]
    fn stale_voice_frames_cannot_cross_mute_or_disconnect() {
        assert_eq!(size_of::<MediaAudioStatus>(), 32);
        let stop = Arc::new(AtomicBool::new(false));
        let link = Link::new(17, stop.clone());
        link.bound.store(true, Release);
        link.epoch.store(1, Release);
        link.allow(true);
        let mut pending = Pending::new();
        assert!(pending.push(&link, 1, &[0.25; 480]));
        assert!(link.pcm.pop().is_none());
        assert!(pending.push(&link, 1, &[0.25; 480]));
        let stamp = link.pcm.pop().unwrap().stamp;
        assert!(link.queue_packet(Opus::empty(stamp)));
        link.epoch.store(2, Release);
        assert!(!link.transmit(|_| panic!("stale packet sent")));
        assert_eq!(link.rejected.load(Relaxed), 1);
        assert_eq!(link.failed_epoch.load(Relaxed), 0);
        assert!(!link.valid(1));
        assert!(link.valid(2));
        stop.store(true, Release);
        assert!(!link.valid(2));
    }

    #[test]
    fn xbox_route_recovery_discards_partial_input_and_previous_delivery_failures() {
        // Use an unregistered link, without leasing the process-wide audio route.
        let link = Link::new(23, Arc::new(AtomicBool::new(false)));
        let owner = tap::generation();
        let epoch = tap::generation();
        link.bound.store(true, Release);
        link.request.store(owner, Release);
        link.epoch.store(epoch, Release);
        let mut route = Xbox {
            owner,
            epoch,
            link: Some(link.clone()),
            pending: Pending::new(),
            live: true,
        };
        assert!(!route.ready().unwrap());
        assert!(!route.push(&[0.75; FRAME]));
        link.allow(true);
        assert!(route.ready().unwrap());
        assert!(link.managed(&[1.0; FRAME]).is_err());
        assert!(route.push(&[0.25; FRAME + 31]));
        let mut stale = link.pcm.pop().unwrap().stamp;
        stale.end = qpc_now() - qpc_frequency();
        assert!(link.queue_packet(Opus::empty(stale)));
        assert!(!link.transmit(|_| panic!("expired frame delivered")));
        assert!(route.drained().is_err());
        assert_eq!(link.failed_epoch.load(Acquire), epoch);

        link.allow(false);
        assert!(!route.ready().unwrap());
        route.clear();
        assert!(!link.valid(epoch));
        assert_ne!(route.epoch, epoch);
        link.allow(true);
        assert!(route.ready().unwrap());
        assert!(route.drained().unwrap());
        assert!(route.push(&[-0.5; FRAME - 31]));
        assert!(link.pcm.pop().is_none());
        assert!(route.push(&[-0.5; 31]));
        let fresh = link.pcm.pop().unwrap();
        assert_eq!(fresh.stamp.epoch, route.epoch);
        assert!(fresh.pcm.iter().all(|&v| v == -0.5));
        assert!(!route.drained().unwrap());
        link.completed.store(fresh.stamp.id, Release);
        assert!(route.drained().unwrap());
        drop(route);
        assert_eq!(link.request.load(Acquire), 0);
        assert_eq!(link.epoch.load(Acquire), 0);
    }

    #[test]
    fn finite_playback_cannot_continue_on_a_replaced_link() {
        let link = Link::new(24, Arc::new(AtomicBool::new(false)));
        let mut route = Xbox {
            owner: tap::generation(),
            epoch: tap::generation(),
            link: Some(link.clone()),
            pending: Pending::new(),
            live: false,
        };
        link.bound.store(true, Release);
        link.request.store(route.owner, Release);
        link.epoch.store(route.epoch, Release);
        link.allow(true);
        assert!(route.ready().unwrap());
        assert!(route.push(&[1.0; FRAME / 2]));
        link.invalidate();
        assert!(route.ready().is_err());
        assert!(!route.push(&[1.0; FRAME / 2]));
        assert!(route.drained().is_err());
        assert!(link.pcm.pop().is_none());
    }
}
