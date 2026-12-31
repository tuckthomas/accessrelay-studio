use super::{Pad, elapsed_ms};
use crate::d3d12::{qpc_frequency, qpc_now};
use std::sync::{
    Arc,
    atomic::{AtomicU8, AtomicU64, Ordering::*},
    mpsc::{self, Receiver, SyncSender},
};

#[derive(Default)]
struct Shared {
    // Zero means detached. Retiring an epoch invalidates even reports already in the channel.
    online: std::sync::atomic::AtomicBool,
    active: AtomicU64,
    next: AtomicU64,
    mode: AtomicU8,
    pub changes: AtomicU64,
    pub stale: AtomicU64,
    pub handoffs: AtomicU64,
    pub max_handoff_us: AtomicU64,
    pub total_handoff_us: AtomicU64,
}

struct Sample {
    epoch: u64,
    pad: Pad,
    at: i64,
}
#[derive(Clone)]
pub struct Sender {
    shared: Arc<Shared>,
    tx: SyncSender<Sample>,
}
pub struct Writer {
    shared: Arc<Shared>,
    rx: Receiver<Sample>,
    epoch: u64,
    previous: Pad,
    origin: i64,
    hz: i64,
    sequence: u32,
    initialized: bool,
    neutral_pending: bool,
}

pub fn channel() -> (Sender, Writer) {
    let (tx, rx) = mpsc::sync_channel(32);
    let shared = Arc::new(Shared::default());
    (
        Sender {
            shared: shared.clone(),
            tx,
        },
        Writer {
            shared,
            rx,
            epoch: 0,
            previous: Pad::default(),
            origin: 0,
            hz: qpc_frequency(),
            sequence: 0,
            initialized: false,
            neutral_pending: false,
        },
    )
}

impl Sender {
    pub fn online(&self) -> bool {
        self.shared.online.load(Acquire)
    }
    pub fn allow_raw(&self) -> bool {
        matches!(
            self.shared.mode.compare_exchange(0, 1, AcqRel, Acquire),
            Ok(_) | Err(1)
        )
    }
    pub fn attach(&self) -> Option<u64> {
        if !matches!(
            self.shared.mode.compare_exchange(0, 2, AcqRel, Acquire),
            Ok(_) | Err(2)
        ) {
            return None;
        }
        let epoch = self.shared.next.fetch_add(1, AcqRel).checked_add(1)?;
        self.shared
            .active
            .compare_exchange(0, epoch, AcqRel, Acquire)
            .ok()?;
        Some(epoch)
    }
    pub fn current(&self, epoch: u64) -> bool {
        epoch != 0 && self.shared.active.load(Acquire) == epoch
    }
    pub fn detach(&self, epoch: u64) {
        let _ = self
            .shared
            .active
            .compare_exchange(epoch, 0, AcqRel, Acquire);
    }
    pub fn submit(&self, epoch: u64, pad: Pad, at: i64) -> bool {
        if !self.current(epoch) || at <= 0 {
            return false;
        }
        if self.tx.try_send(Sample { epoch, pad, at }).is_err() {
            self.detach(epoch);
            return false;
        }
        true
    }
    pub fn counters(&self) -> [u64; 4] {
        [
            self.shared.changes.load(Relaxed),
            self.shared.stale.load(Relaxed),
            self.shared.handoffs.load(Relaxed),
            self.shared.max_handoff_us.load(Relaxed),
        ]
    }
}

fn header(out: &mut [u8], kind: u16, seq: u32, elapsed: f64) {
    out[..2].copy_from_slice(&kind.to_le_bytes());
    out[2..6].copy_from_slice(&seq.to_le_bytes());
    out[6..14].copy_from_slice(&elapsed.to_le_bytes());
    out[14] = 1;
}

pub fn report(pad: Pad, seq: u32, elapsed: f64) -> [u8; 38] {
    let mut out = [0; 38];
    header(&mut out, 2, seq, elapsed);
    let b = pad.buttons;
    let wire = ((b & 15) << 8)
        | ((b & 0x30) >> 2)
        | ((b & 0xc0) << 8)
        | ((b & 0x0300) << 4)
        | ((b & 0x0400) >> 9)
        | ((b & 0xf000) >> 8);
    out[16..18].copy_from_slice(&wire.to_le_bytes());
    for (chunk, axis) in out[18..26]
        .chunks_exact_mut(2)
        .zip([pad.lx, pad.ly, pad.rx, pad.ry])
    {
        chunk.copy_from_slice(&axis.max(-32767).to_le_bytes());
    }
    out[26..28].copy_from_slice(&(u16::from(pad.lt) * 257).to_le_bytes());
    out[28..30].copy_from_slice(&(u16::from(pad.rt) * 257).to_le_bytes());
    out[30..34].copy_from_slice(&1u32.to_le_bytes());
    out[34..].copy_from_slice(&1u32.to_be_bytes());
    out
}

impl Writer {
    pub fn totals(&self) -> (u64, u64) {
        (
            self.shared.handoffs.load(Relaxed),
            self.shared.total_handoff_us.load(Relaxed),
        )
    }
    fn revoke(&mut self) {
        let _ = self
            .shared
            .active
            .compare_exchange(self.epoch, 0, AcqRel, Acquire);
        self.neutral_pending |= !self.previous.neutral();
        self.epoch = 0;
    }
    fn send(&mut self, pad: Pad, now: i64, send: &mut impl FnMut(&[u8]) -> bool) -> bool {
        let seq = self.sequence.wrapping_add(1);
        let packet = report(pad, seq, elapsed_ms(now, self.origin, self.hz));
        if !send(&packet) {
            return false;
        }
        if pad != self.previous {
            self.shared.changes.fetch_add(1, Relaxed);
        }
        self.previous = pad;
        self.sequence = seq;
        true
    }
    pub fn drain(&mut self, open: bool, mut send: impl FnMut(&[u8]) -> bool) {
        self.shared.online.store(open, Release);
        if !open {
            self.shared.active.store(0, Release);
            self.revoke();
            self.initialized = false;
            return;
        }
        let active = self.shared.active.load(Acquire);
        if active != self.epoch {
            self.neutral_pending |= !self.previous.neutral();
            self.epoch = active;
        }
        if !self.initialized && (active != 0 || self.neutral_pending) {
            self.origin = qpc_now();
            let mut info = [0; 15];
            header(&mut info, 8, 0, 0.0);
            if !send(&info) {
                self.revoke();
                return;
            }
            self.initialized = true;
            self.sequence = 0;
        }
        if self.neutral_pending {
            if !self.send(Pad::default(), qpc_now(), &mut send) {
                return;
            }
            self.neutral_pending = false;
        }
        for _ in 0..32 {
            let Ok(s) = self.rx.try_recv() else { break };
            if s.epoch != self.epoch || s.epoch != self.shared.active.load(Acquire) {
                self.shared.stale.fetch_add(1, Relaxed);
                continue;
            }
            let now = qpc_now();
            if s.at > now || now.saturating_sub(s.at) > self.hz / 20 {
                self.shared.stale.fetch_add(1, Relaxed);
                self.revoke();
                break;
            }
            if !self.send(s.pad, now, &mut send) {
                self.revoke();
                break;
            }
            self.shared.handoffs.fetch_add(1, Relaxed);
            self.shared
                .total_handoff_us
                .fetch_add(((now - s.at) as u64) * 1_000_000 / self.hz as u64, Relaxed);
            self.shared
                .max_handoff_us
                .fetch_max(((now - s.at) as u64) * 1_000_000 / self.hz as u64, Relaxed);
        }
    }

    pub fn close(&mut self, mut send: impl FnMut(&[u8]) -> bool) {
        self.shared.online.store(false, Release);
        self.shared.active.store(0, Release);
        self.revoke();
        if self.neutral_pending && self.initialized {
            self.neutral_pending = !self.send(Pad::default(), qpc_now(), &mut send);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn physicality_endian_and_axis_extrema() {
        let packet = report(
            Pad {
                buttons: 0xf7ff,
                lt: 255,
                rt: 1,
                lx: i16::MIN,
                ..Pad::default()
            },
            42,
            2.0,
        );
        assert_eq!(&packet[16..20], &[0xfe, 0xff, 1, 128]);
        assert_eq!(&packet[26..], &[255, 255, 1, 1, 1, 0, 0, 0, 0, 0, 0, 1]);
    }
    #[test]
    fn detached_samples_are_invalid_and_a_new_writer_starts_neutral() {
        let (tx, mut writer) = channel();
        let lease = tx.attach().unwrap();
        assert!(tx.attach().is_none());
        let down = Pad {
            buttons: 1,
            ..Pad::default()
        };
        assert!(tx.submit(lease, down, qpc_now()));
        writer.drain(true, |_| true);
        assert!(tx.submit(lease, down, qpc_now()));
        tx.detach(lease);
        let next = tx.attach().unwrap();
        assert_ne!(lease, next);
        assert!(!tx.submit(lease, down, qpc_now()));
        let mut packets = vec![];
        writer.drain(true, |p| {
            packets.push(p.to_vec());
            true
        });
        assert_eq!(packets.len(), 1);
        assert_eq!(&packets[0][16..30], &[0; 14]);
    }
}
