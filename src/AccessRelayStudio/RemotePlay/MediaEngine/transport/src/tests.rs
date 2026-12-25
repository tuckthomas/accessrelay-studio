use super::*;
fn packet(seq: u64, ts: u32, marker: bool, bytes: &[u8], received: Instant) -> Packet {
    Packet {
        seq,
        timestamp: ts,
        marker,
        bytes: bytes.into(),
        received,
    }
}
#[test]
fn h264_reorder_wrap_and_loss() {
    let mut j = Jitter::new(15);
    let now = Instant::now();
    j.insert(packet(
        65534,
        0,
        false,
        &[24, 0, 2, 0x67, 1, 0, 2, 0x68, 2],
        now,
    ));
    j.insert(packet(65536, 0, true, &[0x7c, 0x45, 4], now));
    assert!(j.poll(now).is_none());
    j.insert(packet(65535, 0, false, &[0x7c, 0x85, 3], now));
    let a = j.poll(now).unwrap();
    assert_eq!(
        a.annex_b,
        [
            0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65, 3, 4
        ]
    );
    assert!(a.idr);
    assert_eq!(j.reordered, 1);
    j.insert(packet(65538, 1, true, &[0x41, 2], now));
    assert!(j.poll(now).is_none());
    assert_eq!(j.missing, 0);
    let later = now + Duration::from_millis(15);
    assert!(j.poll(later).is_none());
    assert_eq!(j.missing, 1);
    assert!(j.depay.request_pli);
    j.insert(packet(65539, 2, true, &[0x65, 3], later));
    assert!(j.poll(later).unwrap().discontinuity);
}
#[test]
fn missing_first_slice_never_publishes_partial_idr() {
    let mut j = Jitter::new(5);
    let now = Instant::now();
    j.insert(packet(1, 0, true, &[0x65, 1], now));
    assert!(j.poll(now).is_some());
    j.insert(packet(3, 1, true, &[0x65, 2], now));
    let later = now + Duration::from_millis(5);
    assert!(j.poll(later).is_none());
    assert!(j.depay.request_pli);
    j.insert(packet(4, 2, true, &[0x41, 1], later));
    assert!(j.poll(later).is_none());
    j.insert(packet(5, 3, true, &[0x65, 1], later));
    assert!(j.poll(later).unwrap().discontinuity);
    assert_eq!((j.depay.suppressed, j.depay.damaged), (1, 1));
}

#[test]
fn malformed_fragments_fail_closed() {
    let now = Instant::now();
    for p in [
        &[24, 0, 4, 1][..],
        &[28, 0x45, 0],
        &[28, 0x85, 1],
        &[0x80],
        &[],
    ] {
        let mut d = rtp::Depay::default();
        assert!(d.push(packet(0, 0, true, p, now), now).is_none());
        assert_eq!(d.damaged, 1);
    }
}
#[test]
fn xbox_ice() {
    let routes = ice::fallbacks(
        &[
            "[2001:0:c000:201::3caf:3fff:fdf5]:9002".parse().unwrap(),
            "192.0.2.10:9002".parse().unwrap(),
        ],
        &[
            "192.0.2.5:53000".parse().unwrap(),
            "[::]:1".parse().unwrap(),
        ],
    );
    assert_eq!(
        routes.iter().map(ToString::to_string).collect::<Vec<_>>(),
        ["192.0.2.10:50000", "192.0.2.5:53000", "192.0.2.5:9002"]
    );
}

#[test]
fn sdp_and_ordered_sctp() {
    use str0m::change::SdpOffer;
    use str0m::net::Receive;
    let mut now = Instant::now();
    let (mut client, offer) =
        Transport::offer(now, &["127.0.0.1:42000".parse().unwrap()], 15).unwrap();
    for field in [
        "a=rtpmap:96 H264/90000",
        "a=rtpmap:98 H264/90000",
        "42e02a",
        "4d0033",
        "a=rtcp-fb:96 nack",
        "transport-cc",
        "a=recvonly",
        "a=sendrecv",
        "111 opus/48000/2",
    ] {
        assert!(
            offer.to_lowercase().contains(&field.to_lowercase()),
            "missing {field}: {offer}"
        );
    }
    client
        .candidates(
            &["a=end-of-candidates"],
            &["192.0.2.10:9002".parse().unwrap()],
        )
        .unwrap();
    let mut server = Rtc::builder().build(now);
    server.add_local_candidate(Candidate::host("127.0.0.1:42001".parse().unwrap(), "udp").unwrap());
    let answer = server
        .sdp_api()
        .accept_offer(SdpOffer::from_sdp_string(&offer).unwrap())
        .unwrap();
    client.answer(&answer.to_sdp_string()).unwrap();
    let mut open = std::collections::HashSet::new();
    let mut sent = false;
    let mut received = vec![];
    for _ in 0..5000 {
        client.handle(Input::Timeout(now)).unwrap();
        server.handle_input(Input::Timeout(now)).unwrap();
        loop {
            match client.poll(now).unwrap() {
                Action::Network(Output::Transmit(t)) => server
                    .handle_input(Input::Receive(
                        now,
                        Receive {
                            proto: t.proto,
                            source: t.source,
                            destination: t.destination,
                            contents: t.contents.as_ref().try_into().unwrap(),
                        },
                    ))
                    .unwrap(),
                Action::Network(Output::Event(Event::ChannelOpen(_, label))) => {
                    open.insert(label);
                }
                Action::Network(Output::Timeout(_)) => break,
                _ => {}
            }
        }
        loop {
            match server.poll_output().unwrap() {
                Output::Transmit(t) => client
                    .handle(Input::Receive(
                        now,
                        Receive {
                            proto: t.proto,
                            source: t.source,
                            destination: t.destination,
                            contents: t.contents.as_ref().try_into().unwrap(),
                        },
                    ))
                    .unwrap(),
                Output::Event(Event::ChannelData(d)) => received.push(d.data),
                Output::Timeout(_) => break,
                _ => {}
            }
        }
        if !sent
            && ["control", "message", "input"]
                .iter()
                .all(|s| open.contains(*s))
        {
            assert!(!client.controller(&[0; 38]).unwrap());
            let mut meta = [0u8; 15];
            meta[0] = 8;
            meta[14] = 1;
            assert!(client.controller(&meta).unwrap());
            for y in [-32767i16, 32767, 0] {
                let mut report = [0u8; 38];
                report[0] = 2;
                report[14] = 1;
                report[24..26].copy_from_slice(&y.to_le_bytes());
                assert!(client.controller(&report).unwrap());
            }
            sent = true
        }
        if received.len() == 4 {
            break;
        }
        now += Duration::from_millis(1);
    }
    assert_eq!(received.len(), 4);
    assert_eq!(received[0].len(), 15);
    assert_eq!(
        received[1..]
            .iter()
            .map(|d| i16::from_le_bytes([d[24], d[25]]))
            .collect::<Vec<_>>(),
        [-32767, 32767, 0]
    );
    assert_eq!(client.metrics.accepted, 4);
    assert_eq!(client.metrics.rejected, 1);
}
