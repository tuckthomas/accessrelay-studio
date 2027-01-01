//! Real native subscribers under pressure. No desktop, controller or audio endpoint,
//! managed callbacks, recorder output files, external ICE or model installation.
use super::*;
use crate::{
    abi::{AR_ERR_STATE, AR_MEDIA_ABI_VERSION, AR_OK, ArSessionCallbacks, ArSessionConfig},
    audio::{
        AudioEngine, OPUS_FRAME_SAMPLES, SAMPLE_RATE,
        media::{MediaAudioStatus, ar_audio_route_v1},
        tap::{Packet as CaptionPacket, Source, Subscription},
    },
    session::MediaSession,
    vision::frame::{Frame, Latest},
};
use access_relay_transport::str0m::{
    Candidate, Event, Input, Output, Rtc,
    change::SdpOffer,
    channel::ChannelId,
    media::{Frequency, MediaKind, MediaTime, Mid},
    net::{Protocol, Receive},
};
use std::{
    mem::MaybeUninit,
    net::{Ipv4Addr, SocketAddr, UdpSocket},
    ptr,
};

const BARS: &[u8] = include_bytes!("../../../../WindowsVerification/Fixtures/bars-320x180.h264");

struct Peer {
    client: MediaSession,
    sender: Rtc,
    socket: UdpSocket,
    destination: SocketAddr,
    connected: bool,
    video: Option<Mid>,
    audio: Option<Mid>,
    input: Option<ChannelId>,
    reports: u32,
    picture: Arc<[u8]>,
    tone: Arc<[u8]>,
    decoder: AudioEngine,
    heard: u64,
    video_sent: u64,
    audio_sent: u64,
    next_video: Instant,
    next_audio: Instant,
}

impl Peer {
    fn new(generation: u64, late_chat: bool) -> Self {
        let client = MediaSession::create(
            ArSessionConfig {
                struct_size: size_of::<ArSessionConfig>() as u32,
                abi_version: AR_MEDIA_ABI_VERSION,
                generation,
                stream_buffer_ms: 25,
                decoder_preference: 2,
                width: 320,
                height: 180,
                loopback_only: 1,
                ..Default::default()
            },
            ArSessionCallbacks {
                struct_size: size_of::<ArSessionCallbacks>() as u32,
                ..Default::default()
            },
        )
        .unwrap();
        client.set_volume(0, true).unwrap();
        let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        socket.set_nonblocking(true).unwrap();
        let local = socket.local_addr().unwrap();
        let mut config = Rtc::builder().clear_codecs().enable_opus(true, false);
        config
            .codec_config()
            .add_h264(96.into(), Some(97.into()), true, 0x42e02a);
        let mut sender = config.build(Instant::now());
        sender.add_local_candidate(Candidate::host(local, "udp").unwrap());
        let ice = client.local_candidates_text();
        let candidate = Candidate::from_sdp_string(ice.trim()).unwrap();
        let destination = candidate.addr();
        assert_eq!(destination.ip(), Ipv4Addr::LOCALHOST);
        sender.add_remote_candidate(candidate);
        // Like the native late-chat ABI check, constrain only the synthetic
        // answerer's initial audio direction. Its first answer is send-only.
        let initial = if late_chat {
            assert!(client.offer_sdp().contains("a=sendrecv"));
            client.offer_sdp().replacen("a=sendrecv", "a=recvonly", 1)
        } else {
            client.offer_sdp().to_owned()
        };
        let offer = SdpOffer::from_sdp_string(&initial).unwrap();
        let answer = sender
            .sdp_api()
            .accept_offer(offer)
            .unwrap()
            .to_sdp_string();
        client.accept_answer(&answer).unwrap();
        client
            .add_remote_ice(
                &format!(
                    "candidate:2 1 UDP 2130706431 127.0.0.1 {} typ host",
                    local.port()
                ),
                "",
            )
            .unwrap();

        let mut encoder = AudioEngine::new(false, false).unwrap();
        let samples: Vec<_> = (0..OPUS_FRAME_SAMPLES * 3)
            .map(|i| (i as f32 * 600.0 * std::f32::consts::TAU / SAMPLE_RATE as f32).sin() * 0.5)
            .collect();
        assert_eq!(encoder.push_voice_pcm(&samples), samples.len());
        let tone = encoder.encode_voice_packets().pop().unwrap().into();
        let now = Instant::now();
        Self {
            client,
            sender,
            socket,
            destination,
            connected: false,
            video: None,
            audio: None,
            input: None,
            reports: 0,
            picture: BARS.into(),
            tone,
            decoder: encoder,
            heard: 0,
            video_sent: 0,
            audio_sent: 0,
            next_video: now,
            next_audio: now,
        }
    }

    fn route(&self, generation: u64, mode: u32) -> i32 {
        let mut status = MaybeUninit::<MediaAudioStatus>::uninit();
        // SAFETY: This test owns client through the synchronous call. Only a weak
        // reference to the audio link is retained. No raw handle escapes.
        unsafe {
            ar_audio_route_v1(
                ptr::from_ref(&self.client).cast_mut().cast(),
                generation,
                mode,
                status.as_mut_ptr(),
                size_of::<MediaAudioStatus>(),
            )
        }
    }

    fn pump(&mut self) {
        let mut buffer = [0; 2048];
        while let Ok((n, from)) = self.socket.recv_from(&mut buffer) {
            assert_eq!(from, self.destination);
            self.sender
                .handle_input(Input::Receive(
                    Instant::now(),
                    Receive {
                        proto: Protocol::Udp,
                        source: from,
                        destination: self.socket.local_addr().unwrap(),
                        contents: buffer[..n].try_into().unwrap(),
                    },
                ))
                .unwrap();
        }
        let now = Instant::now();
        self.sender.handle_input(Input::Timeout(now)).unwrap();
        if self.connected {
            if let Some(mid) = self.video
                && now >= self.next_video
            {
                self.video_sent += 1;
                self.sender
                    .writer(mid)
                    .unwrap()
                    .write(
                        96.into(),
                        now,
                        MediaTime::new(self.video_sent * 3000, Frequency::NINETY_KHZ),
                        self.picture.clone(),
                    )
                    .unwrap();
                self.next_video = now + Duration::from_millis(33);
            }
            if let Some(mid) = self.audio
                && now >= self.next_audio
            {
                self.audio_sent += 1;
                self.sender
                    .writer(mid)
                    .unwrap()
                    .write(
                        111.into(),
                        now,
                        MediaTime::new(
                            self.audio_sent * OPUS_FRAME_SAMPLES as u64,
                            Frequency::FORTY_EIGHT_KHZ,
                        ),
                        self.tone.clone(),
                    )
                    .unwrap();
                self.next_audio = now + Duration::from_millis(20);
            }
        }
        loop {
            match self.sender.poll_output().unwrap() {
                Output::Transmit(tx) => {
                    assert_eq!(tx.destination, self.destination);
                    self.socket.send_to(&tx.contents, tx.destination).unwrap();
                }
                Output::Event(Event::Connected) => self.connected = true,
                Output::Event(Event::ChannelOpen(id, name)) if name == "input" => {
                    self.input = Some(id);
                }
                Output::Event(Event::ChannelData(packet)) if Some(packet.id) == self.input => {
                    assert!(packet.binary);
                    match packet.data.as_slice() {
                        [8, 0, ..] if packet.data.len() == 15 => {}
                        [2, 0, ..] if packet.data.len() == 38 => self.reports += 1,
                        _ => panic!("unexpected controller frame"),
                    }
                }
                Output::Event(Event::MediaAdded(track)) => match track.kind {
                    MediaKind::Video => self.video = Some(track.mid),
                    MediaKind::Audio => self.audio = Some(track.mid),
                },
                Output::Event(Event::MediaData(data)) => {
                    assert_eq!(Some(data.mid), self.audio);
                    assert_eq!(data.pt, 111.into());
                    assert_eq!(self.decoder.decode_opus(&data.data), OPUS_FRAME_SAMPLES);
                    self.heard += 1;
                }
                Output::Timeout(_) => break,
                _ => {}
            }
        }
    }

    fn disconnect_input(&mut self) {
        let old = self.client.controller.attach().unwrap();
        assert!(self.client.controller.attach().is_none());
        self.client.controller.detach(old);
        let lease = self.client.controller.attach().unwrap();
        assert!(
            !self
                .client
                .controller
                .submit(old, Default::default(), qpc_now())
        );
        assert!(
            self.client
                .controller
                .submit(lease, Default::default(), qpc_now())
        );
        self.client.wake();
        self.wait("single active writer", |p| (p.reports == 1).then_some(()));
        self.sender
            .direct_api()
            .close_data_channel(self.input.unwrap());
        let deadline = Instant::now() + Duration::from_secs(5);
        while self.client.telemetry().peer_state < 3 {
            assert!(Instant::now() < deadline, "input close did not propagate");
            self.pump();
            thread::sleep(Duration::from_millis(3));
        }
        assert_eq!(self.client.telemetry().peer_state, 6);
        assert_eq!(self.client.telemetry().channel_open_mask, 0);
        assert!(!self.client.controller.current(lease));
        assert!(
            !self
                .client
                .controller
                .submit(lease, Default::default(), qpc_now())
        );
        assert_eq!(self.reports, 1);
    }

    fn wait<T>(&mut self, stage: &str, mut read: impl FnMut(&Peer) -> Option<T>) -> T {
        let deadline = Instant::now() + Duration::from_secs(12);
        loop {
            self.pump();
            if let Some(value) = read(self) {
                return value;
            }
            let stats = self.client.telemetry();
            assert!(
                stats.peer_state < 3 && Instant::now() < deadline,
                "{stage}: state {}, video {}/{} frames, audio {}/{} packets",
                stats.peer_state,
                stats.decoded_frames,
                self.video_sent,
                stats.audio_packets,
                self.audio_sent
            );
            thread::sleep(Duration::from_millis(3));
        }
    }
}

// Consume the same bounded inlets as the native file writers. Intentionally
// leave the output paths empty, since this check stops before file creation.
struct Recorder {
    job: Arc<Job>,
    guard: Option<tap::Guard>,
    rx: tap::Inlet,
}

impl Recorder {
    fn open(mode: u32, source: &Arc<State>, capture: &Arc<Capture>) -> Self {
        let job = Arc::new(Job {
            cfg: Config {
                ticket: u64::from(mode),
                mode,
                id: "in-memory-loopback".into(),
                root: PathBuf::new(),
                created: String::new(),
                gst: PathBuf::new(),
                hwnd: 0,
                pid: 0,
                title: "Synthetic bars".into(),
                encoding: "copy".into(),
                plugin: None,
                context: Value::Null,
                duration_ms: 0,
                bytes: 0,
            },
            manual: None,
            start: qpc_now(),
            source: Some(source.clone()),
            capture: (mode == CLIPS).then(|| capture.clone()),
            port: capture.port.clone(),
            stop: AtomicBool::new(false),
            counts: Default::default(),
            status: Default::default(),
        });
        let (sink, rx) = tap::open(&job);
        let slot = index(mode).unwrap();
        let mut guard = job.port.recordings.attach(slot, &sink).unwrap();
        guard.link(&source.recordings, slot, &sink).unwrap();
        Self {
            job,
            guard: Some(guard),
            rx,
        }
    }

    fn packet(&self) -> Option<(u64, Arc<crate::video::Picture>)> {
        while let Ok(entry) = self.rx.try_recv() {
            match entry.item {
                tap::Item::Packet(pic, serial) => {
                    assert!(pic.au.idr && pic.au.annex_b.starts_with(&[0, 0, 0, 1]));
                    assert!(pic.timing.exit_qpc >= self.job.start);
                    return Some((serial, pic));
                }
                tap::Item::Decision(_, _) if self.job.cfg.mode == CLIPS => {}
                _ => panic!("unexpected recording input"),
            }
        }
        None
    }

    fn close(&mut self) {
        self.job.pause();
        self.guard.take();
        // An in-flight producer may still own the sink. Allow that last
        // reservation to retire, but fail if a stale producer keeps it alive.
        loop {
            match self.rx.recv_timeout(Duration::from_secs(1)) {
                Ok(_) => {}
                Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => break,
                Err(_) => panic!("recorder inlet was still active after close"),
            }
        }
        assert_eq!(self.job.counts.queued.load(Acquire), 0);
        assert_eq!(self.job.counts.memory.load(Acquire), 0);
    }
}

fn check_frame(frame: &Frame) {
    assert!(frame.meta.valid());
    assert_eq!(
        (frame.meta.width, frame.meta.height, frame.meta.backend),
        (320, 180, 3)
    );
    assert_eq!(frame.pixels.len(), 320 * 180 * 4);
    assert!(
        frame.pixels[..320 * 4]
            .chunks_exact(4)
            .any(|px| px[..3] != frame.pixels[..3])
    );
}

fn check_caption(packet: &CaptionPacket, outbound: bool) {
    assert!(packet.generation > 0);
    assert_eq!(packet.outbound, outbound);
    assert_eq!(packet.len, 320);
    assert_eq!(packet.end - packet.first, (qpc_frequency() + 25) / 50);
    assert!(
        packet.pcm[..packet.len]
            .iter()
            .any(|sample| sample.unsigned_abs() > 500)
    );
}

fn check_voice(peer: &mut Peer, captions: &Subscription, incoming: u64) {
    const BLOCKS: u64 = 30;
    let offer = peer.client.create_voice_offer().unwrap();
    assert!(offer.contains("m=audio") && offer.contains("a=sendrecv"));
    assert_eq!(peer.client.create_voice_offer().unwrap(), offer);
    let answer = peer
        .sender
        .sdp_api()
        .accept_offer(SdpOffer::from_sdp_string(&offer).unwrap())
        .unwrap()
        .to_sdp_string();
    peer.client.accept_answer(&answer).unwrap();
    assert!(peer.client.create_voice_offer().unwrap().is_empty());
    peer.client.allow_voice(true).unwrap();
    // A managed writer cannot compete with the native route, even after consent.
    assert_eq!(
        peer.client
            .send_voice_pcm(&[0.0; OPUS_FRAME_SAMPLES], 60)
            .unwrap_err()
            .0,
        AR_ERR_STATE
    );
    thread::scope(|scope| {
        let player = scope.spawn(|| {
            let _apartment = crate::platform::Apartment::mta().unwrap();
            let pcm: Vec<_> = (0..OPUS_FRAME_SAMPLES * BLOCKS as usize)
                .map(|i| {
                    (i as f32 * 1000.0 * std::f32::consts::TAU / SAMPLE_RATE as f32).sin() * 0.5
                })
                .collect();
            crate::audio::playback::play(&pcm, "xbox", "", || false)
        });
        peer.wait("start of Xbox clip", |p| {
            (p.heard >= 2 || player.is_finished()).then_some(())
        });
        assert!(
            !player.is_finished(),
            "Xbox playback ended before its first packets arrived"
        );
        let second = scope.spawn(|| {
            let _apartment = crate::platform::Apartment::mta().unwrap();
            crate::audio::playback::play(&[0.0; OPUS_FRAME_SAMPLES], "xbox", "", || false)
        });
        peer.wait("native Xbox clip", |_| {
            (player.is_finished() && second.is_finished()).then_some(())
        });
        player.join().unwrap().unwrap();
        assert_eq!(
            second.join().unwrap().unwrap_err(),
            "The Xbox voice route is already in use."
        );
    });
    peer.wait("received Opus clip", |p| {
        (p.heard >= BLOCKS && p.client.telemetry().voice_packets_sent >= BLOCKS).then_some(())
    });
    peer.client.allow_voice(false).unwrap();
    assert_eq!(peer.heard, BLOCKS);
    assert_eq!(peer.client.telemetry().voice_packets_sent, BLOCKS);
    let mut references = 0;
    let mut last_end = 0;
    let mut game = 0;
    peer.wait("distinct outbound caption reference", |_| {
        while let Some(packet) = captions.pop().unwrap() {
            if packet.outbound {
                check_caption(&packet, true);
                assert_ne!(packet.generation, incoming);
                assert!(packet.first >= last_end);
                last_end = packet.end;
                references += 1;
            } else {
                assert_eq!(packet.generation, incoming);
                game += 1;
            }
        }
        (references >= BLOCKS && game > 0).then_some(())
    });
    assert_eq!(references, BLOCKS);
}

#[test]
#[ignore = "needs Windows H.264 software decode and headless D3D12, run serially"]
fn native_media_subscribers_recover_after_pressure() {
    let mut peer = Peer::new(41, true);
    let (port, _commands) = Port::create(41).unwrap();
    let source = peer.client.video.clone();
    let capture = Capture::new(port.clone(), None, false, true).unwrap();
    let pictures = source.subscribe().unwrap();
    assert!(
        source.subscribe().is_none(),
        "a second reader acquired the same output"
    );
    let worker = capture.spawn(Target::Direct(pictures.clone())).unwrap();
    let mut game = Recorder::open(GAME, &source, &capture);
    let mut diagnostics = Recorder::open(CLIPS, &source, &capture);
    let captions = Subscription::open(Source::Xbox).unwrap();
    assert!(Subscription::open(Source::Xbox).is_err());
    assert_eq!(peer.route(42, 1), AR_ERR_STATE);
    assert_eq!(peer.route(41, 1), AR_OK);

    let visual = Latest::new().unwrap();
    capture.request_caption(&visual);
    let preview = peer.wait("caption image", |_| visual.take());
    check_frame(&preview);
    let first = peer.wait("Xbox caption PCM", |_| captions.pop().unwrap());
    check_caption(&first, false);
    let a = peer.wait("whole game", |_| game.packet());
    let b = peer.wait("diagnostics", |_| diagnostics.packet());
    assert_eq!(a.0, b.0);
    assert!(
        Arc::ptr_eq(&a.1, &b.1),
        "the encoded taps must share the immutable access unit"
    );
    drop((a, b, preview));

    // Pin the six immutable readback slots like a stalled analysis pipeline.
    let mut held = Vec::new();
    for _ in 0..6 {
        let frame = peer.wait("acquire distinct capture slot", |_| capture.frames.take());
        check_frame(&frame);
        held.push(frame);
    }
    let last = held.last().unwrap().meta.sequence;
    let lost = capture.dropped.load(Acquire);
    let decoded = peer.client.telemetry().decoded_frames;
    peer.wait("stalled capture", |s| {
        (capture.dropped.load(Acquire) >= lost + 3 && s.client.telemetry().decoded_frames > decoded)
            .then_some(())
    });
    assert_eq!(held.last().unwrap().meta.sequence, last);
    assert!(capture.frames.take().is_none());
    drop(held);
    let restored = peer.wait("capture recovery", |_| capture.frames.take());
    assert!(restored.meta.sequence >= last + 4);
    check_frame(&restored);
    drop(restored);

    // Fill only the diagnostic queue using its own event producer. Game
    // recording must keep receiving access units while diagnostics reports loss.
    for _ in 0..1025 {
        port.recordings.decision(qpc_now(), true);
    }
    let counts = &diagnostics.job.counts;
    assert_eq!(counts.queued.load(Acquire), 1024);
    assert!(counts.events.load(Acquire) > 0);
    let since = qpc_now();
    peer.wait("diagnostic pressure", |_| {
        (counts.packets.load(Acquire) > 0 && counts.idr.load(Acquire)).then_some(())
    });
    peer.wait("isolated game tap", |_| {
        game.packet().filter(|(_, pic)| pic.timing.exit_qpc > since)
    });
    assert_eq!(game.job.counts.packets.load(Acquire), 0);
    let resumed = qpc_now();
    peer.wait("fresh diagnostic IDR", |_| {
        diagnostics
            .packet()
            .filter(|(_, pic)| pic.timing.exit_qpc > resumed)
    });
    let dropped = counts.packets.load(Acquire);
    diagnostics.close();

    // Leave the caption reader idle for longer than its bounded queue. Video
    // and the remaining recording must progress while old audio expires.
    let stats = peer.client.telemetry();
    let lost = captions.lost();
    peer.wait("caption pressure", |s| {
        (s.client.telemetry().audio_packets >= stats.audio_packets + 140).then_some(())
    });
    assert!(captions.lost() >= lost + 12);
    assert!(capture.frames.lost.load(Acquire) > 0);
    assert!(peer.client.telemetry().decoded_frames > stats.decoded_frames);
    assert!(diagnostics.packet().is_none());
    let resumed = qpc_now();
    let packet = peer.wait("fresh caption after pressure", |_| {
        while let Some(p) = captions.pop().unwrap() {
            if p.first >= resumed {
                return Some(p);
            }
        }
        None
    });
    check_caption(&packet, false);
    assert_eq!(first.generation, packet.generation);
    assert!(packet.first > first.end);
    peer.wait("fresh game IDR", |_| {
        game.packet()
            .filter(|(_, pic)| pic.timing.exit_qpc >= resumed)
    });
    assert_eq!(game.job.counts.packets.load(Acquire), 0);

    // Detach from the live session. Its decoder still runs, but no new
    // source audio may be delivered to the selected Xbox tap.
    assert_eq!(peer.route(41, 2), AR_OK);
    let until = peer.client.telemetry().audio_packets + 4;
    peer.wait("detach fence", |s| {
        (s.client.telemetry().audio_packets >= until).then_some(())
    });
    while captions.pop().unwrap().is_some() {}
    peer.wait("detached source", |s| {
        (s.client.telemetry().audio_packets >= until + 5).then_some(())
    });
    assert!(captions.pop().unwrap().is_none());
    assert_eq!(peer.route(41, 1), AR_OK);
    check_caption(
        &peer.wait("reattach source", |_| captions.pop().unwrap()),
        false,
    );
    check_voice(&mut peer, &captions, first.generation);

    let total = peer.client.telemetry();
    peer.disconnect_input();
    peer.client.shutdown_and_join();
    worker.join().unwrap();
    assert!(pictures.closed() && capture.frames.closed() && source.subscribe().is_none());
    assert_eq!(game.job.reason(), Some(ENDED));
    game.close();
    port.shutdown();
    assert_eq!(peer.route(41, 1), AR_ERR_STATE);
    while captions.pop().unwrap().is_some() {}
    let mut replacement = Peer::new(42, false);
    assert_eq!(replacement.route(42, 1), AR_OK);
    let fresh = replacement.wait("replacement generation", |_| captions.pop().unwrap());
    check_caption(&fresh, false);
    assert_ne!(fresh.generation, first.generation);
    replacement.client.shutdown_and_join();
    println!(
        "native subscriber recovery decoded={} audio={} voice={} capture_drops={} diagnostic_drops={} caption_drops={}",
        total.decoded_frames,
        total.audio_packets,
        peer.heard,
        capture.dropped.load(Acquire),
        dropped,
        captions.lost()
    );
}
