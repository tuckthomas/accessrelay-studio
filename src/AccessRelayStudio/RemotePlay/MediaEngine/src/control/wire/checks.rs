//! In-memory transport. A synthetic clock makes the 50 ms expiry boundary
//! exact even when the test thread is preempted.
use super::*;

fn pad(buttons: u16) -> Pad {
    Pad {
        buttons,
        ..Default::default()
    }
}
fn drain(writer: &mut Writer, now: i64, accepted: bool) -> Vec<Vec<u8>> {
    let mut packets = Vec::new();
    writer.drain_at(
        true,
        |packet| {
            packets.push(packet.to_vec());
            accepted
        },
        || now,
    );
    packets
}
fn online() -> (Sender, Writer, u64) {
    let (tx, mut writer) = channel();
    writer.hz = 1000;
    assert!(tx.prepare());
    let info = drain(&mut writer, 1000, true);
    assert_eq!(info, [vec![8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1]]);
    let epoch = tx.attach().unwrap();
    (tx, writer, epoch)
}

#[test]
fn raw_transport_and_native_writer_are_mutually_exclusive() {
    let (tx, mut writer) = channel();
    assert!(tx.allow_raw());
    assert!(!tx.prepare());
    assert!(tx.attach().is_none());
    assert!(drain(&mut writer, 1000, true).is_empty());
    assert!(!tx.idle_guide());
    assert!(!writer.authorized());
}

#[test]
fn close_neutralizes_a_held_pad_exactly_once_and_discards_its_pending_input() {
    let (tx, mut writer, epoch) = online();
    assert!(tx.submit(
        epoch,
        Pad {
            lt: 255,
            rx: i16::MAX,
            ..pad(1)
        },
        1001
    ));
    drain(&mut writer, 1001, true);
    assert!(tx.submit(epoch, pad(2), 1002));
    let mut sent = Vec::new();
    writer.close(|p| {
        sent.push(p.to_vec());
        true
    });
    writer.close(|_| panic!("duplicate neutral"));
    assert_eq!(sent.len(), 1);
    assert_eq!(&sent[0][16..30], &[0; 14]);
    assert!(!tx.online() && !tx.current(epoch));
    assert!(!tx.submit(epoch, pad(4), 1003));
    writer.drain_at(false, |_| panic!("closed transport"), || 1003);
    assert!(drain(&mut writer, 1004, true).is_empty());
    assert_eq!(tx.counters()[1], 1);
    let next = tx.attach().unwrap();
    assert_ne!(epoch, next);
    assert!(tx.submit(next, pad(8), 1005));
    let reopened = drain(&mut writer, 1005, true);
    assert_eq!(reopened.len(), 2);
    assert_eq!(reopened[0].len(), 15);
    assert_eq!(reopened[1], report(pad(8), 1, 0.));
}

#[test]
fn sample_age_limit_handoff_lag_and_wire_elapsed_use_their_own_clocks() {
    let (tx, mut writer, epoch) = online();
    assert!(!tx.submit(epoch, pad(1), 0));
    assert!(tx.submit(epoch, pad(0x1000), 960));
    assert!(tx.submit(epoch, pad(0x2000), 1003));
    let packets = drain(&mut writer, 1010, true);
    assert_eq!(packets.len(), 2);
    for (i, p) in packets.iter().enumerate() {
        assert_eq!(p.len(), 38);
        assert_eq!(&p[..2], &[2, 0]);
        assert_eq!(
            u32::from_le_bytes(p[2..6].try_into().unwrap()),
            (i + 1) as u32
        );
        assert_eq!(f64::from_le_bytes(p[6..14].try_into().unwrap()), 10.);
        assert_eq!(&p[14..18], &[1, 0, 16 << i, 0]);
    }
    assert_eq!(writer.totals(), (2, 57_000));
    assert_eq!(tx.counters(), [2, 0, 2, 50_000]);
    for at in [959, 1011] {
        let (tx, mut writer, epoch) = online();
        assert!(tx.submit(epoch, pad(1), at));
        assert!(drain(&mut writer, 1010, true).is_empty());
        assert!(!tx.current(epoch));
        assert_eq!(tx.counters(), [0, 1, 0, 0]);
    }
}

#[test]
fn backpressure_revokes_all_queued_reports_and_neutralizes_first() {
    let (tx, mut writer, epoch) = online();
    assert!(tx.submit(epoch, pad(1), 1001));
    assert_eq!(
        drain(&mut writer, 1001, true),
        [report(pad(1), 1, 1.).to_vec()]
    );
    for _ in 0..32 {
        assert!(tx.submit(epoch, pad(2), 1002));
    }
    assert!(!tx.submit(epoch, pad(4), 1003));
    assert!(!tx.current(epoch));
    assert_eq!(
        drain(&mut writer, 1004, true),
        [report(pad(0), 2, 4.).to_vec()]
    );
    assert_eq!(tx.counters()[1], 32);
    let next = tx.attach().unwrap();
    tx.detach(epoch);
    assert!(!tx.submit(epoch, pad(8), 1005));
    assert!(tx.submit(next, pad(4), 1005));
    assert_eq!(
        drain(&mut writer, 1005, true),
        [report(pad(4), 3, 5.).to_vec()]
    );
}

#[test]
fn failed_report_and_failed_neutral_cannot_let_the_next_lease_overtake() {
    let (tx, mut writer, epoch) = online();
    assert!(tx.submit(epoch, pad(1), 1001));
    drain(&mut writer, 1001, true);
    assert!(tx.submit(epoch, pad(2), 1002));
    assert_eq!(
        drain(&mut writer, 1002, false),
        [report(pad(2), 2, 2.).to_vec()]
    );
    assert!(!tx.current(epoch));
    let next = tx.attach().unwrap();
    assert!(tx.submit(next, pad(4), 1003));
    assert_eq!(
        drain(&mut writer, 1003, false),
        [report(pad(0), 2, 3.).to_vec()]
    );
    assert_eq!(writer.totals().0, 1);
    assert_eq!(
        drain(&mut writer, 1004, true),
        [
            report(pad(0), 2, 4.).to_vec(),
            report(pad(4), 3, 4.).to_vec()
        ]
    );
    assert_eq!(writer.totals().0, 2);
    assert!(tx.current(next));
}

#[test]
fn a_lease_won_during_capability_announcement_preserves_its_first_sample() {
    let (tx, mut writer) = channel();
    writer.hz = 1000;
    let old = tx.attach().unwrap();
    assert!(tx.submit(old, pad(1), 1000));
    let mut next = None;
    writer.drain_at(
        true,
        |packet| {
            assert_eq!(packet.len(), 15);
            tx.detach(old);
            let owner = tx.attach().unwrap();
            assert!(tx.submit(owner, pad(2), 1000));
            next = Some(owner);
            true
        },
        || 1000,
    );
    assert!(tx.current(next.unwrap()));
    assert_eq!(tx.counters()[1], 1);
    assert_eq!(
        drain(&mut writer, 1001, true),
        [report(pad(2), 1, 1.).to_vec()]
    );
    assert!(drain(&mut writer, 1002, true).is_empty());
}

#[test]
fn reopening_resets_sequence_and_retries_announcement_before_neutral() {
    let (tx, mut writer, epoch) = online();
    assert!(tx.submit(epoch, pad(0x1000), 1001));
    drain(&mut writer, 1001, true);
    assert!(tx.submit(epoch, pad(0x2000), 1002));
    writer.drain_at(false, |_| panic!("closed transport"), || 1002);
    assert!(!tx.online() && !tx.current(epoch));
    let failed = drain(&mut writer, 1020, false);
    assert_eq!(failed.len(), 1);
    assert_eq!(failed[0].len(), 15);
    assert_eq!(
        drain(&mut writer, 1021, true),
        [failed[0].clone(), report(pad(0), 1, 0.).to_vec()]
    );
    assert_eq!(tx.counters()[1], 1);
    let owner = tx.attach().unwrap();
    assert!(tx.submit(owner, pad(1), 1022));
    assert_eq!(
        drain(&mut writer, 1022, true),
        [report(pad(1), 2, 1.).to_vec()]
    );
}
