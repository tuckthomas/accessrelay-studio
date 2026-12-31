use std::{
    ffi::c_void,
    net::{SocketAddr, UdpSocket},
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicBool, Ordering},
        mpsc::{self, SyncSender, TrySendError},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

use access_relay_transport::{
    Action, Transport,
    str0m::{
        Event, Input, Output,
        change::SdpAnswer,
        net::{Protocol, Receive},
    },
};

use crate::{
    abi::{
        AR_CHANNEL_CONTROL, AR_CHANNEL_INPUT, AR_CHANNEL_MESSAGE, AR_ERR_GPU, AR_ERR_INVALID_ARG,
        AR_ERR_QUEUE_FULL, AR_ERR_STATE, AR_ERR_TRANSPORT, ArMediaTelemetry, ArSessionCallbacks,
        ArSessionConfig, export_frame,
    },
    audio::AudioEngine,
    d3d12::{self, D3D12Presenter, ExportedD3D12Frame},
    decode::{DecodeTier, H264Decoder},
};

enum Command {
    AcceptAnswer(String),
    AddRemoteIce { lines: String, configured_csv: String },
    SendText { channel_kind: u32, text: String },
    SendController(Vec<u8>),
    SetVolume { percent: i32, muted: bool },
    CaptionTap(Option<crate::audio::CaptionCallback>),
    AllowVoice(bool),
    CreateVoiceOffer(SyncSender<Result<String, (i32, String)>>),
    RequestKeyframe,
    SendVoice(Vec<f32>),
    Stop,
}

type FrameSlot = Arc<(Mutex<Option<(ExportedD3D12Frame, u32)>>, Condvar)>;

pub struct MediaSession {
    offer_sdp: String,
    local_addr: SocketAddr,
    stopping: Arc<AtomicBool>,
    tx: SyncSender<Command>,
    telemetry: Arc<Mutex<ArMediaTelemetry>>,
    decoder_sequence: Arc<Mutex<String>>,
    presenter: Arc<Mutex<Option<D3D12Presenter>>>,
    latest_frame: FrameSlot,
    worker: Option<JoinHandle<()>>,
}

impl MediaSession {
    pub fn create(cfg: ArSessionConfig, cbs: ArSessionCallbacks) -> Result<Self, (i32, String)> {
        let bind_addr = if cfg.loopback_only != 0 { "127.0.0.1:0" } else { "0.0.0.0:0" };
        let socket = UdpSocket::bind(bind_addr)
            .map_err(|e| (AR_ERR_TRANSPORT, format!("UDP bind failed: {e}")))?;
        let local_addr = socket
            .local_addr()
            .map_err(|e| (AR_ERR_TRANSPORT, format!("UDP local_addr failed: {e}")))?;
        socket
            .set_nonblocking(true)
            .map_err(|e| (AR_ERR_TRANSPORT, format!("UDP nonblocking failed: {e}")))?;

        let host_addrs = advertise_hosts(local_addr, cfg.loopback_only != 0);
        let budget_ms = u64::from(cfg.stream_buffer_ms.clamp(10, 250));
        let (transport, offer_sdp) = Transport::offer(Instant::now(), &host_addrs, budget_ms)
            .map_err(|e| (AR_ERR_TRANSPORT, format!("Transport::offer failed: {e}")))?;

        let (caps, detected_tier) = d3d12::probe_capabilities();
        let decode_tier = DecodeTier::from_preference(cfg.decoder_preference, detected_tier);

        let presenter = if cfg.compose != 0 {
            let width = if cfg.width > 0 { cfg.width } else { 1920 };
            let height = if cfg.height > 0 { cfg.height } else { 1080 };
            D3D12Presenter::create(width, height, true, cfg.low_latency_present != 0, false).ok()
        } else if (caps & crate::abi::AR_CAP_D3D12_AVAILABLE) != 0 {
            let width = if cfg.width > 0 { cfg.width } else { 1920 };
            let height = if cfg.height > 0 { cfg.height } else { 1080 };
            D3D12Presenter::acquire_headless(width, height, cfg.low_latency_present != 0).ok()
        } else {
            None
        };

        let presenter_arc = Arc::new(Mutex::new(presenter));
        let latest_frame: FrameSlot = Arc::new((Mutex::new(None), Condvar::new()));
        let initial_telemetry = ArMediaTelemetry {
            struct_size: size_of::<ArMediaTelemetry>() as u32,
            generation: cfg.generation,
            timestamp_qpc: d3d12::qpc_now(),
            qpc_frequency: d3d12::qpc_frequency(),
            width: cfg.width,
            height: cfg.height,
            decode_tier: decode_tier as u32,
            volume_percent: 100,
            ..Default::default()
        };
        let telemetry_arc = Arc::new(Mutex::new(initial_telemetry));
        let decoder_sequence = Arc::new(Mutex::new("SPS unavailable".to_string()));
        let stopping = Arc::new(AtomicBool::new(false));
        let (tx, rx) = mpsc::sync_channel::<Command>(256);

        let worker_stopping = Arc::clone(&stopping);
        let worker_telemetry = Arc::clone(&telemetry_arc);
        let worker_seq = Arc::clone(&decoder_sequence);
        let worker_presenter = Arc::clone(&presenter_arc);
        let worker_frame = Arc::clone(&latest_frame);
        let generation = cfg.generation;
        let present_audio = cfg.present != 0;
        let smooth_audio = cfg.audio_buffer_mode != 0;
        let force_sw = cfg.decoder_preference == 2;
        let compose = cfg.compose != 0;
        let hint_w = cfg.width;
        let hint_h = cfg.height;

        let worker = thread::Builder::new()
            .name("ar-media-session".to_string())
            .spawn(move || {
                run_loop(
                    socket,
                    local_addr,
                    transport,
                    rx,
                    worker_stopping,
                    worker_telemetry,
                    worker_seq,
                    worker_presenter,
                    worker_frame,
                    cbs,
                    generation,
                    decode_tier,
                    present_audio,
                    smooth_audio,
                    force_sw,
                    compose,
                    hint_w,
                    hint_h,
                );
            })
            .map_err(|e| (AR_ERR_STATE, format!("failed to spawn media session thread: {e}")))?;

        Ok(Self {
            offer_sdp,
            local_addr,
            stopping,
            tx,
            telemetry: telemetry_arc,
            decoder_sequence,
            presenter: presenter_arc,
            latest_frame,
            worker: Some(worker),
        })
    }

    pub fn offer_sdp(&self) -> &str {
        &self.offer_sdp
    }

    pub fn local_candidates_text(&self) -> String {
        format!(
            "candidate:1 1 UDP 2130706431 {} {} typ host\r\n",
            self.local_addr.ip(),
            self.local_addr.port()
        )
    }

    fn enqueue(&self, cmd: Command) -> Result<(), (i32, String)> {
        if self.stopping.load(Ordering::Acquire) {
            return Err((AR_ERR_STATE, "media session is stopping".into()));
        }
        match self.tx.try_send(cmd) {
            Ok(()) => Ok(()),
            Err(TrySendError::Full(_)) => Err((AR_ERR_QUEUE_FULL, "media session command queue is full".into())),
            Err(TrySendError::Disconnected(_)) => Err((AR_ERR_STATE, "media session worker has exited".into())),
        }
    }

    pub fn accept_answer(&self, text: &str) -> Result<(), (i32, String)> {
        let _ = SdpAnswer::from_sdp_string(text)
            .map_err(|e| (AR_ERR_INVALID_ARG, format!("invalid SDP answer: {e}")))?;
        self.enqueue(Command::AcceptAnswer(text.to_string()))
    }

    pub fn add_remote_ice(&self, lines: &str, configured_csv: &str) -> Result<(), (i32, String)> {
        self.enqueue(Command::AddRemoteIce {
            lines: lines.to_string(),
            configured_csv: configured_csv.to_string(),
        })
    }

    pub fn send_channel_text(&self, channel_kind: u32, text: &str) -> Result<(), (i32, String)> {
        if channel_kind != AR_CHANNEL_CONTROL && channel_kind != AR_CHANNEL_MESSAGE {
            return Err((AR_ERR_INVALID_ARG, "text send is only valid on control/message channels".into()));
        }
        self.enqueue(Command::SendText { channel_kind, text: text.to_string() })
    }

    pub fn send_controller(&self, report: &[u8]) -> Result<(), (i32, String)> {
        self.enqueue(Command::SendController(report.to_vec()))
    }

    pub fn set_volume(&self, percent: i32, muted: bool) -> Result<(), (i32, String)> {
        self.enqueue(Command::SetVolume { percent, muted })
    }

    pub fn set_caption_tap(&self, tap: Option<crate::audio::CaptionCallback>) -> Result<(), (i32, String)> {
        self.enqueue(Command::CaptionTap(tap))
    }

    pub fn allow_voice(&self, accepted: bool) -> Result<(), (i32, String)> {
        self.enqueue(Command::AllowVoice(accepted))
    }

    pub fn create_voice_offer(&self) -> Result<String, (i32, String)> {
        let (reply_tx, reply_rx) = mpsc::sync_channel(1);
        self.enqueue(Command::CreateVoiceOffer(reply_tx))?;
        reply_rx
            .recv_timeout(Duration::from_secs(3))
            .map_err(|_| (AR_ERR_STATE, "create_voice_offer timed out".into()))?
    }

    pub fn request_keyframe(&self) -> Result<(), (i32, String)> {
        self.enqueue(Command::RequestKeyframe)
    }

    pub fn decoder_sequence(&self) -> String {
        self.decoder_sequence
            .lock()
            .map(|g| g.clone())
            .unwrap_or_else(|_| "SPS unavailable".into())
    }

    pub fn send_voice_pcm(&self, samples: &[f32], _lead_ms: i32) -> Result<(), (i32, String)> {
        self.enqueue(Command::SendVoice(samples.to_vec()))
    }

    pub fn pull_frame(&self, timeout: Duration) -> Option<(ExportedD3D12Frame, u32)> {
        let (lock, cv) = &*self.latest_frame;
        let mut guard = lock.lock().ok()?;
        if guard.is_none() && !timeout.is_zero() && !self.stopping.load(Ordering::Acquire) {
            let (g, _) = cv.wait_timeout(guard, timeout).ok()?;
            guard = g;
        }
        guard.take()
    }

    pub fn clone_swapchain_raw(&self) -> *mut c_void {
        self.presenter
            .lock()
            .ok()
            .and_then(|g| g.as_ref().map(|p| p.clone_swapchain_raw()))
            .unwrap_or(std::ptr::null_mut())
    }

    pub fn resize_swapchain(&self, width: u32, height: u32) -> Result<(), (i32, String)> {
        let mut guard = self
            .presenter
            .lock()
            .map_err(|_| (AR_ERR_GPU, "presenter mutex poisoned".into()))?;
        if let Some(p) = guard.as_mut() {
            p.resize(width, height)?;
        }
        Ok(())
    }

    pub fn telemetry(&self) -> ArMediaTelemetry {
        let mut snap = self.telemetry.lock().map(|g| *g).unwrap_or_default();
        snap.timestamp_qpc = d3d12::qpc_now();
        if let Ok(guard) = self.presenter.lock()
            && let Some(p) = guard.as_ref()
            && let Some((count, sync_qpc)) = p.frame_statistics_qpc()
        {
            snap.present_count = count;
            snap.sync_qpc_time = sync_qpc;
        }
        snap
    }

    pub fn stop(&self) {
        if !self.stopping.swap(true, Ordering::AcqRel) {
            let _ = self.tx.try_send(Command::Stop);
            self.latest_frame.1.notify_all();
        }
    }

    pub fn shutdown_and_join(&mut self) {
        self.stop();
        if let Some(handle) = self.worker.take() {
            let _ = handle.join();
        }
        if let Ok(mut guard) = self.latest_frame.0.lock() {
            *guard = None;
        }
        if let Ok(mut guard) = self.presenter.lock()
            && let Some(p) = guard.take()
        {
            p.recycle_headless();
        }
    }
}

impl Drop for MediaSession {
    fn drop(&mut self) {
        self.shutdown_and_join();
    }
}

fn advertise_hosts(local: SocketAddr, loopback_only: bool) -> Vec<SocketAddr> {
    if loopback_only {
        return vec![local];
    }
    if local.ip().is_unspecified() {
        vec![SocketAddr::from(([127, 0, 0, 1], local.port()))]
    } else {
        vec![local]
    }
}

fn trace_cb(cbs: &ArSessionCallbacks, generation: u64, msg: &str) {
    if let Some(f) = cbs.on_trace {
        let b = msg.as_bytes();
        f(cbs.ctx, generation, b.as_ptr(), b.len());
    }
}

#[allow(clippy::too_many_arguments)]
fn run_loop(
    socket: UdpSocket,
    local_addr: SocketAddr,
    mut transport: Transport,
    rx: mpsc::Receiver<Command>,
    stopping: Arc<AtomicBool>,
    telemetry: Arc<Mutex<ArMediaTelemetry>>,
    decoder_sequence: Arc<Mutex<String>>,
    presenter: Arc<Mutex<Option<D3D12Presenter>>>,
    latest_frame: FrameSlot,
    cbs: ArSessionCallbacks,
    generation: u64,
    initial_tier: DecodeTier,
    present_audio: bool,
    smooth_audio: bool,
    force_sw: bool,
    compose: bool,
    hint_width: u32,
    hint_height: u32,
) {
    let mut decoder: Option<H264Decoder> = None; // lazy init on first AU to keep create/offer fast
    let mut audio = AudioEngine::new(present_audio, smooth_audio).ok();
    let mut buf = [0u8; 2048];
    let mut channel_open_mask = 0u32;
    let mut peer_state = 1u32;
    let mut rendered_frames = 0u64;
    let mut video_width = 0u32;
    let mut video_height = 0u32;
    let mut active_tier = initial_tier as u32;
    let mut last_deadline: Option<Instant> = None;
    let mut voice_rtp_time: u32 = 0;
    let mut voice_accepted = false;
    let mut last_decode_us = 0u64;
    let mut sps_patched = false;

    'outer: loop {
        while let Ok(cmd) = rx.try_recv() {
            match cmd {
                Command::AcceptAnswer(sdp) => {
                    if let Err(e) = transport.answer(&sdp) {
                        trace_cb(&cbs, generation, &format!("accept_answer failed: {e}"));
                    }
                }
                Command::AddRemoteIce { lines, configured_csv } => {
                    let line_vec: Vec<&str> = lines.lines().filter(|l| !l.trim().is_empty()).collect();
                    let configured: Vec<SocketAddr> = configured_csv
                        .split(',')
                        .filter_map(|s| s.trim().parse::<SocketAddr>().ok())
                        .collect();
                    if let Err(e) = transport.candidates(&line_vec, &configured) {
                        trace_cb(&cbs, generation, &format!("add_remote_ice failed: {e}"));
                    }
                }
                Command::SendText { channel_kind, text } => {
                    let id = if channel_kind == AR_CHANNEL_CONTROL {
                        transport.control
                    } else {
                        transport.message
                    };
                    let _ = transport.send_message(id, &text);
                }
                Command::SendController(bytes) => {
                    let _ = transport.controller(&bytes);
                }
                Command::SetVolume { percent, muted } => {
                    if let Some(a) = audio.as_mut() {
                        a.set_volume(percent, muted);
                    }
                }
                Command::CaptionTap(tap) => {
                    if let Some(a) = audio.as_mut() {
                        a.captions = Default::default();
                        a.captions.callback = tap;
                    }
                }
                Command::AllowVoice(accepted) => {
                    voice_accepted = accepted;
                }
                Command::CreateVoiceOffer(reply) => {
                    let res = transport
                        .voice_offer()
                        .map_err(|e| (AR_ERR_TRANSPORT, e));
                    let _ = reply.send(res);
                }
                Command::RequestKeyframe => {
                    let _ = transport.request_keyframe(Instant::now());
                }
                Command::SendVoice(samples) => {
                    if voice_accepted && let Some(a) = audio.as_mut() {
                        a.push_voice_pcm(&samples);
                        let now = Instant::now();
                        let mut sent = false;
                        for pkt in a.encode_voice_packets() {
                            if transport.send_audio_opus(&pkt, voice_rtp_time, now) {
                                voice_rtp_time = voice_rtp_time.wrapping_add(960);
                                sent = true;
                            }
                        }
                        if sent {
                            let _ = transport.handle(Input::Timeout(now));
                        }
                    }
                }
                Command::Stop => break 'outer,
            }
        }
        if stopping.load(Ordering::Acquire) {
            break 'outer;
        }

        let now = Instant::now();
        let mut next_deadline: Option<Instant> = None;
        let mut drained_any = false;
        while let Ok((n, from)) = socket.recv_from(&mut buf) {
            if let Ok(contents) = buf[..n].try_into() {
                let recv = Receive { proto: Protocol::Udp, source: from, destination: local_addr, contents };
                let _ = transport.handle(Input::Receive(now, recv));
                drained_any = true;
                // Drain after every UDP packet: str0m rtp_mode stores only one pending_packet slot.
                next_deadline = Some(drain_transport(
                    &socket,
                    &mut transport,
                    &mut decoder,
                    &decoder_sequence,
                    &mut audio,
                    &presenter,
                    &latest_frame,
                    &cbs,
                    generation,
                    force_sw,
                    compose,
                    hint_width,
                    hint_height,
                    &mut channel_open_mask,
                    &mut peer_state,
                    &mut rendered_frames,
                    &mut video_width,
                    &mut video_height,
                    &mut active_tier,
                    &mut last_decode_us,
                    &mut sps_patched,
                ));
            }
        }

        let now = Instant::now();
        if last_deadline.is_some_and(|d| now >= d) {
            let _ = transport.handle(Input::Timeout(now));
            drained_any = false;
        }

        let next_deadline = if drained_any && let Some(d) = next_deadline {
            d
        } else {
            drain_transport(
                &socket,
                &mut transport,
                &mut decoder,
                &decoder_sequence,
                &mut audio,
                &presenter,
                &latest_frame,
                &cbs,
                generation,
                force_sw,
                compose,
                hint_width,
                hint_height,
                &mut channel_open_mask,
                &mut peer_state,
                &mut rendered_frames,
                &mut video_width,
                &mut video_height,
                &mut active_tier,
                &mut last_decode_us,
                &mut sps_patched,
            )
        };
        last_deadline = Some(next_deadline);
        if peer_state == 4 {
            if let Ok(mut t) = telemetry.lock() {
                t.peer_state = 4;
            }
            return;
        }

        if let Ok(mut t) = telemetry.lock() {
            t.peer_state = peer_state;
            t.channel_open_mask = channel_open_mask;
            t.width = video_width;
            t.height = video_height;
            t.decode_tier = active_tier;
            t.video_packets = transport.metrics.video_packets;
            t.video_access_units = decoder.as_ref().map_or(0, |d| d.access_units);
            t.dropped_frames = decoder.as_ref().map_or(0, |d| d.dropped_corrupt);
            t.rendered_frames = rendered_frames;
            t.accepted_writes = transport.metrics.accepted;
            t.rejected_writes = transport.metrics.rejected;
            t.nacks = transport.metrics.nacks;
            t.plis = transport.metrics.plis;
            t.twcc_packets = transport.metrics.twcc_packets;
            t.last_send_ns = transport.metrics.last_send.as_nanos() as u64;
            t.max_send_ns = transport.metrics.max_send.as_nanos() as u64;
            t.voice_packets_sent = transport.metrics.voice_packets_sent;
            t.jitter_budget_ms = transport.metrics.jitter_budget_ms as u32;
            t.sps_patched = u8::from(sps_patched);
            t.packets_lost = transport.metrics.packets_lost;
            t.packets_late = transport.metrics.packets_late;
            t.last_decode_us = last_decode_us;
            t.rtt_us = transport.metrics.rtt_us;
            t.jitter_us = transport.metrics.jitter_us;
            t.video_bytes_rx = transport.metrics.video_bytes_rx;
            if let Some(a) = audio.as_ref() {
                t.audio_packets = a.inbound_opus_packets;
                t.volume_percent = a.volume_percent;
                t.muted = u8::from(a.muted);
                t.voice_enabled = u8::from(a.voice_enabled);
                t.voice_frames_queued = a.queued_voice_total;
            }
        }

        let wait = next_deadline
            .saturating_duration_since(Instant::now())
            .min(Duration::from_millis(2));
        if !wait.is_zero() {
            thread::sleep(wait);
        }
    }

    if let Ok(mut t) = telemetry.lock() {
        t.peer_state = 5;
        t.channel_open_mask = 0;
    }
}

#[allow(clippy::too_many_arguments)]
fn drain_transport(
    socket: &UdpSocket,
    transport: &mut Transport,
    decoder: &mut Option<H264Decoder>,
    decoder_sequence: &Arc<Mutex<String>>,
    audio: &mut Option<AudioEngine>,
    presenter: &Arc<Mutex<Option<D3D12Presenter>>>,
    latest_frame: &FrameSlot,
    cbs: &ArSessionCallbacks,
    generation: u64,
    force_sw: bool,
    compose: bool,
    hint_width: u32,
    hint_height: u32,
    channel_open_mask: &mut u32,
    peer_state: &mut u32,
    rendered_frames: &mut u64,
    video_width: &mut u32,
    video_height: &mut u32,
    active_tier: &mut u32,
    last_decode_us: &mut u64,
    sps_patched: &mut bool,
) -> Instant {
    loop {
        match transport.poll(Instant::now()) {
            Ok(Action::Video(au)) => {
                let qpc = d3d12::qpc_now();
                if let Some(cb) = cbs.on_compressed_video {
                    let flags = (u32::from(au.idr)) | (u32::from(au.discontinuity) << 1);
                    cb(cbs.ctx, generation, au.timestamp, qpc, flags, au.annex_b.as_ptr(), au.annex_b.len());
                }
                if decoder.is_none() {
                    match H264Decoder::new_with_hint(force_sw, hint_width, hint_height) {
                        Ok(d) => {
                            *active_tier = d.tier as u32;
                            *decoder = Some(d);
                        }
                        Err(e) => trace_cb(cbs, generation, &format!("H264Decoder init failed: {e}")),
                    }
                }
                if let Some(dec) = decoder.as_mut() {
                    let dec_start = Instant::now();
                    let decoded = dec.decode_au(&au.annex_b, au.timestamp, au.idr, au.discontinuity, qpc);
                    *last_decode_us = dec_start.elapsed().as_micros() as u64;
                    *active_tier = dec.tier as u32;
                    *sps_patched = dec.sps_patched;
                    if let Ok(mut seq) = decoder_sequence.lock() && *seq != dec.sps_description {
                        *seq = dec.sps_description.clone();
                    }
                    if let Ok(frames) = decoded
                        && !frames.is_empty()
                        && let Ok(mut pg) = presenter.lock()
                        && let Some(p) = pg.as_mut()
                    {
                        for frame in frames {
                            if let Ok(exported) = export_frame(dec, p, frame) {
                                *video_width = exported.width;
                                *video_height = exported.height;
                                if compose {
                                    let _ = p.present_nv12(&exported);
                                }
                                *rendered_frames += 1;
                                if let Ok(mut slot) = latest_frame.0.lock() {
                                    *slot = Some((exported, *active_tier));
                                    latest_frame.1.notify_one();
                                }
                            }
                        }
                    }
                }
            }
            Ok(Action::Network(Output::Transmit(tx))) => {
                let _ = socket.send_to(&tx.contents, tx.destination);
            }
            Ok(Action::Network(Output::Timeout(at))) => {
                return at.min(Instant::now() + Duration::from_millis(5));
            }
            Ok(Action::Network(Output::Event(ev))) => match ev {
                Event::Connected => {
                    *peer_state = 2;
                    trace_cb(cbs, generation, "Rust str0m transport connected.");
                }
                Event::ChannelOpen(id, _label) => {
                    if id == transport.control { *channel_open_mask |= AR_CHANNEL_CONTROL; }
                    else if id == transport.input { *channel_open_mask |= AR_CHANNEL_INPUT; }
                    else if id == transport.message { *channel_open_mask |= AR_CHANNEL_MESSAGE; }
                }
                Event::ChannelClose(id) => {
                    if id == transport.control { *channel_open_mask &= !AR_CHANNEL_CONTROL; }
                    else if id == transport.input { *channel_open_mask &= !AR_CHANNEL_INPUT; }
                    else if id == transport.message { *channel_open_mask &= !AR_CHANNEL_MESSAGE; }
                }
                Event::ChannelData(cd) => {
                    let kind = if cd.id == transport.control { AR_CHANNEL_CONTROL }
                    else if cd.id == transport.input { AR_CHANNEL_INPUT }
                    else if cd.id == transport.message { AR_CHANNEL_MESSAGE }
                    else { 0 };
                    if kind != 0 && let Some(cb) = cbs.on_channel_message {
                        cb(cbs.ctx, generation, kind, cd.data.as_ptr(), cd.data.len());
                    }
                }
                Event::RtpPacket(p) if *p.header.payload_type == 111 => {
                    if let Some(a) = audio.as_mut() {
                        a.decode_opus(&p.payload);
                    }
                }
                _ => {}
            },
            Err(e) => {
                trace_cb(cbs, generation, &format!("transport poll error: {e}"));
                *peer_state = 4;
                return Instant::now() + Duration::from_millis(5);
            }
        }
    }
}
