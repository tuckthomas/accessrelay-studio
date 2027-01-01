//! Shared-mode WASAPI endpoints. All COM references stay on the MTA worker
//! that created them. No callback or model owns a borrowed WASAPI buffer.
use super::SAMPLE_RATE;
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    platform::wide,
};
use windows::{
    Win32::{
        Media::Audio::{
            AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,
            AUDCLNT_STREAMFLAGS_LOOPBACK, AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
            IAudioCaptureClient, IAudioClient, IAudioRenderClient, IMMDeviceEnumerator,
            IMMEndpoint, MMDeviceEnumerator, WAVEFORMATEX, eCapture, eConsole, eMultimedia,
            eRender,
        },
        System::Com::{CLSCTX_ALL, CoCreateInstance},
    },
    core::{Interface, PCWSTR},
};

pub(super) const BATCH: usize = 2880;
const SILENT: u32 = 2;
const DISCONTINUITY: u32 = 1;
const BAD_CLOCK: u32 = 4;

pub(super) fn duration(samples: usize, rate: usize) -> i64 {
    ((samples as i128 * i128::from(qpc_frequency()) + rate as i128 / 2) / rate as i128) as i64
}

pub(super) fn sanitize(value: f32) -> f32 {
    if value.is_finite() {
        value.clamp(-1., 1.)
    } else {
        0.
    }
}

pub(super) fn audio_error(e: windows::core::Error) -> String {
    match e.code().0 as u32 {
        0x80070005 => "Windows denied microphone access. Check microphone privacy settings.".into(),
        0x88890004 => {
            "The selected audio device disconnected. Refresh the audio device list.".into()
        }
        0x8889000a => "This audio device is in exclusive use. Choose another device.".into(),
        n => format!("Windows audio endpoint failed (0x{n:08X})."),
    }
}
fn open(
    device: &str,
    capture: bool,
    loopback: bool,
    channels: u16,
    ms: i64,
) -> Result<IAudioClient, String> {
    if device.contains('\0') || device.len() > 4096 || device.is_empty() && capture && !loopback {
        return Err("Choose an audio endpoint.".into());
    }
    let flow = if capture && !loopback {
        eCapture
    } else {
        eRender
    };
    unsafe {
        let list: IMMDeviceEnumerator =
            CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).map_err(audio_error)?;
        let ep = if device.is_empty() {
            list.GetDefaultAudioEndpoint(
                flow,
                if channels == 1 && !capture {
                    eMultimedia
                } else {
                    eConsole
                },
            )
        } else {
            let id = wide(device);
            list.GetDevice(PCWSTR(id.as_ptr()))
        }
        .map_err(audio_error)?;
        let endpoint: IMMEndpoint = ep.cast().map_err(audio_error)?;
        if endpoint.GetDataFlow().map_err(audio_error)? != flow {
            return Err("The audio endpoint has the wrong direction.".into());
        }
        let client: IAudioClient = ep.Activate(CLSCTX_ALL, None).map_err(audio_error)?;
        let align = channels * 4;
        let fmt = WAVEFORMATEX {
            wFormatTag: 3,
            nChannels: channels,
            nSamplesPerSec: SAMPLE_RATE as u32,
            nAvgBytesPerSec: SAMPLE_RATE as u32 * u32::from(align),
            nBlockAlign: align,
            wBitsPerSample: 32,
            cbSize: 0,
        };
        let flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
            | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY
            | if loopback {
                AUDCLNT_STREAMFLAGS_LOOPBACK
            } else {
                0
            };
        client
            .Initialize(AUDCLNT_SHAREMODE_SHARED, flags, ms * 10_000, 0, &fmt, None)
            .map_err(audio_error)?;
        Ok(client)
    }
}

/// 48 kHz mono to 16 kHz clean speech. Preserve FIR phase across arbitrary
/// packet boundaries. The coefficients match the original console audio tap.
#[derive(Default)]
pub(super) struct Decimator {
    history: [f32; 25],
    cursor: usize,
    phase: u8,
}
impl Decimator {
    pub fn convert(&mut self, input: &[f32], result: &mut [i16; 960]) -> usize {
        const FIR: [f32; 25] = [
            -0.002122441,
            -0.001559507,
            0.001396102,
            0.007160962,
            0.010436807,
            0.001805254,
            -0.020928406,
            -0.041529580,
            -0.029582888,
            0.036539871,
            0.144966152,
            0.248105276,
            0.290624797,
            0.248105276,
            0.144966152,
            0.036539871,
            -0.029582888,
            -0.041529580,
            -0.020928406,
            0.001805254,
            0.010436807,
            0.007160962,
            0.001396102,
            -0.001559507,
            -0.002122441,
        ];
        debug_assert!(input.len() <= BATCH);
        let mut n = 0;
        for &x in input {
            self.history[self.cursor] = sanitize(x);
            self.cursor = (self.cursor + 1) % 25;
            if self.phase == 0 {
                let (old, new) = self.history.split_at(self.cursor);
                let v: f32 = new.iter().chain(old).zip(FIR).map(|(s, w)| s * w).sum();
                result[n] = (v * 32768.).round() as i16;
                n += 1;
            }
            self.phase = (self.phase + 1) % 3;
        }
        n
    }
}

pub(crate) struct Capture {
    input: IAudioCaptureClient,
    client: IAudioClient,
    channels: usize,
    raw: Vec<f32>,
    decimator: Decimator,
    last_end: i64,
    discontinuities: u64,
    started: i64,
}
impl Capture {
    pub(crate) fn mic16(device: &str) -> Result<Self, String> {
        Self::start(device, false)
    }
    pub(super) fn mic48(device: &str) -> Result<Self, String> {
        Self::start(device, false)
    }
    pub(super) fn loopback(device: &str) -> Result<Self, String> {
        Self::start(device, true)
    }
    fn start(device: &str, loopback: bool) -> Result<Self, String> {
        let channels = if loopback { 2 } else { 1 };
        let client = open(device, true, loopback, channels, 20)?;
        let input: IAudioCaptureClient = unsafe { client.GetService() }.map_err(audio_error)?;
        let capacity = unsafe { client.GetBufferSize() }.map_err(audio_error)? as usize;
        if !(1..=SAMPLE_RATE).contains(&capacity) {
            return Err("Unsupported capture buffer length.".into());
        }
        let raw = vec![0.; capacity];
        let started = qpc_now();
        unsafe { client.Start() }.map_err(audio_error)?;
        Ok(Self {
            input,
            client,
            channels: channels as usize,
            raw,
            decimator: Default::default(),
            last_end: 0,
            discontinuities: 0,
            started,
        })
    }
    pub(crate) fn discontinuities(&self) -> u64 {
        self.discontinuities
    }
    /// Copy then release before handing a packet to processing. The device
    /// reports its QPC *start* in 100-ns units, while consumers expect end ticks.
    fn packet(&mut self) -> Result<Option<(usize, i64)>, String> {
        if unsafe { self.input.GetNextPacketSize() }.map_err(audio_error)? == 0 {
            return Ok(None);
        }
        let (mut data, mut frames, mut flags, mut stamp) = (std::ptr::null_mut(), 0, 0, 0u64);
        unsafe {
            self.input
                .GetBuffer(&mut data, &mut frames, &mut flags, None, Some(&mut stamp))
        }
        .map_err(audio_error)?;
        if frames == 0 {
            return Ok(None);
        }
        let n = frames as usize;
        if n > self.raw.len()
            || flags & SILENT == 0 && (data.is_null() || !data.cast::<f32>().is_aligned())
        {
            let _ = unsafe { self.input.ReleaseBuffer(frames) };
            return Err("Invalid WASAPI capture packet.".into());
        }
        if flags & SILENT != 0 {
            self.raw[..n].fill(0.);
        } else {
            let pcm = unsafe { std::slice::from_raw_parts(data.cast::<f32>(), n * self.channels) };
            if self.channels == 1 {
                for (y, &x) in self.raw[..n].iter_mut().zip(pcm) {
                    *y = sanitize(x);
                }
            } else {
                for (y, x) in self.raw[..n].iter_mut().zip(pcm.chunks_exact(2)) {
                    *y = (sanitize(x[0]) + sanitize(x[1])) * 0.5;
                }
            }
        }
        unsafe { self.input.ReleaseBuffer(frames) }.map_err(audio_error)?;
        let now = qpc_now();
        let hz = qpc_frequency();
        let first =
            (i128::from(stamp) * i128::from(hz) / 10_000_000).clamp(0, i64::MAX as i128) as i64;
        let span = duration(n, SAMPLE_RATE);
        let mut end = if flags & BAD_CLOCK != 0 || first <= 0 || first > now {
            now
        } else {
            first.saturating_add(span).min(now)
        };
        let reset = flags & DISCONTINUITY != 0
            || self.last_end > 0 && (end - span - self.last_end).abs() > hz / 25;
        let discard = end <= self.started || now - end > hz / 5 || now <= self.last_end;
        if reset || discard {
            self.decimator = Decimator::default();
            self.discontinuities += 1;
        }
        if discard {
            return Ok(None);
        }
        end = end.max(self.last_end + 1).min(now);
        self.last_end = end;
        Ok(Some((n, end)))
    }
    /// Expose each packet's continuity before the consumer sees its samples.
    /// One drain can contain packets from both sides of a capture gap.
    pub(crate) fn read(
        &mut self,
        mut sink: impl FnMut(&[i16], i64, u64) -> Result<(), String>,
    ) -> Result<(), String> {
        let mut pcm = [0i16; 960];
        for _ in 0..8 {
            let Some((n, end)) = self.packet()? else {
                break;
            };
            let mut start = 0;
            while start < n {
                let stop = (start + BATCH).min(n);
                let len = self.decimator.convert(&self.raw[start..stop], &mut pcm);
                if len != 0 {
                    sink(
                        &pcm[..len],
                        end - duration(n - stop, SAMPLE_RATE),
                        self.discontinuities,
                    )?;
                }
                start = stop;
            }
        }
        Ok(())
    }
    pub(super) fn read48(
        &mut self,
        mut sink: impl FnMut(&[f32], i64, u64) -> Result<(), String>,
    ) -> Result<(), String> {
        for _ in 0..8 {
            let Some((n, end)) = self.packet()? else {
                break;
            };
            sink(&self.raw[..n], end, self.discontinuities)?;
        }
        Ok(())
    }
}
impl Drop for Capture {
    fn drop(&mut self) {
        let _ = unsafe { self.client.Stop() };
    }
}

/// Live renderers fill free slots and never write beyond the current buffer.
/// Finite playback drains the endpoint padding before returning.
pub(super) struct Output {
    render: IAudioRenderClient,
    client: IAudioClient,
    frames: usize,
    channels: usize,
    running: bool,
}
impl Output {
    pub fn new(device: &str, channels: u16, ms: i64) -> Result<Self, String> {
        let client = open(device, false, false, channels, ms)?;
        let render = unsafe { client.GetService() }.map_err(audio_error)?;
        let frames = unsafe { client.GetBufferSize() }.map_err(audio_error)? as usize;
        if !(1..=SAMPLE_RATE).contains(&frames) {
            return Err("Unsupported playback buffer length.".into());
        }
        Ok(Self {
            render,
            client,
            frames,
            channels: channels as usize,
            running: false,
        })
    }
    pub fn padding(&self) -> Result<usize, String> {
        unsafe { self.client.GetCurrentPadding() }
            .map(|n| n as usize)
            .map_err(audio_error)
    }
    pub fn write(&mut self, limit: usize, fill: impl FnOnce(&mut [f32])) -> Result<usize, String> {
        let n = self.frames.saturating_sub(self.padding()?).min(limit);
        if n == 0 {
            return Ok(0);
        }
        let ptr = unsafe { self.render.GetBuffer(n as u32) }
            .map_err(audio_error)?
            .cast::<f32>();
        if ptr.is_null() || !ptr.is_aligned() {
            let _ = unsafe { self.render.ReleaseBuffer(n as u32, SILENT) };
            return Err("Invalid playback buffer.".into());
        }
        let out = unsafe { std::slice::from_raw_parts_mut(ptr, n * self.channels) };
        out.fill(0.);
        fill(out);
        unsafe { self.render.ReleaseBuffer(n as u32, 0) }.map_err(audio_error)?;
        if !self.running {
            unsafe { self.client.Start() }.map_err(audio_error)?;
            self.running = true;
        }
        Ok(n)
    }
    pub fn clear(&mut self) -> Result<(), String> {
        if self.running {
            unsafe { self.client.Stop() }.map_err(audio_error)?;
            self.running = false;
        }
        unsafe { self.client.Reset() }.map_err(audio_error)
    }
}
impl Drop for Output {
    fn drop(&mut self) {
        if self.running {
            let _ = unsafe { self.client.Stop() };
        }
    }
}
