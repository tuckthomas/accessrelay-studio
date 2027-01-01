use std::{
    ffi::c_void,
    net::UdpSocket,
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};

use access_relay_transport::str0m::{
    Event, Input, Output,
    net::{Protocol, Receive},
};

use crate::{
    abi::*,
    audio::{AudioEngine, OPUS_FRAME_SAMPLES, SAMPLE_RATE},
    d3d12,
    decode,
};

#[test]
fn abi_info_and_qpc_frequency() {
    let mut info = ArMediaAbiInfo::default();
    assert_eq!(ar_media_abi_info(&mut info), AR_OK);
    assert_eq!(info.abi_version, AR_MEDIA_ABI_VERSION);
    assert_eq!(info.struct_size_config as usize, size_of::<ArSessionConfig>());
    assert_eq!(info.struct_size_callbacks as usize, size_of::<ArSessionCallbacks>());
    assert_eq!(info.struct_size_telemetry as usize, size_of::<ArMediaTelemetry>());
    assert_eq!(info.struct_size_frame as usize, size_of::<ArVideoFrame>());
    assert!(info.qpc_frequency > 0);
}

#[test]
fn panic_guard_catches_unwind() {
    let rc = ffi_guard(|| panic!("simulated FFI panic"));
    assert_eq!(rc, AR_ERR_PANIC);
    let mut buf = [0u8; 256];
    let len = ar_media_last_error(buf.as_mut_ptr(), buf.len());
    let text = std::str::from_utf8(&buf[..len.min(buf.len())]).unwrap();
    assert!(text.contains("simulated FFI panic"), "unexpected error: {text}");
}

#[test]
fn invalid_handles_and_repeated_teardown_stress() {
    assert_eq!(ar_media_session_stop(std::ptr::null_mut()), AR_ERR_INVALID_ARG);
    assert_eq!(ar_media_session_destroy(std::ptr::null_mut()), AR_OK);

    let cfg = ArSessionConfig {
        struct_size: size_of::<ArSessionConfig>() as u32,
        abi_version: AR_MEDIA_ABI_VERSION,
        generation: 1,
        stream_buffer_ms: 25,
        loopback_only: 1,
        ..Default::default()
    };
    for generation in 1..=25u64 {
        let mut c = cfg;
        c.generation = generation;
        let mut handle: *mut c_void = std::ptr::null_mut();
        assert_eq!(ar_media_session_create(&c, std::ptr::null(), &mut handle), AR_OK);
        assert!(!handle.is_null());

        let mut offer = vec![0u8; 16_384];
        let mut offer_len = 0usize;
        assert_eq!(ar_media_session_get_offer(handle, offer.as_mut_ptr(), offer.len(), &mut offer_len), AR_OK);
        assert!(offer_len > 0);

        let mut cands = vec![0u8; 1024];
        let mut cands_len = 0usize;
        assert_eq!(ar_media_session_get_local_candidates(handle, cands.as_mut_ptr(), cands.len(), &mut cands_len), AR_OK);
        assert!(cands_len > 0);

        let mut tel = ArMediaTelemetry {
            struct_size: size_of::<ArMediaTelemetry>() as u32,
            ..Default::default()
        };
        assert_eq!(ar_media_session_telemetry(handle, &mut tel), AR_OK);
        assert_eq!(tel.generation, generation);
        if generation == 1 {
            verify_empty_observation(handle);
        }

        assert_eq!(ar_media_session_stop(handle), AR_OK);
        assert_eq!(ar_media_session_destroy(handle), AR_OK);
    }
}

fn verify_empty_observation(handle: *mut c_void) {
    use crate::clock::FrameTiming;
    let mut row = FrameTiming::default();
    let mut count = usize::MAX;
    let size = size_of::<FrameTiming>();
    for (ticks, capacity, stride) in [(-1, 1, size), (0, 0, size), (0, 1, size - 1), (0, 241, size)] {
        assert_eq!(
            ar_media_session_timings(handle, 0, ticks, &mut row, capacity, stride, &mut count),
            AR_ERR_INVALID_ARG
        );
    }
    for ticks in [0, 1] {
        assert_eq!(ar_media_session_timings(handle, 0, ticks, &mut row, 1, size, &mut count), AR_OK);
        assert_eq!(count, 0, "a missing decoder timestamp must have no timing row");
    }
    let mut frame = ArVideoFrame::default();
    let mut ticket: *const c_void = std::ptr::null();
    assert_eq!(ar_media_session_pull_frame(handle, 0, &mut frame, &mut ticket), AR_ERR_INVALID_ARG);
    frame.struct_size = size_of::<ArVideoFrame>() as u32;
    assert_eq!(ar_media_session_pull_frame(handle, 0, &mut frame, std::ptr::null_mut()), AR_ERR_INVALID_ARG);
    assert_eq!(ar_media_session_pull_frame(handle, 0, &mut frame, &mut ticket), AR_ERR_NOT_READY);
    assert!(ticket.is_null() && frame.d3d12_resource.is_null() && frame.d3d12_fence.is_null());
    let mut snapshot = 17;
    assert_eq!(ar_media_session_channel_v1(handle, 2, &mut snapshot), AR_ERR_INVALID_ARG);
    assert_eq!(snapshot, 17);
    assert_eq!(ar_media_session_channel_v1(handle, 1, &mut snapshot), AR_OK);
    assert_eq!(snapshot, 0);
}

#[test]
fn d3d12_hardware_and_warp_probe() {
    let (caps, tier) = d3d12::probe_capabilities();
    assert_ne!(caps & AR_CAP_WARP_AVAILABLE, 0, "WARP D3D12 adapter should be available on Windows");
    assert!(tier >= 1 && tier <= 3);
    let warp_presenter = d3d12::D3D12Presenter::create(320, 180, false, false, true)
        .expect("WARP D3D12Presenter should initialize");
    assert_eq!(warp_presenter.width, 320);
    if caps & AR_CAP_D3D12_AVAILABLE != 0 {
        let hw = d3d12::D3D12Presenter::create(320, 180, false, true, false)
            .expect("Hardware D3D12Presenter should initialize");
        assert_eq!(hw.height, 180);
    }
}

#[test]
fn ffi_two_peer_udp_loopback_sctp_and_controller() {
    channel_loopback(false);
}

#[test]
fn native_channel_snapshot_and_controller_announcement() {
    channel_loopback(true);
}

fn channel_loopback(native: bool) {
    let received: Arc<Mutex<Vec<(u32, Vec<u8>)>>> = Arc::new(Mutex::new(Vec::new()));
    let ctx_ptr = Arc::into_raw(Arc::clone(&received)) as *mut c_void;
    extern "C" fn on_msg(ctx: *mut c_void, _gen: u64, kind: u32, data: *const u8, len: usize) {
        let store = unsafe { &*(ctx as *const Mutex<Vec<(u32, Vec<u8>)>>) };
        let bytes = unsafe { std::slice::from_raw_parts(data, len) }.to_vec();
        if let Ok(mut g) = store.lock() {
            g.push((kind, bytes));
        }
    }

    let cfg = ArSessionConfig {
        struct_size: size_of::<ArSessionConfig>() as u32,
        abi_version: AR_MEDIA_ABI_VERSION,
        generation: 42,
        stream_buffer_ms: 25,
        loopback_only: 1,
        ..Default::default()
    };
    let cbs = ArSessionCallbacks {
        struct_size: size_of::<ArSessionCallbacks>() as u32,
        ctx: ctx_ptr,
        on_channel_message: if native { None } else { Some(on_msg) },
        ..Default::default()
    };

    let mut handle: *mut c_void = std::ptr::null_mut();
    assert_eq!(ar_media_session_create(&cfg, &cbs, &mut handle), AR_OK);

    // Build peer 2 (answerer) using Codex's access-relay-transport str0m API
    let remote_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
    remote_sock.set_nonblocking(true).unwrap();
    let remote_addr = remote_sock.local_addr().unwrap();

    let mut offer_buf = vec![0u8; 32_768];
    let mut offer_len = 0usize;
    assert_eq!(ar_media_session_get_offer(handle, offer_buf.as_mut_ptr(), offer_buf.len(), &mut offer_len), AR_OK);
    let offer_sdp = std::str::from_utf8(&offer_buf[..offer_len]).unwrap().to_string();

    let mut cands_buf = vec![0u8; 2048];
    let mut cands_len = 0usize;
    assert_eq!(ar_media_session_get_local_candidates(handle, cands_buf.as_mut_ptr(), cands_buf.len(), &mut cands_len), AR_OK);
    let local_cands = std::str::from_utf8(&cands_buf[..cands_len]).unwrap().to_string();

    let mut remote_rtc = access_relay_transport::str0m::Rtc::builder()
        .set_rtp_mode(true)
        .build(Instant::now());
    let cand = access_relay_transport::str0m::Candidate::host(remote_addr, "udp").unwrap();
    remote_rtc.add_local_candidate(cand);
    for line in local_cands.lines() {
        if let Ok(c) = access_relay_transport::str0m::Candidate::from_sdp_string(line) {
            remote_rtc.add_remote_candidate(c);
        }
    }
    let offer = access_relay_transport::str0m::change::SdpOffer::from_sdp_string(&offer_sdp).unwrap();
    let answer = remote_rtc.sdp_api().accept_offer(offer).unwrap();
    let answer_sdp = answer.to_sdp_string();

    assert_eq!(ar_media_session_accept_answer(handle, answer_sdp.as_ptr(), answer_sdp.len()), AR_OK);
    let remote_cand_line = format!("candidate:2 1 UDP 2130706431 {} {} typ host\r\n", remote_addr.ip(), remote_addr.port());
    assert_eq!(
        ar_media_session_add_remote_ice(handle, remote_cand_line.as_ptr(), remote_cand_line.len(), std::ptr::null(), 0),
        AR_OK
    );

    let mut rbuf = [0u8; 2048];
    let mut remote_input_id = None;
    let mut remote_message_id = None;
    let mut remote_got_report = false;
    let mut snapshot = 0;
    let mut sent_controller = false;
    let mut sent_hello = false;
    let mut remote_timeout: Option<Instant> = None;
    let deadline = Instant::now() + Duration::from_secs(6);
    while Instant::now() < deadline {
        let now = Instant::now();
        while let Ok((n, from)) = remote_sock.recv_from(&mut rbuf) {
            if let Ok(contents) = rbuf[..n].try_into() {
                let _ = remote_rtc.handle_input(Input::Receive(
                    now,
                    Receive { proto: Protocol::Udp, source: from, destination: remote_addr, contents },
                ));
            }
        }
        if remote_timeout.is_some_and(|d| Instant::now() >= d) {
            let _ = remote_rtc.handle_input(Input::Timeout(Instant::now()));
        }
        loop {
            match remote_rtc.poll_output().unwrap() {
                Output::Transmit(tx) => { let _ = remote_sock.send_to(&tx.contents, tx.destination); }
                Output::Event(Event::ChannelOpen(id, label)) => {
                    if label == "input" { remote_input_id = Some(id); }
                    if label == "message" { remote_message_id = Some(id); }
                }
                Output::Event(Event::ChannelData(cd)) => {
                    if cd.binary && cd.data.len() == 15 && cd.data[0] == 8 {
                        remote_got_report = true;
                    }
                }
                Output::Timeout(at) => {
                    remote_timeout = Some(at);
                    break;
                }
                _ => {}
            }
        }
        if !sent_hello && let Some(mid) = remote_message_id {
            if let Some(mut ch) = remote_rtc.channel(mid) {
                let _ = ch.write(false, b"{\"type\":\"HandshakeAck\"}");
                sent_hello = true;
            }
        }
        if !sent_controller && remote_input_id.is_some() {
            let mut probe = ArMediaTelemetry { struct_size: size_of::<ArMediaTelemetry>() as u32, ..Default::default() };
            if ar_media_session_telemetry(handle, &mut probe) == AR_OK
                && (probe.channel_open_mask & AR_CHANNEL_INPUT) != 0
            {
                let mut report = [0u8; 15];
                report[0] = 8;
                if native {
                    assert_eq!(ar_media_controller_idle_v1(handle, 0), AR_OK);
                    assert_eq!(ar_media_session_send_controller(handle, report.as_ptr(), report.len()), AR_ERR_STATE);
                } else {
                    assert_eq!(ar_media_session_send_controller(handle, report.as_ptr(), report.len()), AR_OK);
                }
                sent_controller = true;
            }
        }
        if native {
            assert_eq!(ar_media_session_channel_v1(handle, cfg.generation, &mut snapshot), AR_OK);
        }
        if remote_got_report && (snapshot & 1 != 0 || !received.lock().unwrap().is_empty()) {
            break;
        }
        std::thread::sleep(Duration::from_millis(5));
    }

    let mut tel = ArMediaTelemetry { struct_size: size_of::<ArMediaTelemetry>() as u32, ..Default::default() };
    assert_eq!(ar_media_session_telemetry(handle, &mut tel), AR_OK);
    assert_eq!(ar_media_session_destroy(handle), AR_OK);
    // Drop our leaked Arc clone after destroy has joined the worker thread.
    unsafe { drop(Arc::from_raw(ctx_ptr as *const Mutex<Vec<(u32, Vec<u8>)>>)) };

    let msgs = received.lock().unwrap();
    assert!(
        remote_got_report,
        "remote peer should receive 15-byte binary controller report (peer_state={}, ch_mask={}, accepted={}, rejected={}, msgs={})",
        tel.peer_state, tel.channel_open_mask, tel.accepted_writes, tel.rejected_writes, msgs.len()
    );
    assert!(tel.accepted_writes >= 1, "Rust transport should record accepted controller write");
    if native {
        assert_eq!(snapshot & 1, 1, "the native ACK must survive without a host callback");
        assert!(msgs.is_empty());
        return;
    }
    assert!(
        msgs.iter().any(|(k, b)| *k == AR_CHANNEL_MESSAGE && b == b"{\"type\":\"HandshakeAck\"}"),
        "host callback should receive HandshakeAck on message channel"
    );
}

#[test]
fn h264_hardware_dxva_to_d3d12_nv12_decode() {
    let fixture = include_bytes!("../../../WindowsVerification/Fixtures/bars-320x180.h264");
    let mut frame = ArVideoFrame::default();
    let rc = ar_media_decode_annex_b_test_tier(fixture.as_ptr(), fixture.len(), 1, &mut frame);
    assert_eq!(rc, AR_OK, "HW DXVA H.264 decode failed");
    assert_eq!(frame.decode_tier, decode::DecodeTier::D3D11Mft as u32);
    assert_eq!(frame.width, 320);
    assert_eq!(frame.height, 180);
    assert!(!frame.d3d12_resource.is_null());
    assert!(!frame.d3d12_fence.is_null());
    assert!(frame.fence_value > 0);
    unsafe {
        use windows::core::{IUnknown, Interface};
        drop(IUnknown::from_raw(frame.d3d12_resource));
        drop(IUnknown::from_raw(frame.d3d12_fence));
    }
}

#[test]
fn h264_software_mft_fallback_decode() {
    let fixture = include_bytes!("../../../WindowsVerification/Fixtures/bars-320x180.h264");
    let aus = decode::split_annex_b_aus(fixture);
    assert!(!aus.is_empty());
    let mut decoder = decode::H264Decoder::new(true).expect("SW MFT init");
    let mut non_zero_y = false;
    let mut last_dims = (0, 0);
    let mut observe = |f| {
        if let decode::DecodedFrame::CpuNv12 { y, width, height, .. } = f {
            last_dims = (width, height);
            non_zero_y |= y.iter().any(|&v| v > 16);
        }
    };
    for (i, (au, idr)) in aus.iter().enumerate() {
        for f in decoder.decode_au(au, (i as u32) * 1500, *idr, false, d3d12::qpc_now()).expect("SW decode") {
            observe(f);
        }
    }
    for f in decoder.flush(d3d12::qpc_now()).expect("SW drain") {
        observe(f);
    }
    assert_eq!(decoder.tier, decode::DecodeTier::Software);
    assert_eq!(last_dims, (320, 180));
    assert!(non_zero_y, "decoded NV12 Y plane should contain non-black bars");
}

#[test]
fn opus_encode_decode_roundtrip() {
    let mut audio = AudioEngine::new(false, false).expect("AudioEngine::new");
    let mut pcm = Vec::with_capacity(OPUS_FRAME_SAMPLES * 5);
    for n in 0..(OPUS_FRAME_SAMPLES * 5) {
        let t = n as f32 / SAMPLE_RATE as f32;
        pcm.push((2.0 * std::f32::consts::PI * 440.0 * t).sin() * 0.5);
    }
    assert_eq!(audio.push_voice_pcm(&pcm), pcm.len());
    let packets = audio.encode_voice_packets();
    assert_eq!(packets.len(), 5, "5 x 20ms frames should produce 5 Opus packets");
    let mut total_frames = 0usize;
    for pkt in &packets {
        assert!(!pkt.is_empty());
        total_frames += audio.decode_opus(pkt);
    }
    assert_eq!(total_frames, OPUS_FRAME_SAMPLES * 5);
}

#[test]
fn captions_receive_unattenuated_mono_at_zero_volume_and_mute() {
    static PCM: Mutex<Vec<i16>> = Mutex::new(Vec::new());
    extern "C" fn collect(ptr: *const i16, len: usize, _ticks: i64) {
        let samples = unsafe { std::slice::from_raw_parts(ptr, len) };
        PCM.lock().unwrap().extend_from_slice(samples);
    }
    let mut encoder = AudioEngine::new(false, false).unwrap();
    let tone: Vec<_> = (0..5 * OPUS_FRAME_SAMPLES)
        .map(|i| (i as f32 * 440.0 * std::f32::consts::TAU / SAMPLE_RATE as f32).sin() * 0.5)
        .collect();
    encoder.push_voice_pcm(&tone);
    let packets = encoder.encode_voice_packets();
    let capture = |percent: i32, muted: bool| {
        let mut audio = AudioEngine::new(false, false).unwrap();
        audio.captions.callback = Some(collect);
        audio.set_volume(percent, muted);
        for pkt in &packets {
            audio.decode_opus(pkt);
        }
        std::mem::take(&mut *PCM.lock().unwrap())
    };
    let normal = capture(100, false);
    assert_eq!(normal.len(), 1600);
    assert!(normal.iter().any(|&v| v > 8000));
    assert_eq!(normal, capture(0, false));
    assert_eq!(normal, capture(100, true));
}

#[test]
fn standalone_decoder_streaming_pts_roundtrip() {
    let fixture = include_bytes!("../../../WindowsVerification/Fixtures/bars-320x180.h264");
    let aus = decode::split_annex_b_aus(fixture);
    assert!(!aus.is_empty());

    let mut handle: *mut c_void = std::ptr::null_mut();
    assert_eq!(ar_media_decoder_create(0, &mut handle), AR_OK);
    assert!(!handle.is_null());

    let mut got_frames = 0usize;
    let mut matched_pts = false;
    for (i, (au, is_idr)) in aus.iter().enumerate() {
        let pts_ns = ((i as i64) + 1) * 16_666_600;
        let mut frame = ArVideoFrame::default();
        let rc = ar_media_decoder_submit(
            handle, au.as_ptr(), au.len(), pts_ns, u8::from(*is_idr), 0, &mut frame,
        );
        if rc == AR_OK {
            got_frames += 1;
            assert_eq!(frame.width, 320);
            assert_eq!(frame.height, 180);
            if frame.pts_ns >= 16_666_600 { matched_pts = true; }
            unsafe {
                use windows::core::{IUnknown, Interface};
                drop(IUnknown::from_raw(frame.d3d12_resource));
                drop(IUnknown::from_raw(frame.d3d12_fence));
            }
        }
    }
    // Drain end-of-stream frames
    for _ in 0..8 {
        let mut frame = ArVideoFrame::default();
        if ar_media_decoder_submit(handle, std::ptr::null(), 0, 0, 0, 0, &mut frame) != AR_OK {
            break;
        }
        got_frames += 1;
        unsafe {
            use windows::core::{IUnknown, Interface};
            drop(IUnknown::from_raw(frame.d3d12_resource));
            drop(IUnknown::from_raw(frame.d3d12_fence));
        }
    }
    assert_eq!(ar_media_decoder_destroy(handle), AR_OK);
    assert!(got_frames > 0, "streaming decoder should emit decoded frames");
    assert!(matched_pts, "streaming decoder should preserve input PTS");
}

#[test]
fn outbound_voice_opus_rtp_loopback() {
    voice_loopback(false);
}

#[test]
fn outbound_voice_after_late_permission() {
    voice_loopback(true);
}

fn voice_loopback(late: bool) {
    let cfg = ArSessionConfig {
        struct_size: size_of::<ArSessionConfig>() as u32,
        abi_version: AR_MEDIA_ABI_VERSION,
        generation: 77,
        stream_buffer_ms: 25,
        loopback_only: 1,
        ..Default::default()
    };
    let mut handle: *mut c_void = std::ptr::null_mut();
    assert_eq!(ar_media_session_create(&cfg, std::ptr::null(), &mut handle), AR_OK);

    let remote_sock = UdpSocket::bind("127.0.0.1:0").unwrap();
    remote_sock.set_nonblocking(true).unwrap();
    let remote_addr = remote_sock.local_addr().unwrap();

    let mut offer_buf = vec![0u8; 32_768];
    let mut offer_len = 0usize;
    assert_eq!(ar_media_session_get_offer(handle, offer_buf.as_mut_ptr(), offer_buf.len(), &mut offer_len), AR_OK);
    let offer_sdp = std::str::from_utf8(&offer_buf[..offer_len]).unwrap().to_string();

    let mut cands_buf = vec![0u8; 2048];
    let mut cands_len = 0usize;
    assert_eq!(ar_media_session_get_local_candidates(handle, cands_buf.as_mut_ptr(), cands_buf.len(), &mut cands_len), AR_OK);
    let local_cands = std::str::from_utf8(&cands_buf[..cands_len]).unwrap().to_string();

    let mut remote_rtc = access_relay_transport::str0m::Rtc::builder()
        .set_rtp_mode(true)
        .build(Instant::now());
    let cand = access_relay_transport::str0m::Candidate::host(remote_addr, "udp").unwrap();
    remote_rtc.add_local_candidate(cand);
    for line in local_cands.lines() {
        if let Ok(c) = access_relay_transport::str0m::Candidate::from_sdp_string(line) {
            remote_rtc.add_remote_candidate(c);
        }
    }
    // The second peer starts send-only in the late-chat case. Present a
    // receive-only initial audio direction to its local answer generator.
    let initial = if late {
        assert!(offer_sdp.contains("a=sendrecv"));
        offer_sdp.replacen("a=sendrecv", "a=recvonly", 1)
    } else {
        offer_sdp
    };
    let offer = access_relay_transport::str0m::change::SdpOffer::from_sdp_string(&initial).unwrap();
    let answer = remote_rtc.sdp_api().accept_offer(offer).unwrap();
    let answer_sdp = answer.to_sdp_string();

    assert_eq!(ar_media_session_accept_answer(handle, answer_sdp.as_ptr(), answer_sdp.len()), AR_OK);
    let remote_cand_line = format!("candidate:2 1 UDP 2130706431 {} {} typ host\r\n", remote_addr.ip(), remote_addr.port());
    assert_eq!(
        ar_media_session_add_remote_ice(handle, remote_cand_line.as_ptr(), remote_cand_line.len(), std::ptr::null(), 0),
        AR_OK
    );

    let mut pcm = Vec::with_capacity(OPUS_FRAME_SAMPLES * 3);
    for n in 0..(OPUS_FRAME_SAMPLES * 3) {
        let t = n as f32 / SAMPLE_RATE as f32;
        pcm.push((2.0 * std::f32::consts::PI * 440.0 * t).sin() * 0.4);
    }

    let mut rbuf = [0u8; 2048];
    let mut remote_opus_packets = 0usize;
    let mut voice_sent = false;
    let mut remote_timeout: Option<Instant> = None;
    let deadline = Instant::now() + Duration::from_secs(6);
    while Instant::now() < deadline {
        let now = Instant::now();
        while let Ok((n, from)) = remote_sock.recv_from(&mut rbuf) {
            if let Ok(contents) = rbuf[..n].try_into() {
                let _ = remote_rtc.handle_input(Input::Receive(
                    now,
                    Receive { proto: Protocol::Udp, source: from, destination: remote_addr, contents },
                ));
                // Drain after every UDP packet: str0m rtp_mode stores only one pending_packet slot.
                loop {
                    match remote_rtc.poll_output().unwrap() {
                        Output::Transmit(tx) => { let _ = remote_sock.send_to(&tx.contents, tx.destination); }
                        Output::Event(Event::RtpPacket(p)) if *p.header.payload_type == 111 => {
                            if !p.payload.is_empty() {
                                remote_opus_packets += 1;
                            }
                        }
                        Output::Timeout(at) => {
                            remote_timeout = Some(at);
                            break;
                        }
                        _ => {}
                    }
                }
            }
        }
        if remote_timeout.is_some_and(|d| Instant::now() >= d) {
            let _ = remote_rtc.handle_input(Input::Timeout(Instant::now()));
        }
        loop {
            match remote_rtc.poll_output().unwrap() {
                Output::Transmit(tx) => { let _ = remote_sock.send_to(&tx.contents, tx.destination); }
                Output::Event(Event::RtpPacket(p)) if *p.header.payload_type == 111 => {
                    if !p.payload.is_empty() {
                        remote_opus_packets += 1;
                    }
                }
                Output::Timeout(at) => {
                    remote_timeout = Some(at);
                    break;
                }
                _ => {}
            }
        }
        if !voice_sent {
            let mut probe = ArMediaTelemetry { struct_size: size_of::<ArMediaTelemetry>() as u32, ..Default::default() };
            if ar_media_session_telemetry(handle, &mut probe) == AR_OK && probe.peer_state == 2 {
                // Verify mid-session voice offer and AllowVoice gate before transmitting Opus RTP.
                let mut voffer = vec![0u8; 32_768];
                let mut voffer_len = 0usize;
                assert_eq!(ar_media_session_create_voice_offer(handle, voffer.as_mut_ptr(), voffer.len(), &mut voffer_len), AR_OK);
                let voffer_sdp = std::str::from_utf8(&voffer[..voffer_len]).unwrap();
                assert_eq!(ar_media_session_send_voice_pcm(handle, pcm.as_ptr(), pcm.len(), 20), AR_ERR_STATE);
                if late {
                    assert!(voffer_sdp.contains("m=audio") && voffer_sdp.contains("a=sendrecv"));
                    // A signaling retry must resend the same offer without an ICE restart.
                    let mut retry = vec![0u8; 32_768];
                    let mut n = 0;
                    assert_eq!(ar_media_session_create_voice_offer(handle, retry.as_mut_ptr(), retry.len(), &mut n), AR_OK);
                    assert_eq!(&retry[..n], voffer_sdp.as_bytes());
                    let offer = access_relay_transport::str0m::change::SdpOffer::from_sdp_string(voffer_sdp).unwrap();
                    let answer = remote_rtc.sdp_api().accept_offer(offer).unwrap().to_sdp_string();
                    assert_eq!(ar_media_session_accept_answer(handle, answer.as_ptr(), answer.len()), AR_OK);
                } else {
                    assert!(voffer_sdp.is_empty(), "already negotiated chat must reuse the accepted audio track");
                }
                let mut unused = usize::MAX;
                assert_eq!(ar_media_session_create_voice_offer(handle, voffer.as_mut_ptr(), voffer.len(), &mut unused), AR_OK);
                assert_eq!(unused, 0, "no outstanding voice change after an accepted answer");
                assert_eq!(ar_media_session_allow_voice(handle, 1), AR_OK);
                assert_eq!(ar_media_session_send_voice_pcm(handle, pcm.as_ptr(), pcm.len(), 20), AR_OK);
                voice_sent = true;
            }
        }
        if remote_opus_packets >= 3 {
            break;
        }
        std::thread::sleep(Duration::from_millis(5));
    }

    assert_eq!(ar_media_session_destroy(handle), AR_OK);
    assert!(
        remote_opus_packets >= 3,
        "expected >= 3 outbound Opus RTP packets over str0m loopback, got {remote_opus_packets}"
    );
}

#[test]
fn sps_rewrite_xbox_main51_and_reorder() {
    use crate::sps::{BitWriter, ebsp_from_rbsp, parse_sps, rewrite_sps_low_latency};

    // 1. Real fixture SPS should parse cleanly and guarantee reorder=0, capacity>=2.
    let fixture = include_bytes!("../../../WindowsVerification/Fixtures/bars-320x180.h264");
    let (rewritten, info) = rewrite_sps_low_latency(fixture);
    let info = info.expect("fixture should expose SPS");
    assert_eq!(info.width, 320);
    assert_eq!(info.height, 180);
    assert_eq!(info.max_num_reorder_frames, 0);
    assert!(info.max_dec_frame_buffering >= 2);
    assert!(!rewritten.is_empty());

    // 2. Synthetic Xbox-style Main@5.1 SPS with max_num_reorder_frames=2, capacity=1 -> patched to 0 / 2.
    let mut w = BitWriter::new();
    w.write_bits(77, 8); // Main profile
    w.write_bits(0, 8);  // constraint flags
    w.write_bits(51, 8); // level 5.1
    w.write_ue(0);       // sps_id
    w.write_ue(0);       // log2_max_frame_num_minus4
    w.write_ue(2);       // poc_type = 2
    w.write_ue(1);       // max_num_ref_frames = 1
    w.write_flag(false); // gaps_in_frame_num_allowed
    w.write_ue(159);     // width_mbs = 160 (2560)
    w.write_ue(89);      // height_mbs = 90 (1440)
    w.write_flag(true);  // frame_mbs_only_flag = 1
    w.write_flag(true);  // direct_8x8_inference_flag = 1
    w.write_flag(false); // frame_cropping_flag = 0
    w.write_flag(true);  // vui_parameters_present_flag = 1
    for _ in 0..8 { w.write_flag(false); } // aspect..pic_struct = 0
    w.write_flag(true);  // bitstream_restriction_flag = 1
    w.write_flag(true);  // mv_over_pic_boundaries
    w.write_ue(0);       // max_bytes_per_pic_denom
    w.write_ue(0);       // max_bits_per_mb_denom
    w.write_ue(16);      // log2_max_mv_h
    w.write_ue(16);      // log2_max_mv_v
    w.write_ue(2);       // max_num_reorder_frames = 2 (unwanted hold!)
    w.write_ue(2);       // max_dec_frame_buffering = 2

    let mut annex_b = vec![0u8, 0, 0, 1, 0x67];
    annex_b.extend_from_slice(&ebsp_from_rbsp(&w.finish_rbsp()));
    annex_b.extend_from_slice(&[0, 0, 0, 1, 0x68, 0xCE, 0x38, 0x80]); // trailing PPS preserved

    let (patched, pinfo) = rewrite_sps_low_latency(&annex_b);
    let pinfo = pinfo.expect("synthetic SPS should parse");
    assert!(pinfo.patched);
    assert_eq!(pinfo.max_num_reorder_frames, 0);
    assert!(pinfo.max_dec_frame_buffering >= 2);
    assert!(patched.ends_with(&[0, 0, 0, 1, 0x68, 0xCE, 0x38, 0x80]));

    // Re-parse patched SPS to prove EBSP/RBSP integrity.
    let nalus = crate::sps::find_annex_b_nalus(&patched);
    let (_, ns, ne) = nalus[0];
    let (reparsed, _) = parse_sps(&patched[ns..ne]).expect("patched SPS must re-parse cleanly");
    assert_eq!(reparsed.width, 2560);
    assert_eq!(reparsed.height, 1440);
    assert_eq!(reparsed.max_num_reorder_frames, 0);
    assert!(reparsed.max_dec_frame_buffering >= 2);
}

#[test]
fn h264_tier1_d3d12_video_decode() {
    let (caps, _) = d3d12::probe_capabilities();
    if (caps & AR_CAP_D3D12_VIDEO_DECODE) == 0 {
        return;
    }
    let fixture = include_bytes!("../../../WindowsVerification/Fixtures/bars-320x180.h264");
    let mut frame = ArVideoFrame::default();
    let rc = ar_media_decode_annex_b_test_tier(fixture.as_ptr(), fixture.len(), 0, &mut frame);
    assert_eq!(rc, AR_OK, "Tier 1 D3D12VideoDecoder decode failed");
    assert_eq!(frame.decode_tier, 1, "expected Tier 1 native ID3D12VideoDecoder");
    assert_eq!(frame.width, 320);
    assert_eq!(frame.height, 180);
    assert!(!frame.d3d12_resource.is_null());
    assert!(!frame.d3d12_fence.is_null());
    assert!(frame.fence_value > 0);
    unsafe {
        use windows::core::{IUnknown, Interface};
        drop(IUnknown::from_raw(frame.d3d12_resource));
        drop(IUnknown::from_raw(frame.d3d12_fence));
    }
}

#[test]
fn message_open_is_independent_of_controller_channels(){
    assert_eq!(AR_OPEN_MESSAGE & (AR_CHANNEL_CONTROL|AR_CHANNEL_INPUT),0);
    assert_eq!(AR_CHANNEL_MESSAGE,3);
}
