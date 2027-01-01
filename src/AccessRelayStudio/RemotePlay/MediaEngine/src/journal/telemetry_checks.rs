use super::*;
use crate::abi::{AR_ERR_INVALID_ARG, AR_ERR_STATE};

#[test]
fn failed_start_before_history_worker_cannot_replay_into_the_next_capture() {
    let (port, _rx) = Port::create(8).unwrap();
    let j = &port.journal;
    j.begin_capture().unwrap();
    j.listen(true);
    // Native producers start before the desktop transaction commits. If that
    // transaction fails, the normal consumer never gets a chance to drain.
    j.post(
        Header {
            generation: 8,
            epoch: 1,
            kind: POLICY_EVENT,
            token: 3,
            captured: 100,
            at: 110,
            ..Default::default()
        },
        b"previous policy",
    );
    j.listen(false);
    // Normal teardown must still permit a final drain.
    assert_eq!(j.docs.lock().unwrap().len(), 1);
    j.begin_capture().unwrap();
    j.listen(true);
    assert!(
        j.docs.lock().unwrap().is_empty(),
        "policy from a prior capture survived startup"
    );
    assert_eq!(j.lost.load(Relaxed), 1);
    j.post(
        Header {
            generation: 8,
            kind: POLICY_EVENT,
            token: 4,
            ..Default::default()
        },
        b"new policy",
    );
    j.listen(false);
    let (head, body) = take_next(&port, 8).unwrap();
    assert_eq!((head.token, head.lost), (4, 1));
    assert_eq!(&*body.unwrap(), b"new policy");
    j.begin_capture().unwrap();
    assert_eq!(j.lost.load(Relaxed), 1);
}

#[test]
fn delayed_policy_reader_keeps_epoch_timestamp_and_loss_without_crossing_sessions() {
    let (port, _rx) = Port::create(43).unwrap();
    let (other, _rx) = Port::create(44).unwrap();
    let j = &port.journal;
    const SENT: u64 = 4_096;
    let mut source = vec![1u8; MAX_RECORD + 1];
    j.post(Header::default(), &[]);
    j.post(Header::default(), &source);
    for id in 1..=SENT {
        let at = id as i64 * 100;
        let head = Header {
            generation: 43,
            epoch: 1 + id / 13,
            token: id,
            captured: at,
            at: at + 3,
            kind: if id == SENT { FEEDBACK } else { POLICY_EVENT },
            ..Default::default()
        };
        source[..8].copy_from_slice(&id.to_le_bytes());
        let size = if id == SENT { MAX_RECORD } else { 8 };
        j.post(head, &source[..size]);
    }
    source.fill(0);
    assert!(matches!(take_next(&port, 44), Err((AR_ERR_STATE, _))));
    assert_eq!(j.docs.lock().unwrap().len(), 32);
    let (empty, data) = take_next(&other, 44).unwrap();
    assert_eq!((empty.generation, empty.bytes, empty.lost), (44, 0, 0));
    assert!(data.is_none());
    for expected in SENT - 31..=SENT {
        let (h, bytes) = take_next(&port, 43).unwrap();
        let b = bytes.unwrap();
        assert_eq!(
            (h.token, h.epoch, h.generation),
            (expected, 1 + expected / 13, 43)
        );
        assert_eq!(
            (h.captured, h.at),
            (expected as i64 * 100, expected as i64 * 100 + 3)
        );
        assert_eq!(h.lost, SENT - 32 + 2);
        assert_eq!(h.bytes as usize, b.len());
        assert_eq!(b[..8], expected.to_le_bytes());
        if expected == SENT {
            assert_eq!(b.len(), MAX_RECORD);
            assert_eq!(b[MAX_RECORD - 1], 1);
        }
    }
    let (h, body) = take_next(&port, 43).unwrap();
    assert!(body.is_none());
    assert_eq!((h.generation, h.bytes, h.lost), (43, 0, SENT - 32 + 2));
}

#[test]
fn receipt_pressure_disabled_capture_and_cutoff_are_independent() {
    let j = Journal::default();
    let send = |token| {
        j.receipt(
            5,
            Receipt {
                generation: 9,
                token,
                completed: token as i64 * 10,
                ..Default::default()
            },
        );
    };
    send(1);
    assert!(j.collect(i64::MAX).is_none());
    j.listen(true);
    let held = j.incoming.lock().unwrap();
    send(2);
    drop(held);
    for token in 3..=102 {
        send(token);
    }
    assert_eq!(j.lost.load(Relaxed), 69); // contention plus 68 oldest
    for token in 71..=102 {
        let at = token * 10;
        assert!(j.collect(at - 1).is_none());
        let (epoch, r) = j.collect(at).unwrap();
        assert_eq!(
            (epoch, r.generation, r.token, r.completed),
            (5, 9, token as u64, at)
        );
    }
    send(103);
    j.listen(false);
    send(104);
    j.listen(true);
    assert!(j.collect(i64::MAX).is_none());
}

#[test]
fn bad_history_layout_and_expired_owner_leave_both_destinations_intact() {
    let mut header = Header {
        token: 42,
        ..Default::default()
    };
    let p = &raw mut header;
    let mut bytes = vec![0xaa; MAX_RECORD];
    let size = size_of::<Header>();
    assert_eq!(size, 80);
    for (out, len, capacity, rc) in [
        (p, size, MAX_RECORD - 1, AR_ERR_INVALID_ARG),
        (p, size, MAX_RECORD + 1, AR_ERR_INVALID_ARG),
        (p, size - 1, MAX_RECORD, AR_ERR_INVALID_ARG),
        (
            p.cast::<u8>().wrapping_add(1).cast(),
            size,
            MAX_RECORD,
            AR_ERR_INVALID_ARG,
        ),
        (p, size, MAX_RECORD, AR_ERR_STATE),
    ] {
        assert_eq!(
            unsafe { ar_engine_pull_history_v1(0, 8, out, len, bytes.as_mut_ptr(), capacity) },
            rc
        );
    }
    assert_eq!(header.token, 42);
    assert!(bytes.iter().all(|b| *b == 0xaa));
}
