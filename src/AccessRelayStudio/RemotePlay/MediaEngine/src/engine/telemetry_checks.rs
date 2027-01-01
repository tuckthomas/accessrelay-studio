//! No engine registry, input device, transport, real-time sleeps or wall-clock deadlines.
use super::*;
use crate::control::{
    Pad,
    bus::{Evidence, RECEIPT},
    input::Sample,
    scheduler::{Arbiter, Delay, Prediction},
};
use std::{mem::MaybeUninit, sync::mpsc, thread, time::Duration};

fn publish(port: &Port, cycles: u64) {
    let mut control = Arbiter::new(Config {
        frequency: 1_000,
        generation: port.generation,
        ..Default::default()
    })
    .unwrap();
    control.arm(true);
    let mut sample = Sample {
        connected: 1,
        ..Default::default()
    };
    let evidence = Evidence::default();
    let mut latest = Snapshot {
        generation: port.generation,
        epoch: 1,
        ..Default::default()
    };
    for token in 1..=cycles {
        let t = 50 * token as i64;
        for (at, buttons) in [(t + 10, 0), (t + 20, 0x4000)] {
            sample.at = at;
            sample.pad.buttons = buttons;
            control.sample(sample, sample.pad, true, false, at, Delay::default());
        }
        assert_eq!(control.token(), token);
        assert!(control.submit(
            Prediction {
                generation: port.generation,
                token,
                sequence: token,
                capture: t + 21,
                completed: t + 22,
                release_ms: 15.,
                confidence: 1.,
                flags: 1,
                ..Default::default()
            },
            t + 22,
            Delay::default()
        ));
        // A stalled telemetry consumer overlaps every pending release.
        latest.sequence = token;
        latest.at = t + 22;
        latest.deadline = control.deadline().unwrap();
        assert_eq!(latest.deadline, t + 36);
        port.publish(latest, &evidence);
        assert!(control.advance(t + 36));
        assert_eq!(control.output(), Pad::default());
        control.submitted(control.output(), t + 36, true);
        let r = control.receipt.take().unwrap();
        assert!(r.accepted && r.eligible && !r.cancelled);
        assert_eq!((r.token, r.actual, r.scheduled), (token, t + 36, t + 36));
        port.emit(r.actual, RECEIPT, 1, 1, token);
        port.journal.receipt(1, r);
        latest.receipt(r);
        latest.at = r.actual;
        latest.deadline = 0;
        latest.events_lost = port.events_lost.load(Relaxed);
        port.publish(latest, &evidence);
    }
    assert_eq!(
        (control.accepted, control.missed, control.cancelled),
        (cycles, 0, 0)
    );
}

#[test]
fn closed_ui_keeps_newest_snapshot_and_delayed_reader_resumes_without_duplicates() {
    let (port, _rx) = Port::create(16).unwrap();
    const TOTAL: u64 = 10_000;
    publish(&port, TOTAL);
    let (health, n) = read_snapshot(&port, 0, &mut []).unwrap();
    assert_eq!(n, 0);
    assert_eq!(
        (health.generation, health.releases, health.receipt),
        (16, TOTAL, TOTAL)
    );
    assert_eq!(health.events_lost, TOTAL - 128);
    assert_eq!(health.actual, TOTAL as i64 * 50 + 36);
    let mut batch = [MaybeUninit::new(Event::default()); 19];
    let mut after = 0;
    let mut expected = TOTAL - 127;
    loop {
        let (_, n) = read_snapshot(&port, after, &mut batch).unwrap();
        if n == 0 {
            break;
        }
        for item in &batch[..n] {
            // Batch slots are initialized above and written by the same code as the ABI.
            let e = unsafe { item.assume_init() };
            assert_eq!(
                (e.sequence, e.id, e.epoch, e.kind),
                (expected, expected, 1, RECEIPT)
            );
            assert_eq!(e.at, expected as i64 * 50 + 36);
            after = e.sequence;
            expected += 1;
        }
    }
    assert_eq!(after, TOTAL);
    let (fresh, _rx) = Port::create(17).unwrap();
    let (s, n) = read_snapshot(&fresh, 0, &mut batch).unwrap();
    assert_eq!(
        (s.generation, s.receipt, s.releases, s.events_lost, n),
        (17, 0, 0, 0, 0)
    );
}

#[test]
fn blocked_observers_cannot_delay_controller_or_replay_revoked_output() {
    let (port, _rx) = Port::create(21).unwrap();
    let latest = Snapshot {
        generation: 21,
        epoch: 1,
        status: 15,
        trial_phase: 2,
        trial_key: 9,
        output: Pad {
            buttons: 1,
            ..Default::default()
        },
        ..Default::default()
    };
    port.publish(latest, &Evidence::default());
    thread::scope(|scope| {
        let locks = (
            port.latest.lock().unwrap(),
            port.events.lock().unwrap(),
            port.evidence.lock().unwrap(),
        );
        let (done, ready) = mpsc::channel();
        let p = &port;
        scope.spawn(move || {
            publish(p, 512);
            let _ = done.send(());
        });
        // Watchdog for a blocking-lock regression, not a timing benchmark.
        let result = ready.recv_timeout(Duration::from_secs(5));
        drop(locks);
        result.expect("controller waited for a reader");
    });
    assert_eq!(port.lost.load(Relaxed), 512 * 4);
    assert_eq!(port.events_lost.load(Relaxed), 512);
    port.revoke();
    let (revoked, _) = read_snapshot(&port, 0, &mut []).unwrap();
    assert_eq!(
        (
            revoked.epoch,
            revoked.status,
            revoked.trial_phase,
            revoked.trial_key
        ),
        (2, 0, 0, 0)
    );
    assert!(revoked.output.neutral());
    port.shutdown();
    let (ended, _) = read_snapshot(&port, 0, &mut []).unwrap();
    assert_eq!(ended.status, 0x8000_0000);
    assert!(ended.output.neutral());
}
