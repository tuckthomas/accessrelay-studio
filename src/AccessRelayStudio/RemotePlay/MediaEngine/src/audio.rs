use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicI32, AtomicI64, Ordering},
    },
    thread::{self, JoinHandle},
    time::Duration,
};

use opus_rs::{Application, OpusDecoder, OpusEncoder};
pub(crate) mod capture;
mod dsp;
mod effects;
mod ffi;
mod live;
pub(crate) mod media;
mod pitch;
pub(crate) mod playback;
mod switch;
pub(crate) mod tap;
#[cfg(test)]
mod verification;
mod virtual_mic;

pub const SAMPLE_RATE: usize = 48_000;
pub const OPUS_FRAME_SAMPLES: usize = 960; // 20 ms @ 48 kHz
const MAX_QUEUED_VOICE_SAMPLES: usize = SAMPLE_RATE / 2;
const MAX_PLAYBACK_SAMPLES: usize = SAMPLE_RATE * 2 / 4; // 250 ms stereo float

struct Volume {
    percent: AtomicI32,
    muted: AtomicBool,
    boundary: AtomicI64,
}
impl Default for Volume {
    fn default() -> Self {
        Self {
            percent: 100.into(),
            muted: false.into(),
            boundary: 0.into(),
        }
    }
}
impl Volume {
    fn set(&self, percent: i32, muted: bool) {
        self.percent.store(percent.clamp(0, 100), Ordering::Release);
        if self.muted.swap(muted, Ordering::AcqRel) != muted {
            self.boundary
                .store(crate::d3d12::qpc_now(), Ordering::Release);
        }
    }
}

pub(crate) struct WasapiOutput {
    volume: Arc<Volume>,
    stop: Arc<AtomicBool>,
    queue: Arc<Mutex<VecDeque<f32>>>,
    thread: Option<JoinHandle<()>>,
}

impl WasapiOutput {
    pub(crate) fn enqueue_stereo(&self, pcm: &[f32]) -> bool {
        if !self.thread.as_ref().is_some_and(|t| !t.is_finished()) || pcm.len() % 2 != 0 {
            return false;
        }
        let Ok(mut queue) = self.queue.lock() else {
            return false;
        };
        if queue.len() + pcm.len() > MAX_PLAYBACK_SAMPLES {
            return false;
        }
        queue.extend(pcm.iter().copied());
        true
    }
    pub(crate) fn start(smooth: bool) -> Self {
        Self::with_volume(smooth, Arc::default())
    }
    fn with_volume(smooth: bool, volume: Arc<Volume>) -> Self {
        let level = volume.clone();
        let stop = Arc::new(AtomicBool::new(false));
        let queue = Arc::new(Mutex::new(VecDeque::with_capacity(SAMPLE_RATE / 2)));
        let t_stop = Arc::clone(&stop);
        let t_queue = Arc::clone(&queue);
        let thread = thread::Builder::new()
            .name("ar-wasapi-out".into())
            .spawn(move || wasapi_loop(t_stop, t_queue, smooth, level))
            .ok();
        Self {
            volume,
            stop,
            queue,
            thread,
        }
    }
}

impl Drop for WasapiOutput {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(h) = self.thread.take() {
            h.thread().unpark();
            let _ = h.join();
        }
    }
}

fn wasapi_loop(
    stop: Arc<AtomicBool>,
    queue: Arc<Mutex<VecDeque<f32>>>,
    smooth: bool,
    level: Arc<Volume>,
) {
    let Some(_mta) = crate::platform::Apartment::mta() else {
        return;
    };
    // Re-open only on the endpoint worker. A device switch may invalidate
    // the default device without closing the game or the feedback stream.
    while !stop.load(Ordering::Acquire) {
        if let Ok(mut output) = capture::Output::new("", 2, if smooth { 60 } else { 20 }) {
            let mut previous = level.boundary.load(Ordering::Acquire);
            while !stop.load(Ordering::Acquire) {
                let boundary = level.boundary.load(Ordering::Acquire);
                if boundary != previous {
                    previous = boundary;
                    if let Ok(mut q) = queue.lock() {
                        q.clear();
                    }
                    if output.clear().is_err() {
                        break;
                    }
                }
                let gain = if level.muted.load(Ordering::Acquire) {
                    0.
                } else {
                    level.percent.load(Ordering::Acquire) as f32 / 100.
                };
                if output
                    .write(usize::MAX, |out| {
                        if let Ok(mut q) = queue.lock() {
                            for sample in out.iter_mut().take(q.len()) {
                                *sample =
                                    capture::sanitize(q.pop_front().unwrap_or_default() * gain);
                            }
                        }
                    })
                    .is_err()
                {
                    break;
                }
                thread::park_timeout(Duration::from_millis(2));
            }
        }
        if let Ok(mut q) = queue.lock() {
            q.clear();
        }
        if !stop.load(Ordering::Acquire) {
            thread::park_timeout(Duration::from_millis(500));
        }
    }
}

pub type CaptionCallback = extern "C" fn(*const i16, usize, i64);

#[derive(Default)]
pub struct CaptionTap {
    pub callback: Option<CaptionCallback>,
    history: capture::Decimator,
    stream: u64,
    subscription: u64,
    end: i64,
}

impl CaptionTap {
    fn offer(&mut self, input: &[f32], stream: u64, end: i64) {
        let feed = if stream == 0 { None } else { tap::xbox() };
        let subscription = feed.as_ref().map_or(0, tap::XboxFeed::id);
        if self.callback.is_none() && feed.is_none() {
            self.stream = 0;
            self.end = 0;
            return;
        }
        if self.stream != stream
            || self.subscription != subscription
            || self.end == 0
            || end - self.end > crate::d3d12::qpc_frequency() / 2
        {
            self.history = Default::default();
            self.end = 0;
            self.stream = stream;
            self.subscription = subscription;
        }
        let frames = input.len() / 2;
        let mut mono = [0.; capture::BATCH];
        for (out, pair) in mono.iter_mut().zip(input.chunks_exact(2)) {
            *out = (pair[0] + pair[1]) * 0.5;
        }
        let mut pcm = [0i16; 960];
        let n = self.history.convert(&mono[..frames], &mut pcm);
        self.end = end.max(self.end + capture::duration(n, 16_000));
        if let Some(feed) = feed {
            feed.incoming(stream, self.end, &pcm[..n]);
        }
        if let Some(callback) = self.callback {
            callback(pcm.as_ptr(), n, self.end);
        }
    }
}

/// Real pure-Rust Opus encoder/decoder (`opus-rs`) paired with optional WASAPI output.
pub struct AudioEngine {
    pub captions: CaptionTap,
    decoder: OpusDecoder,
    encoder: OpusEncoder,
    decode_scratch: Vec<f32>,
    encode_scratch: [f32; OPUS_FRAME_SAMPLES],
    voice_pcm: VecDeque<f32>,
    wasapi: Option<WasapiOutput>,
    pub volume_percent: i32,
    pub muted: bool,
    pub voice_enabled: bool,
    pub inbound_opus_packets: u64,
    pub decoded_pcm_frames: u64,
    pub queued_voice_total: u64,
}

impl AudioEngine {
    pub fn new(enable_playback: bool, smooth_buffer: bool) -> Result<Self, String> {
        Self::with_volume(enable_playback, smooth_buffer, Arc::default())
    }
    fn with_volume(
        enable_playback: bool,
        smooth_buffer: bool,
        volume: Arc<Volume>,
    ) -> Result<Self, String> {
        let decoder = OpusDecoder::new(SAMPLE_RATE as i32, 2)
            .map_err(|e| format!("OpusDecoder::new failed: {e}"))?;
        let encoder = OpusEncoder::new(SAMPLE_RATE as i32, 1, Application::Voip)
            .map_err(|e| format!("OpusEncoder::new failed: {e}"))?;
        let wasapi = enable_playback.then(|| WasapiOutput::with_volume(smooth_buffer, volume));
        Ok(Self {
            captions: CaptionTap::default(),
            decoder,
            encoder,
            decode_scratch: vec![0.0f32; 2880 * 2],
            encode_scratch: [0.0f32; OPUS_FRAME_SAMPLES],
            voice_pcm: VecDeque::with_capacity(MAX_QUEUED_VOICE_SAMPLES),
            wasapi,
            volume_percent: 100,
            muted: false,
            voice_enabled: false,
            inbound_opus_packets: 0,
            decoded_pcm_frames: 0,
            queued_voice_total: 0,
        })
    }

    pub fn set_volume(&mut self, percent: i32, muted: bool) {
        self.volume_percent = percent.clamp(0, 100);
        self.muted = muted;
        if let Some(out) = &self.wasapi {
            out.volume.set(percent, muted);
        }
    }

    pub fn decode_opus(&mut self, payload: &[u8]) -> usize {
        self.decode_at(payload, 0, crate::d3d12::qpc_now())
    }

    fn decode_at(&mut self, payload: &[u8], stream: u64, end: i64) -> usize {
        self.inbound_opus_packets += 1;
        let Ok(frames) = self.decoder.decode(payload, 2880, &mut self.decode_scratch) else {
            return 0;
        };
        self.decoded_pcm_frames += frames as u64;
        self.captions
            .offer(&self.decode_scratch[..frames * 2], stream, end);
        if let Some(out) = &self.wasapi
            && !out.volume.muted.load(Ordering::Acquire)
            && end >= out.volume.boundary.load(Ordering::Acquire)
            && let Ok(mut q) = out.queue.lock()
        {
            let samples = frames * 2;
            let excess = (q.len() + samples).saturating_sub(MAX_PLAYBACK_SAMPLES);
            if excess != 0 {
                q.drain(..excess);
            }
            q.extend(self.decode_scratch[..samples].iter().copied());
        }
        frames
    }

    pub fn push_voice_pcm(&mut self, samples: &[f32]) -> usize {
        self.voice_enabled = true;
        let room = MAX_QUEUED_VOICE_SAMPLES.saturating_sub(self.voice_pcm.len());
        let take = samples.len().min(room);
        for &s in &samples[..take] {
            self.voice_pcm.push_back(capture::sanitize(s));
        }
        self.queued_voice_total += take as u64;
        take
    }

    pub fn encode_voice_packets(&mut self) -> Vec<Vec<u8>> {
        let mut packets = Vec::new();
        let mut out_buf = [0u8; 1500];
        while self.voice_pcm.len() >= OPUS_FRAME_SAMPLES {
            for s in &mut self.encode_scratch {
                *s = self.voice_pcm.pop_front().unwrap_or(0.0);
            }
            if let Ok(n) =
                self.encoder
                    .encode(&self.encode_scratch, OPUS_FRAME_SAMPLES, &mut out_buf)
            {
                packets.push(out_buf[..n].to_vec());
            }
        }
        packets
    }
}
