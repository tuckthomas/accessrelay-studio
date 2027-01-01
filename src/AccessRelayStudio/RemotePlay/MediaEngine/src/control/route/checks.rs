//! These fixtures allocate only local events and queues. They never call
//! Usb::start, supervise a child or run a network session.
use super::*;

fn pad() -> Pad {
    Pad {
        buttons: 0x1201,
        lt: 0x45,
        rt: 0x67,
        lx: i16::MIN,
        ly: -2,
        rx: 0x1234,
        ry: i16::MAX,
    }
}
const USB: [u8; 12] = [
    1, 0x12, 0x45, 0x67, 0, 0x80, 0xfe, 0xff, 0x34, 0x12, 0xff, 0x7f,
];
const NEUTRAL: [u8; 12] = [0; 12];

fn usb(capacity: usize, epoch: u64) -> (Usb, Receiver<Report>) {
    let state = Arc::new(State::default());
    state.online.store(epoch, Release);
    let (tx, rx) = mpsc::sync_channel(capacity);
    (
        Usb {
            tx,
            state,
            wake: Arc::new(Handle::event(false).unwrap()),
            thread: None,
            last: None,
        },
        rx,
    )
}

#[test]
fn usb_overflow_revokes_only_that_epoch_and_invalidates_duplicate_cache() {
    let (mut usb, rx) = usb(1, 7);
    assert!(!usb.write(6, pad(), 1));
    assert!(usb.write(7, pad(), 2));
    assert!(usb.write(7, pad(), 3)); // Deduplicated, retaining original timestamp.
    assert!(!usb.write(7, Pad::default(), 4));
    assert_eq!(usb.state.online.load(Acquire), 0);
    assert!(usb.wake.wait(0));
    assert!(!usb.write(7, pad(), 5));
    let stale = rx.try_recv().unwrap();
    assert_eq!((stale.epoch, stale.at, stale.pad), (7, 2, pad()));
    usb.state.online.store(8, Release);
    assert!(!usb.write(7, pad(), 6));
    assert!(usb.write(8, pad(), 7));
    let fresh = rx.try_recv().unwrap();
    assert_eq!((fresh.epoch, fresh.at, fresh.pad), (8, 7, pad()));
    assert!(rx.try_recv().is_err());
}

#[test]
fn usb_host_keeps_exact_report_order_with_neutral_at_each_end() {
    let hz = qpc_frequency();
    let now = 3 * hz;
    let state = State::default();
    let notify = Handle::event(false).unwrap();
    let (tx, mut rx) = mpsc::sync_channel(3);
    for (epoch, at, value) in [
        (6, 1, pad()),
        (7, now - hz / 20, pad()),
        (
            7,
            now,
            Pad {
                rt: 255,
                ..Pad::default()
            },
        ),
    ] {
        tx.try_send(Report {
            epoch,
            at,
            pad: value,
        })
        .unwrap();
    }
    drop(tx); // EOF, not a timed wait.
    let mut bytes = Vec::new();
    transfer(
        &b"READY\r\n"[..],
        &mut bytes,
        &mut rx,
        &state,
        &notify,
        7,
        || now,
    );
    let mut trigger = NEUTRAL;
    trigger[3] = 255;
    assert_eq!(bytes, [NEUTRAL, USB, trigger, NEUTRAL].concat());
    assert_eq!(state.online.load(Acquire), 0);
    assert_eq!(state.busy.load(Acquire), 0);
    assert_eq!(
        state.max_us.load(Relaxed),
        (hz / 20) as u64 * 1_000_000 / hz as u64
    );
}

#[test]
fn usb_stale_or_future_report_closes_before_the_next_hold() {
    let hz = qpc_frequency();
    let now = 3 * hz;
    for at in [now - hz / 20 - 1, now + 1] {
        let state = State::default();
        let notify = Handle::event(false).unwrap();
        let (tx, mut rx) = mpsc::sync_channel(3);
        for time in [now, at, now] {
            tx.try_send(Report {
                epoch: 7,
                at: time,
                pad: pad(),
            })
            .unwrap();
        }
        drop(tx);
        let mut bytes = Vec::new();
        transfer(
            &b"READY\n"[..],
            &mut bytes,
            &mut rx,
            &state,
            &notify,
            7,
            || now,
        );
        assert_eq!(bytes, [NEUTRAL, USB, NEUTRAL].concat());
        assert_eq!(state.online.load(Acquire), 0);
        assert_eq!(rx.try_recv().unwrap().at, now);
    }
}

struct BrokenPipe<'a>(&'a State, Vec<Vec<u8>>);
impl Write for BrokenPipe<'_> {
    fn write(&mut self, data: &[u8]) -> std::io::Result<usize> {
        self.1.push(data.to_vec());
        assert_eq!(
            self.0.online.load(Acquire),
            if self.1.len() == 2 { 7 } else { 0 }
        );
        if self.1.len() == 2 {
            return Err(std::io::ErrorKind::BrokenPipe.into());
        }
        Ok(data.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

#[test]
fn failed_usb_write_retires_owner_before_best_effort_neutral() {
    let state = State::default();
    let notify = Handle::event(false).unwrap();
    let (tx, mut rx) = mpsc::sync_channel(2);
    for at in [90, 91] {
        tx.try_send(Report {
            epoch: 7,
            at,
            pad: pad(),
        })
        .unwrap();
    }
    drop(tx);
    let mut sink = BrokenPipe(&state, Vec::new());
    transfer(
        &b"READY\n"[..],
        &mut sink,
        &mut rx,
        &state,
        &notify,
        7,
        || 91,
    );
    assert_eq!(sink.1, [NEUTRAL.to_vec(), USB.to_vec(), NEUTRAL.to_vec()]);
    assert_eq!(state.online.load(Acquire), 0);
    assert_eq!(rx.try_recv().unwrap().at, 91);
}

#[test]
fn remote_retries_after_a_second_and_cannot_steal_another_lease() {
    let (tx, mut writer) = wire::channel();
    let stop = Arc::new(AtomicBool::new(false));
    let mut first = Remote::new(tx.clone(), Arc::new(NetworkWake::new()), stop.clone());
    let mut second = first.endpoint();
    assert_eq!(first.poll(90, 1000), 0);
    writer.drain(true, |_| true);
    let epoch = first.poll(100, 1000);
    assert!(tx.current(epoch));
    assert_eq!(second.poll(110, 1000), 0);
    tx.detach(epoch);
    assert_eq!(first.poll(120, 1000), 0);
    assert_eq!(second.poll(1109, 1000), 0);
    let next = second.poll(1110, 1000);
    assert_ne!(epoch, next);
    assert!(tx.current(next));
    assert_eq!(first.poll(1120, 1000), 0);
    drop(first);
    assert!(tx.current(next));
    stop.store(true, Release);
    assert_eq!(second.poll(1121, 1000), 0);
    assert!(!tx.current(next));
}

#[test]
fn live_to_live_exchange_requires_an_observe_barrier_and_retired_writer() {
    let (tx, mut writer) = wire::channel();
    writer.drain(true, |_| true);
    let remote = Remote::new(
        tx.clone(),
        Arc::new(NetworkWake::new()),
        Arc::new(AtomicBool::new(false)),
    );
    let mut current = Route::Remote(remote);
    let epoch = current.epoch(100, 1000);
    assert!(tx.current(epoch));
    assert!(current.send(epoch, pad(), 100));
    let x = Exchange::new().unwrap();
    x.begin(current.live());
    assert!(!x.permits_handoff(1) && !x.permits_handoff(2));
    assert!(x.permits_handoff(0));
    let mut slot = x.value.lock().unwrap();
    *slot = Some(Route::Observe);
    x.requested.store(true, Release);
    assert!(!x.swap(&mut current)); // The control owner must not block.
    assert!(x.pending() && current.remote());
    drop(slot);
    assert!(current.send(epoch, Pad::default(), 101));
    assert!(x.swap(&mut current));
    assert!(x.done.wait(0));
    drop(x.value.lock().unwrap().take());
    assert!(!current.live() && !x.pending() && !tx.current(epoch));
    assert!(x.permits_handoff(1));
    let (usb, rx) = usb(2, 77);
    *x.value.lock().unwrap() = Some(Route::Usb(usb));
    x.requested.store(true, Release);
    assert!(x.swap(&mut current));
    assert!(current.live() && !current.remote());
    assert!(!current.send(epoch, pad(), 102));
    assert!(current.send(77, pad(), 103));
    let r = rx.try_recv().unwrap();
    assert_eq!((r.epoch, r.at, r.pad), (77, 103, pad()));
    writer.drain(true, |packet| {
        assert_eq!(packet.len(), 15);
        true
    });
    assert_eq!(tx.counters()[1], 2);
    assert!(!x.permits_handoff(2));
}
