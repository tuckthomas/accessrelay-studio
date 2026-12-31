use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    thread::{self, JoinHandle},
    time::Duration,
};

use opus_rs::{Application, OpusDecoder, OpusEncoder};
use windows::Win32::{
    Media::Audio::{
        AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,
        AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, IAudioClient, IAudioRenderClient,
        IMMDeviceEnumerator, MMDeviceEnumerator, WAVEFORMATEX, eConsole,
        eRender,
    },
    System::Com::{CLSCTX_ALL, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize},
};

const WAVE_FORMAT_IEEE_FLOAT: u16 = 3;

pub const SAMPLE_RATE: usize = 48_000;
pub const OPUS_FRAME_SAMPLES: usize = 960; // 20 ms @ 48 kHz
const MAX_QUEUED_VOICE_SAMPLES: usize = SAMPLE_RATE / 2;
const MAX_PLAYBACK_SAMPLES: usize = SAMPLE_RATE * 2 / 4; // 250 ms stereo float

pub(crate) struct WasapiOutput {
    stop: Arc<AtomicBool>,
    queue: Arc<Mutex<VecDeque<f32>>>,
    thread: Option<JoinHandle<()>>,
}

impl WasapiOutput {
    pub(crate) fn enqueue_stereo(&self, pcm:&[f32])->bool{
        if !self.thread.as_ref().is_some_and(|t|!t.is_finished())||pcm.len()%2!=0{return false;}
        let Ok(mut queue)=self.queue.lock()else{return false;};
        if queue.len()+pcm.len()>MAX_PLAYBACK_SAMPLES{return false;}
        queue.extend(pcm.iter().copied());true
    }
    pub(crate) fn start(smooth: bool) -> Self {
        let stop = Arc::new(AtomicBool::new(false));
        let queue = Arc::new(Mutex::new(VecDeque::with_capacity(SAMPLE_RATE / 2)));
        let t_stop = Arc::clone(&stop);
        let t_queue = Arc::clone(&queue);
        let thread = thread::Builder::new()
            .name("ar-wasapi-out".into())
            .spawn(move || wasapi_loop(t_stop, t_queue, smooth))
            .ok();
        Self { stop, queue, thread }
    }
}

impl Drop for WasapiOutput {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(h) = self.thread.take() {
            let _ = h.join();
        }
    }
}

fn wasapi_loop(stop: Arc<AtomicBool>, queue: Arc<Mutex<VecDeque<f32>>>, smooth: bool) {
    unsafe {
        let com_ok = CoInitializeEx(None, COINIT_MULTITHREADED).is_ok();
        let res = (|| -> windows::core::Result<()> {
            let enumerator: IMMDeviceEnumerator =
                CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
            let device = enumerator.GetDefaultAudioEndpoint(eRender, eConsole)?;
            let client: IAudioClient = device.Activate(CLSCTX_ALL, None)?;
            let fmt = WAVEFORMATEX {
                wFormatTag: WAVE_FORMAT_IEEE_FLOAT,
                nChannels: 2,
                nSamplesPerSec: SAMPLE_RATE as u32,
                nAvgBytesPerSec: (SAMPLE_RATE * 2 * 4) as u32,
                nBlockAlign: 8,
                wBitsPerSample: 32,
                cbSize: 0,
            };
            let buffer_hns = if smooth { 600_000i64 } else { 200_000i64 }; // 60 ms / 20 ms
            client.Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                buffer_hns,
                0,
                &fmt,
                None,
            )?;
            let buffer_frames = client.GetBufferSize()?;
            let render: IAudioRenderClient = client.GetService()?;
            client.Start()?;

            while !stop.load(Ordering::Acquire) {
                let padding = client.GetCurrentPadding().unwrap_or(buffer_frames);
                let avail = buffer_frames.saturating_sub(padding);
                if avail > 0
                    && let Ok(ptr) = render.GetBuffer(avail)
                {
                    let out = std::slice::from_raw_parts_mut(ptr as *mut f32, avail as usize * 2);
                    if let Ok(mut q) = queue.lock() {
                        for sample in out.iter_mut() {
                            *sample = q.pop_front().unwrap_or(0.0);
                        }
                    } else {
                        out.fill(0.0);
                    }
                    let _ = render.ReleaseBuffer(avail, 0);
                }
                thread::sleep(Duration::from_millis(2));
            }
            let _ = client.Stop();
            Ok(())
        })();
        let _ = res;
        if com_ok {
            CoUninitialize();
        }
    }
}

pub type CaptionCallback = extern "C" fn(*const i16, usize, i64);

// 48 kHz stereo -> 16 kHz mono, preserving the low-pass history across Opus packets.
// Hamming-windowed sinc, 6.96 kHz cutoff, unity DC gain. No heap or render queue access.
#[derive(Default)]
pub struct CaptionTap {
    pub callback: Option<CaptionCallback>,
    history: [f32; 24],
}

impl CaptionTap {
    fn offer(&mut self, input: &[f32]) {
        let Some(callback) = self.callback else { return; };
        const FIR: [f32; 25] = [
            -0.002122441, -0.001559507, 0.001396102, 0.007160962, 0.010436807,
            0.001805254, -0.020928406, -0.041529580, -0.029582888, 0.036539871,
            0.144966152, 0.248105276, 0.290624797, 0.248105276, 0.144966152,
            0.036539871, -0.029582888, -0.041529580, -0.020928406, 0.001805254,
            0.010436807, 0.007160962, 0.001396102, -0.001559507, -0.002122441,
        ];
        let ticks = crate::d3d12::qpc_now();
        let mut mono = [0.0; 2880 + 24];
        let mut pcm = [0i16; 960];
        let frames = input.len() / 2;
        mono[..24].copy_from_slice(&self.history);
        for (out, pair) in mono[24..].iter_mut().zip(input.chunks_exact(2)) {
            *out = (pair[0] + pair[1]) * 0.5;
        }
        self.history.copy_from_slice(&mono[frames..frames + 24]);
        for (i, s) in pcm[..frames / 3].iter_mut().enumerate() {
            let filtered: f32 = mono[3 * i..].iter().zip(FIR).map(|(v, tap)| v * tap).sum();
            *s = (filtered * 32768.0).round() as i16;
        }
        callback(pcm.as_ptr(), frames / 3, ticks);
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
        let decoder = OpusDecoder::new(SAMPLE_RATE as i32, 2)
            .map_err(|e| format!("OpusDecoder::new failed: {e}"))?;
        let encoder = OpusEncoder::new(SAMPLE_RATE as i32, 1, Application::Voip)
            .map_err(|e| format!("OpusEncoder::new failed: {e}"))?;
        let wasapi = enable_playback.then(|| WasapiOutput::start(smooth_buffer));
        Ok(Self {
            captions: CaptionTap::default(),
            decoder,
            encoder,
            decode_scratch: vec![0.0f32; 2880 * 2],
            encode_scratch: [0.0f32; OPUS_FRAME_SAMPLES],
            voice_pcm: VecDeque::new(),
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
    }

    pub fn decode_opus(&mut self, payload: &[u8]) -> usize {
        self.inbound_opus_packets += 1;
        let Ok(frames) = self.decoder.decode(payload, 2880, &mut self.decode_scratch) else {
            return 0;
        };
        self.decoded_pcm_frames += frames as u64;
        self.captions.offer(&self.decode_scratch[..frames * 2]);
        if let Some(out) = &self.wasapi {
            let gain = if self.muted { 0.0 } else { self.volume_percent as f32 / 100.0 };
            let samples = frames * 2;
            if let Ok(mut q) = out.queue.lock() {
                while q.len() + samples > MAX_PLAYBACK_SAMPLES {
                    q.pop_front();
                }
                for &s in &self.decode_scratch[..samples] {
                    q.push_back((s * gain).clamp(-1.0, 1.0));
                }
            }
        }
        frames
    }

    pub fn push_voice_pcm(&mut self, samples: &[f32]) -> usize {
        self.voice_enabled = true;
        let room = MAX_QUEUED_VOICE_SAMPLES.saturating_sub(self.voice_pcm.len());
        let take = samples.len().min(room);
        for &s in &samples[..take] {
            self.voice_pcm.push_back(s.clamp(-1.0, 1.0));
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
            if let Ok(n) = self.encoder.encode(&self.encode_scratch, OPUS_FRAME_SAMPLES, &mut out_buf) {
                packets.push(out_buf[..n].to_vec());
            }
        }
        packets
    }
}
