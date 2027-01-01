//! Decoder and export lanes have distinct budgets. Neither can block the network owner.
use crate::{
    abi::{AR_ERR_STATE, ArMediaTelemetry, ArSessionCallbacks, export_frame},
    clock::{Correlation, FrameTiming, History, SourceClock},
    d3d12::{D3D12Presenter, qpc_frequency, qpc_now},
    decode::H264Decoder,
    session::FrameSlot,
};
use access_relay_transport::rtp::AccessUnit;
use std::{
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering::*},
        mpsc::{self, SyncSender},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

const MAX_AU: usize = 8 << 20;
const EXPORT_BUDGET: u64 = 32 << 20;
const EXPORT_AGE: Duration = Duration::from_millis(500);

pub(crate) struct NativePicture {
    pub surface: crate::d3d12::publication::Publication,
    pub timing: FrameTiming,
    pub tier: u32,
}
type Reader = crate::vision::frame::Latest<NativePicture>;
impl State {
    pub fn subscribe(&self) -> Option<Arc<Reader>> {
        let mut slot = self.native.lock().ok()?;
        if self.ended.load(Acquire) || slot.upgrade().is_some_and(|r| !r.closed()) {
            return None;
        }
        let reader = Reader::new()?;
        *slot = Arc::downgrade(&reader);
        Some(reader)
    }
    fn end(&self) {
        self.ended.store(true, Release);
        if let Ok(slot) = self.native.lock()
            && let Some(r) = slot.upgrade()
        {
            r.close();
        }
    }
}

#[derive(Default)]
pub struct State {
    native: Mutex<std::sync::Weak<Reader>>,
    pub(crate) ended: AtomicBool,
    pub(crate) recordings: crate::recording::Taps,
    pub history: Mutex<History>,
    pub measurements: crate::stream::Feed,
    pub last_request: AtomicI64,
    pub recording: AtomicU64,
    pub recording_lost: AtomicU64,
    pub decode_lost: AtomicU64,
    pub stale_observations: AtomicU64,
    pub request_idr: AtomicBool,
    queued_bytes: AtomicU64,
    failed: AtomicBool,
}

pub(crate) struct Picture {
    pub au: AccessUnit,
    pub timing: FrameTiming,
}

struct Export {
    picture: Arc<Picture>,
    owner: Arc<State>,
    recording: u64,
    serial: u64,
}

impl Drop for Export {
    fn drop(&mut self) {
        self.owner
            .queued_bytes
            .fetch_sub(self.picture.au.annex_b.len() as u64, Relaxed);
    }
}

pub(crate) struct Workers {
    pub stopping: Arc<AtomicBool>,
    pub telemetry: Arc<Mutex<ArMediaTelemetry>>,
    pub sequence: Arc<Mutex<String>>,
    pub presenter: Arc<Mutex<Option<D3D12Presenter>>>,
    pub frames: FrameSlot,
    pub state: Arc<State>,
    pub callbacks: ArSessionCallbacks,
    pub generation: u64,
    pub mode: u32,
    pub present_video: bool,
    pub width: u32,
    pub height: u32,
}

pub(crate) struct Pipeline {
    ctx: Arc<Workers>,
    clock: SourceClock,
    meter: crate::stream::Meter,
    decode: Option<SyncSender<(Arc<Picture>, bool)>>,
    export: Option<SyncSender<Export>>,
    workers: Vec<JoinHandle<()>>,
    resync: bool,
    serial: u64,
}

impl Pipeline {
    pub fn start(ctx: Workers) -> Result<Self, (i32, String)> {
        let ctx = Arc::new(ctx);
        let mut pipe = Self {
            ctx: ctx.clone(),
            clock: SourceClock::new(),
            meter: Default::default(),
            decode: None,
            export: None,
            workers: Vec::with_capacity(2),
            resync: false,
            serial: 0,
        };
        let (tx, rx) = mpsc::sync_channel(4);
        let worker = ctx.clone();
        pipe.workers.push(
            thread::Builder::new()
                .name("ar-video-decode".into())
                .spawn(move || decode(worker, rx))
                .map_err(|e| (AR_ERR_STATE, format!("Cannot start video decoder: {e}")))?,
        );
        pipe.decode = Some(tx);
        if ctx.callbacks.on_compressed_video.is_some() {
            let (tx, rx) = mpsc::sync_channel(32);
            pipe.workers.push(
                thread::Builder::new()
                    .name("ar-video-export".into())
                    .spawn(move || export(ctx, rx))
                    .map_err(|e| (AR_ERR_STATE, format!("Cannot start recording worker: {e}")))?,
            );
            pipe.export = Some(tx);
        }
        Ok(pipe)
    }

    pub fn measure(&mut self, t: &ArMediaTelemetry, (handed, elapsed): (u64, u64)) {
        let now = qpc_now();
        let hz = t.qpc_frequency;
        if hz <= 0 || !self.meter.due(now, hz) {
            return;
        }
        let mut frames = [FrameTiming::default(); 240];
        let Ok(history) = self.ctx.state.history.try_lock() else {
            return;
        };
        let count = history.read(0, &mut frames);
        drop(history);
        // None is a reset marker on a decoder epoch change. Reserve the slot
        // before advancing the meter so a busy reader cannot lose that reset.
        if let Ok(mut last) = self.ctx.state.measurements.try_lock() {
            *last = self
                .meter
                .sample(now, hz, &frames[..count], t, handed, elapsed);
        }
    }

    pub fn failed(&self) -> bool {
        self.ctx.state.failed.load(Acquire) || self.workers.iter().any(JoinHandle::is_finished)
    }

    pub fn needs_keyframe(&self) -> bool {
        self.ctx.state.request_idr.swap(false, AcqRel)
    }

    pub fn offer(&mut self, au: AccessUnit) {
        let state = &self.ctx.state;
        self.serial = self.serial.wrapping_add(1);
        let len = au.annex_b.len() as u64;
        let recording = state.recording.load(Acquire);
        if len == 0 || len > MAX_AU as u64 {
            self.resync = true;
            state.decode_lost.fetch_add(1, Relaxed);
            if recording != 0 {
                state.recording_lost.fetch_add(1, Relaxed);
            }
            state.request_idr.store(true, Release);
            return;
        }
        let timing = self.clock.sample(&au);
        let picture = Arc::new(Picture { au, timing });
        state.recordings.packet(&picture, self.serial);
        if let Some(tx) = &self.export
            && recording != 0
        {
            let reserved = state
                .queued_bytes
                .fetch_update(AcqRel, Acquire, |n| {
                    (n + len <= EXPORT_BUDGET).then_some(n + len)
                })
                .is_ok();
            if !reserved
                || tx
                    .try_send(Export {
                        picture: picture.clone(),
                        recording,
                        serial: self.serial,
                        owner: state.clone(),
                    })
                    .is_err()
            {
                state.recording_lost.fetch_add(1, Relaxed);
                state.request_idr.store(true, Release);
            }
        }
        if self.resync && !picture.au.idr {
            state.decode_lost.fetch_add(1, Relaxed);
            return;
        }
        if self
            .decode
            .as_ref()
            .unwrap()
            .try_send((picture, self.resync))
            .is_err()
        {
            self.resync = true;
            state.decode_lost.fetch_add(1, Relaxed);
            state.request_idr.store(true, Release);
        } else {
            self.resync = false;
        }
    }
}

impl Drop for Pipeline {
    fn drop(&mut self) {
        self.ctx.state.end();
        self.decode.take();
        self.export.take();
        for worker in self.workers.drain(..) {
            let _ = worker.join();
        }
    }
}

fn export(ctx: Arc<Workers>, rx: mpsc::Receiver<Export>) {
    let Some(callback) = ctx.callbacks.on_compressed_video else {
        return;
    };
    let (mut recording, mut previous) = (0, 0u64);
    let mut wait_idr = true;
    for entry in rx {
        if ctx.stopping.load(Acquire) {
            break;
        }
        if ctx.state.recording.load(Acquire) != entry.recording {
            continue;
        }
        let pic = &entry.picture;
        if recording != entry.recording
            || previous.wrapping_add(1) != entry.serial
            || pic.au.discontinuity
        {
            wait_idr = true;
            recording = entry.recording;
        }
        previous = entry.serial;
        if pic.au.completed.elapsed() > EXPORT_AGE {
            wait_idr = true;
            ctx.state.recording_lost.fetch_add(1, Relaxed);
            ctx.state.request_idr.store(true, Release);
            continue;
        }
        if wait_idr && !pic.au.idr {
            continue;
        }
        let flags = u32::from(pic.au.idr) | (u32::from(wait_idr) << 1);
        wait_idr = false;
        callback(
            ctx.callbacks.ctx,
            ctx.generation,
            recording,
            pic.timing.pts_ns,
            pic.timing.exit_qpc,
            flags,
            pic.au.annex_b.as_ptr(),
            pic.au.annex_b.len(),
        );
    }
}

fn decode(ctx: Arc<Workers>, rx: mpsc::Receiver<(Arc<Picture>, bool)>) {
    let state = &ctx.state;
    let mut decoder: Option<H264Decoder> = None;
    let mut correlation = Correlation::new();
    let mut presentation = crate::clock::Presentations::default();
    let mut recover = false;
    let mut mode = ctx.mode;
    let mut epoch = 0;
    let mut consecutive_failures = 0;
    let mut last_output = 0;
    let mut corrupt = 0;
    for (pic, hole) in rx {
        if ctx.stopping.load(Acquire) {
            break;
        }
        let changed = epoch != pic.timing.epoch;
        epoch = pic.timing.epoch;
        if hole || changed || pic.au.discontinuity {
            recover = true;
            if let Ok(mut slot) = ctx.frames.0.lock() {
                *slot = None;
            }
        }
        if pic.au.completed.elapsed() > Duration::from_millis(125) || (recover && !pic.au.idr) {
            state.decode_lost.fetch_add(1, Relaxed);
            if !recover || pic.au.idr {
                state.request_idr.store(true, Release);
            }
            recover = true;
            continue;
        }
        if decoder.is_none() {
            decoder = H264Decoder::new_with_mode(mode, ctx.width, ctx.height).ok();
            corrupt = 0;
        }
        let Some(dec) = decoder.as_mut() else {
            if mode == 2 {
                state.failed.store(true, Release);
                break;
            }
            mode = 2;
            state.request_idr.store(true, Release);
            state.decode_lost.fetch_add(1, Relaxed);
            recover = true;
            continue;
        };
        let started = Instant::now();
        correlation.submit(pic.timing, recover);
        let frames = dec.decode_au_ns(
            &pic.au.annex_b,
            pic.timing.pts_ns,
            pic.au.idr,
            recover,
            qpc_now(),
        );
        let elapsed = started.elapsed().as_micros() as u64;
        let decoded = qpc_now();
        if let Ok(mut seq) = ctx.sequence.try_lock()
            && *seq != dec.sps_description
        {
            seq.clone_from(&dec.sps_description);
        }
        state
            .decode_lost
            .fetch_add(dec.dropped_corrupt.saturating_sub(corrupt), Relaxed);
        corrupt = dec.dropped_corrupt;
        if let Ok(mut t) = ctx.telemetry.lock() {
            t.video_access_units += 1;
            t.last_decode_us = elapsed;
            t.decode_tier = dec.tier as u32;
            t.sps_patched = u8::from(dec.sps_patched);
        }
        let Ok(frames) = frames else {
            state.decode_lost.fetch_add(1, Relaxed);
            consecutive_failures += 1;
            if consecutive_failures >= 3 {
                state.failed.store(true, Release);
                break;
            }
            state.request_idr.store(true, Release);
            decoder = None;
            mode = (mode + 1).min(2);
            recover = true;
            continue;
        };
        recover = false;
        for frame in frames {
            if ctx.stopping.load(Acquire) {
                return;
            }
            let Ok(mut guard) = ctx.presenter.lock() else {
                state.failed.store(true, Release);
                return;
            };
            let Some(presenter) = guard.as_mut() else {
                state.failed.store(true, Release);
                return;
            };
            let Ok(mut surface) = export_frame(dec, presenter, frame) else {
                state.decode_lost.fetch_add(1, Relaxed);
                state.failed.store(true, Release);
                return;
            };
            last_output = decoded.max(last_output + 1);
            surface.decoded_qpc = last_output;
            let mut timing = correlation.complete(surface.pts_ns, last_output);
            if ctx.present_video {
                if presenter.present_nv12(&surface).is_err() {
                    state.failed.store(true, Release);
                    return;
                }
                timing.submitted_qpc = qpc_now();
                presentation.observe(
                    &mut timing,
                    (surface.width, surface.height),
                    presenter.submission_count(),
                    presenter.frame_statistics_qpc(),
                    qpc_frequency(),
                );
            }
            // A second observer (diagnostic reference or managed preview) takes its own ticket.
            // Never transition a single resource concurrently on two queues.
            let reader = state
                .native
                .try_lock()
                .ok()
                .and_then(|s| s.upgrade())
                .filter(|s| !s.closed());
            let native = if reader.is_some() {
                match presenter.publish(&surface) {
                    Ok(p) => p,
                    Err(_) => {
                        state.failed.store(true, Release);
                        return;
                    }
                }
            } else {
                None
            };
            let wanted = state.last_request.load(Acquire);
            let observe = wanted > 0 && last_output.saturating_sub(wanted) <= qpc_frequency() / 4;
            let observation = if observe {
                match presenter.publish(&surface) {
                    Ok(item) => item,
                    Err(_) => {
                        state.failed.store(true, Release);
                        return;
                    }
                }
            } else {
                None
            };
            if (ctx.present_video || observation.is_some() || native.is_some())
                && presenter.finish_picture(dec, &surface).is_err()
            {
                state.failed.store(true, Release);
                return;
            }
            drop(guard);
            consecutive_failures = 0;
            if let Ok(mut t) = ctx.telemetry.lock() {
                t.width = surface.width;
                t.height = surface.height;
                t.decoded_frames = t.decoded_frames.wrapping_add(1);
                if ctx.present_video {
                    t.rendered_frames += 1;
                }
            }
            if let Ok(mut history) = state.history.lock() {
                history.push(timing);
            }
            if let Some(reader) = reader {
                if let Some(surface) = native {
                    reader.offer(NativePicture {
                        surface,
                        timing,
                        tier: dec.tier as u32,
                    });
                } else {
                    state.stale_observations.fetch_add(1, Relaxed);
                }
            }
            if let Some(picture) = observation
                && let Ok(mut slot) = ctx.frames.0.lock()
            {
                if slot.replace((picture, dec.tier as u32)).is_some() {
                    state.stale_observations.fetch_add(1, Relaxed);
                }
                ctx.frames.1.notify_one();
            } else if observe {
                state.stale_observations.fetch_add(1, Relaxed);
            }
        }
    }
}

pub fn fresh(frame: &crate::d3d12::ExportedD3D12Frame) -> bool {
    let age = qpc_now().saturating_sub(frame.decoded_qpc);
    age >= 0 && age <= qpc_frequency() / 8
}
