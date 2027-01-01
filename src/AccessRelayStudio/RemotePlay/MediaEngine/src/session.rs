use std::{
    ffi::c_void,
    net::{SocketAddr, UdpSocket},
    sync::{
        Arc, Condvar, Mutex, OnceLock,
        atomic::{AtomicBool, Ordering},
        mpsc::{self, SyncSender, TrySendError},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

use access_relay_transport::{
    Action, Transport,
    str0m::{
        Event, IceConnectionState, Input, Output,
        change::SdpAnswer,
        net::{Protocol, Receive},
    },
};

use crate::{
    abi::{
        AR_CHANNEL_CONTROL, AR_CHANNEL_INPUT, AR_CHANNEL_MESSAGE, AR_ERR_GPU, AR_ERR_INVALID_ARG,
        AR_ERR_QUEUE_FULL, AR_ERR_STATE, AR_ERR_TRANSPORT, ArMediaTelemetry, ArSessionCallbacks,
        ArSessionConfig,
    },
    audio::media::Link as AudioLink,
    d3d12::{self, D3D12Presenter, publication::Publication},
    decode::DecodeTier,
    platform::{Handle, Timer},
    video::{self, Pipeline},
    control::wire,
};

#[path = "session/watch.rs"]
mod watch;
use watch::{Progress, Watch};

// One event wakes both a normal network wait and a voice deadline. It must be
// signaled by every producer, including controller reports and shutdown.
pub(crate) struct NetworkWake {
    event: Option<Handle>,
    thread: OnceLock<thread::Thread>,
}

impl NetworkWake {
    pub(crate) fn new() -> Self {
        Self { event: Handle::event(false), thread: OnceLock::new() }
    }

    pub(crate) fn signal(&self) {
        if let Some(event) = &self.event {
            event.signal();
        } else if let Some(worker) = self.thread.get() {
            worker.unpark();
        }
    }

    fn wait(&self, delay: Duration, voice_due: Option<i64>, timer: Option<&Timer>, hz: i64) {
        let Some(event) = &self.event else {
            thread::park_timeout(delay);
            return;
        };
        // Windows' coarse timeout can be longer than half a 20 ms RTP frame.
        // Arm a precise wait only while a queued packet has a pacing deadline.
        if let (Some(due), Some(timer)) = (voice_due, timer) {
            let now = d3d12::qpc_now();
            let ticks = (delay.as_nanos() * hz as u128).div_ceil(1_000_000_000) as i64;
            if timer.wait(event, now, due.min(now.saturating_add(ticks))) {
                return;
            }
        }
        event.wait(delay.as_nanos().div_ceil(1_000_000) as u32);
    }
}

enum Command {
    AcceptAnswer(String, SyncSender<Result<(), (i32, String)>>),
    AddRemoteIce { lines: String, configured_csv: String },
    SendText { channel_kind: u32, text: String },
    SendController(Vec<u8>),
    CreateVoiceOffer(SyncSender<Result<String, (i32, String)>>),
    RequestKeyframe,
    Stop,
}

pub(crate) type FrameSlot = Arc<(Mutex<Option<(Publication, u32)>>, Condvar)>;

pub struct MediaSession {
    pub(crate) messages: Arc<crate::channel::Messages>,
    pub(crate) generation:u64,
    offer_sdp: String,
    local_addr: SocketAddr,
    stopping: Arc<AtomicBool>,
    tx: SyncSender<Command>,
    telemetry: Arc<Mutex<ArMediaTelemetry>>,
    decoder_sequence: Arc<Mutex<String>>,
    presenter: Arc<Mutex<Option<D3D12Presenter>>>,
    latest_frame: FrameSlot,
    pub(crate) video: Arc<video::State>,
    pub(crate) audio: Arc<AudioLink>,
    pub(crate) controller: wire::Sender,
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

        let width = if cfg.width > 0 { cfg.width } else { 1920 };
        let height = if cfg.height > 0 { cfg.height } else { 1080 };
        let low_latency = cfg.low_latency_present != 0;
        let presenter = if cfg.compose != 0 {
            Some(D3D12Presenter::create(width, height, true, low_latency, false)?)
        } else if cfg.present != 0 {
            if cfg.hwnd == 0 || cfg.hwnd > usize::MAX as u64 {
                return Err((AR_ERR_INVALID_ARG, "Video playback requires a window or composition target".into()));
            }
            Some(D3D12Presenter::create_for_hwnd(cfg.hwnd as isize, width, height, low_latency)?)
        } else if (caps & crate::abi::AR_CAP_D3D12_AVAILABLE) != 0 {
            Some(D3D12Presenter::acquire_headless(width, height, low_latency)?)
        } else {
            None
        };
        let present_video = presenter.as_ref().is_some_and(D3D12Presenter::has_swapchain);
        if (cfg.present != 0 || cfg.compose != 0) && !present_video {
            return Err((AR_ERR_GPU, "The selected video target has no swap chain".into()));
        }

        let presenter_arc = Arc::new(Mutex::new(presenter));
        let latest_frame: FrameSlot = Arc::new((Mutex::new(None), Condvar::new()));
        let initial_telemetry = ArMediaTelemetry {
            struct_size: size_of::<ArMediaTelemetry>() as u32,
            generation: cfg.generation,
            timestamp_qpc: d3d12::qpc_now(),
            qpc_frequency: d3d12::qpc_frequency(),
            width: 0,
            height: 0,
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
        let generation = cfg.generation;
        let audio = AudioLink::new(generation, stopping.clone());
        let worker_audio = audio.clone();
        let present_audio = cfg.present != 0;
        let smooth_audio = cfg.audio_buffer_mode != 0;
        let video = Arc::new(video::State::default());
        let pipeline = Pipeline::start(video::Workers {
            stopping: stopping.clone(), telemetry: telemetry_arc.clone(),
            sequence: decoder_sequence.clone(), presenter: presenter_arc.clone(),
            frames: latest_frame.clone(), state: video.clone(), callbacks: cbs, generation,
            mode: cfg.decoder_preference.min(2), present_video,
            width: cfg.width, height: cfg.height,
        })?;

        let (controller, writer) = wire::channel();
        let messages=Arc::new(crate::channel::Messages::default());
        let inbox=messages.clone();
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
                    pipeline,
                    writer,
                    cbs,
                    generation,
                    worker_audio,
                    inbox,
                    present_audio,
                    smooth_audio,
                );
            })
            .map_err(|e| (AR_ERR_STATE, format!("failed to spawn media session thread: {e}")))?;

        Ok(Self {
            messages, generation,
            offer_sdp,
            local_addr,
            stopping,
            tx,
            telemetry: telemetry_arc,
            decoder_sequence,
            presenter: presenter_arc,
            latest_frame,
            video,
            audio,
            controller,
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
            Ok(()) => { self.wake(); Ok(()) },
            Err(TrySendError::Full(_)) => Err((AR_ERR_QUEUE_FULL, "media session command queue is full".into())),
            Err(TrySendError::Disconnected(_)) => Err((AR_ERR_STATE, "media session worker has exited".into())),
        }
    }

    pub(crate) fn controller_endpoint(&self)->Option<crate::control::route::Remote>{
        self.worker.as_ref()?;
        Some(crate::control::route::Remote::new(self.controller.clone(),self.audio.network.clone(),self.stopping.clone()))
    }

    pub fn wake(&self) {
        self.audio.network.signal();
    }

    pub fn accept_answer(&self, text: &str) -> Result<(), (i32, String)> {
        let _ = SdpAnswer::from_sdp_string(text)
            .map_err(|e| (AR_ERR_INVALID_ARG, format!("invalid SDP answer: {e}")))?;
        let (tx, rx) = mpsc::sync_channel(1);
        self.enqueue(Command::AcceptAnswer(text.to_string(), tx))?;
        rx.recv_timeout(Duration::from_secs(3))
            .map_err(|_| (AR_ERR_TRANSPORT, "Media answer was not acknowledged".into()))?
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
        if !matches!(report, [8,0,..] if report.len() == 15)
            && !matches!(report, [2,0,..] if report.len() == 38) {
            return Err((AR_ERR_INVALID_ARG, "invalid controller packet".into()));
        }
        if !self.controller.allow_raw() {
            return Err((AR_ERR_STATE, "typed writer already owns this session".into()));
        }
        self.enqueue(Command::SendController(report.to_vec()))
    }

    pub fn set_volume(&self, percent: i32, muted: bool) -> Result<(), (i32, String)> {
        self.audio.volume(percent, muted);
        Ok(())
    }

    pub fn set_caption_tap(&self, tap: Option<crate::audio::CaptionCallback>) -> Result<(), (i32, String)> {
        self.audio.caption(tap);
        Ok(())
    }

    pub fn allow_voice(&self, accepted: bool) -> Result<(), (i32, String)> {
        self.audio.allow(accepted);
        Ok(())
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
        self.audio.managed(samples)
    }

    pub(crate) fn pull_frame(&self, timeout: Duration) -> Option<(Publication, u32)> {
        self.video.last_request.store(d3d12::qpc_now(), Ordering::Release);
        let (lock, cv) = &*self.latest_frame;
        let mut guard = lock.lock().ok()?;
        if guard.is_none() && !timeout.is_zero() && !self.stopping.load(Ordering::Acquire) {
            let (g, _) = cv.wait_timeout(guard, timeout).ok()?;
            guard = g;
        }
        if self.stopping.load(Ordering::Acquire) { return None; }
        let item = guard.take()?;
        if !video::fresh(&item.0.frame) {
            self.video.stale_observations.fetch_add(1, Ordering::Relaxed);
            return None;
        }
        Some(item)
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
            if let Ok(mut slot) = self.latest_frame.0.lock() { *slot = None; }
        }
        Ok(())
    }

    pub fn telemetry(&self) -> ArMediaTelemetry {
        let mut snap = self.telemetry.lock().map(|g| *g).unwrap_or_default();
        snap.timestamp_qpc = d3d12::qpc_now();
        [snap.state_changes, snap.stale_reports, snap.controller_handoffs, snap.max_handoff_us] =
            self.controller.counters();
        snap.dropped_frames = self.video.decode_lost.load(Ordering::Relaxed);
        snap.recording_lost = self.video.recording_lost.load(Ordering::Relaxed);
        snap.stale_observations = self.video.stale_observations.load(Ordering::Relaxed);
        if let Ok(guard) = self.presenter.try_lock()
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
            self.wake();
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
    mut video: Pipeline,
    mut writer: wire::Writer,
    cbs: ArSessionCallbacks,
    generation: u64,
    audio: Arc<AudioLink>,
    inbox:Arc<crate::channel::Messages>,
    present_audio: bool,
    smooth_audio: bool,
) {
    let _ = audio.network.thread.set(thread::current());
    let hz = d3d12::qpc_frequency();
    let timer = OnceLock::new();
    let _codecs = audio.start(present_audio, smooth_audio);
    let mut buf = [0u8; 2048];
    let mut channel_open_mask = 0u32;
    let mut peer_state = 1u32;
    let mut last_deadline: Option<Instant> = None;
    let mut voice_rtp_time: u32 = 0;
    let mut last_pli = None;
    let mut progress = Watch::default();

    'outer: loop {
        if stopping.load(Ordering::Acquire) { break; }
        if video.failed() {
            trace_cb(&cbs, generation, "Video worker stopped. Reconnect to recreate the media device.");
            peer_state = 4;
            break;
        }
        let now = Instant::now();
        if last_pli.is_none_or(|at| now.saturating_duration_since(at) >= Duration::from_millis(250))
            && video.needs_keyframe()
        {
            let _ = transport.request_keyframe(now);
            last_pli = Some(now);
        }
        for _ in 0..32 {
            let Ok(cmd) = rx.try_recv() else { break };
            match cmd {
                Command::AcceptAnswer(sdp, reply) => {
                    // Signaling waits for this receipt. A rejected optional voice
                    // change cannot terminate an otherwise healthy game session.
                    let result = transport.answer(&sdp)
                        .map_err(|_| (AR_ERR_TRANSPORT, "Media answer rejected".into()));
                    let _ = reply.try_send(result);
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
                    if !matches!(transport.send_message(id, &text), Ok(true)) {
                        peer_state = 6;
                        break 'outer;
                    }
                }
                Command::SendController(bytes) => {
                    let _ = transport.controller(&bytes);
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
                Command::Stop => break 'outer,
            }
        }
        if stopping.load(Ordering::Acquire) {
            break 'outer;
        }

        writer.drain(channel_open_mask & AR_CHANNEL_INPUT != 0,
            |packet| matches!(transport.controller(packet), Ok(true)));
        // Codec work never runs on the transport thread. Controller writes go first.
        if audio.transmit(|packet| {
            if !transport.send_audio_opus(packet, voice_rtp_time, now) { return false; }
            voice_rtp_time = voice_rtp_time.wrapping_add(960);
            true
        }) {
            let _ = transport.handle(Input::Timeout(now));
        }
        let mut next_deadline: Option<Instant> = None;
        let mut drained_any = false;
        for _ in 0..64 {
            let Ok((n, from)) = socket.recv_from(&mut buf) else { break };
            let now = Instant::now();
            if let Ok(contents) = buf[..n].try_into() {
                let recv = Receive { proto: Protocol::Udp, source: from, destination: local_addr, contents };
                let _ = transport.handle(Input::Receive(now, recv));
                drained_any = true;
                // Drain after every UDP packet: str0m rtp_mode stores only one pending_packet slot.
                next_deadline = Some(drain_transport(
                    &socket,
                    &mut transport,
                    &mut video,
                    &audio,
                    &cbs,
                    &inbox,
                    generation,
                    &mut channel_open_mask,
                    &mut peer_state,
                ));
                if peer_state >= 3 { break 'outer; }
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
                &mut video,
                &audio,
                &cbs,
                &inbox,
                generation,
                &mut channel_open_mask,
                &mut peer_state,
            )
        };
        last_deadline = Some(next_deadline);
        if peer_state >= 3 { break; }

        if let Ok(mut t) = telemetry.lock() {
            t.peer_state = peer_state;
            t.channel_open_mask = channel_open_mask;
            t.video_packets = transport.metrics.video_packets;
            t.accepted_writes = transport.metrics.accepted;
            t.rejected_writes = transport.metrics.rejected;
            t.nacks = transport.metrics.nacks;
            t.plis = transport.metrics.plis;
            t.twcc_packets = transport.metrics.twcc_packets;
            t.last_send_ns = transport.metrics.last_send.as_nanos() as u64;
            t.max_send_ns = transport.metrics.max_send.as_nanos() as u64;
            t.voice_packets_sent = transport.metrics.voice_packets_sent;
            t.jitter_budget_ms = transport.metrics.jitter_budget_ms as u32;
            t.packets_lost = transport.metrics.packets_lost;
            t.packets_late = transport.metrics.packets_late;
            t.rtt_us = transport.metrics.rtt_us;
            t.jitter_us = transport.metrics.jitter_us;
            let current = |at: Option<Instant>| at.is_some_and(|s| s.elapsed() <= Duration::from_secs(3));
            t.timing_flags = if current(transport.metrics.rtt_at) { transport.metrics.rtt_kind } else { 0 };
            if current(transport.metrics.jitter_at) { t.timing_flags |= 4; }
            if t.decoded_frames > 0 { t.timing_flags |= 8; }
            video.measure(&t, writer.totals());
            t.video_bytes_rx = transport.metrics.video_bytes_rx;
            audio.telemetry(&mut t);
            if present_audio && writer.authorized() {
                match progress.update(now, t.decoded_frames, t.video_packets) {
                    Progress::Healthy => {}
                    Progress::RequestKeyframe => {
                        drop(t);
                        if last_pli.is_none_or(|at| now.saturating_duration_since(at) >= Duration::from_millis(250)) {
                            let _ = transport.request_keyframe(now);
                            last_pli = Some(now);
                        }
                    }
                    Progress::Stalled => { peer_state = 7; break 'outer; }
                }
            }
        }

        let wait = next_deadline
            .saturating_duration_since(Instant::now())
            .min(Duration::from_millis(2));
        if !wait.is_zero() {
            let due = audio.send_deadline();
            let precise = due.and_then(|_| timer.get_or_init(|| Timer::new(hz)).as_ref());
            audio.network.wait(wait, due, precise, hz);
        }
    }

    stopping.store(true, Ordering::Release);
    // Stop must not depend on the managed queue draining. Flush a final neutral report when possible.
    writer.close(|packet| matches!(transport.controller(packet), Ok(true)));
    for _ in 0..64 {
        match transport.poll(Instant::now()) {
            Ok(Action::Network(Output::Transmit(tx))) => { let _ = socket.send_to(&tx.contents, tx.destination); }
            Ok(Action::Network(Output::Timeout(_))) | Err(_) => break,
            _ => {}
        }
    }
    if let Ok(mut t) = telemetry.lock() {
        t.peer_state = if peer_state >= 3 { peer_state } else { 5 };
        t.channel_open_mask = 0;
    }
}

#[allow(clippy::too_many_arguments)]
fn drain_transport(
    socket: &UdpSocket,
    transport: &mut Transport,
    video: &mut Pipeline,
    audio: &AudioLink,
    cbs: &ArSessionCallbacks,
    inbox:&crate::channel::Messages,
    generation: u64,
    channel_open_mask: &mut u32,
    peer_state: &mut u32,
) -> Instant {
    loop {
        match transport.poll(Instant::now()) {
            Ok(Action::Video(au)) => video.offer(au),
            Ok(Action::Network(Output::Transmit(tx))) => {
                let _ = socket.send_to(&tx.contents, tx.destination);
            }
            Ok(Action::Network(Output::Timeout(at))) => {
                return at.min(Instant::now() + Duration::from_millis(5));
            }
            Ok(Action::Network(Output::Event(ev))) => match ev {
                Event::IceConnectionStateChange(IceConnectionState::Disconnected) => {
                    *peer_state = 3;
                    return Instant::now();
                }
                Event::Connected => {
                    *peer_state = 2;
                    trace_cb(cbs, generation, "Rust str0m transport connected.");
                }
                Event::ChannelOpen(id, _label) => {
                    if id == transport.control { *channel_open_mask |= AR_CHANNEL_CONTROL; }
                    else if id == transport.input { *channel_open_mask |= AR_CHANNEL_INPUT; }
                    else if id == transport.message { *channel_open_mask |= crate::abi::AR_OPEN_MESSAGE; }
                }
                Event::ChannelClose(id) => {
                    if id == transport.control { *channel_open_mask &= !AR_CHANNEL_CONTROL; }
                    else if id == transport.input { *channel_open_mask &= !AR_CHANNEL_INPUT; }
                    else if id == transport.message { *channel_open_mask &= !crate::abi::AR_OPEN_MESSAGE; }
                    else { continue; }
                    // An ordered channel cannot silently be replaced under a live writer.
                    *peer_state = 6;
                    return Instant::now();
                }
                Event::ChannelData(cd) => {
                    let kind = if cd.id == transport.control { AR_CHANNEL_CONTROL }
                    else if cd.id == transport.input { AR_CHANNEL_INPUT }
                    else if cd.id == transport.message { AR_CHANNEL_MESSAGE }
                    else { 0 };
                    if kind==AR_CHANNEL_MESSAGE && cbs.on_channel_message.is_none() {inbox.observe(&cd.data);}
                    if kind != 0 && let Some(cb) = cbs.on_channel_message {
                        cb(cbs.ctx, generation, kind, cd.data.as_ptr(), cd.data.len());
                    }
                }
                Event::RtpPacket(p) if *p.header.payload_type == 111 => {
                    audio.receive(&p.payload);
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
