//! Cue generation and device work are independent of the polling and deadline owner.
use super::{devices::Vibration, ms_ticks};
use crate::{
    audio::{SAMPLE_RATE, WasapiOutput},
    d3d12::{qpc_frequency, qpc_now},
    platform::Handle,
};
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicU64, Ordering::*},
        mpsc::{self, Receiver, SyncSender},
    },
    thread::{self, JoinHandle},
    time::Duration,
};

#[repr(usize)]
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Profile,
    Locked,
    Released,
    Test,
}
impl Kind {
    fn ms(self) -> usize {
        [120, 40, 80, 100][self as usize]
    }
    fn render(self, volume: f64) -> Vec<f32> {
        let frames = SAMPLE_RATE * self.ms() / 1000;
        let (a, b) = [(440., 660.), (660., 660.), (880., 1100.), (660., 880.)][self as usize];
        let length = if self == Self::Locked {
            frames
        } else {
            frames / 2
        };
        let mut out = Vec::with_capacity(frames * 2);
        for i in 0..frames {
            let t = i % length;
            let amp = (t.min(length - 1 - t) as f64 / (SAMPLE_RATE as f64 * 0.005)).min(1.);
            let freq = if i < length { a } else { b };
            let x = 0.25
                * volume
                * amp
                * (std::f64::consts::TAU * freq * t as f64 / SAMPLE_RATE as f64).sin();
            out.extend([x as f32; 2]);
        }
        out
    }
}
struct Cue {
    kind: Kind,
    epoch: u64,
    device: u64,
    at: i64,
}
struct State {
    epoch: AtomicU64,
    stop: AtomicBool,
    played: AtomicU64,
    lost: AtomicU64,
    wake: Handle,
}
pub struct Feedback {
    tx: SyncSender<Cue>,
    state: Arc<State>,
    recent: [Option<(u64, i64)>; 4],
    worker: Option<JoinHandle<()>>,
}
impl Feedback {
    pub fn new(volume: f64, strength: f64, vibration: SyncSender<Vibration>) -> Option<Self> {
        if !(0.0..=1.0).contains(&volume)
            || !(0.0..=0.5).contains(&strength)
            || (volume == 0. && strength == 0.)
        {
            return None;
        }
        let state = Arc::new(State {
            epoch: AtomicU64::new(1),
            stop: AtomicBool::new(false),
            played: AtomicU64::new(0),
            lost: AtomicU64::new(0),
            wake: Handle::event(false)?,
        });
        let shared = state.clone();
        let (tx, rx) = mpsc::sync_channel(8);
        let worker = thread::Builder::new()
            .name("ar-feedback".into())
            .spawn(move || {
                run(&shared, rx, vibration, volume, (strength * 65535.) as u16);
            })
            .ok()?;
        Some(Self {
            tx,
            state,
            recent: [None; 4],
            worker: Some(worker),
        })
    }
    pub fn cancel(&mut self) {
        self.recent = [None; 4];
        self.state.epoch.fetch_add(1, AcqRel);
        self.state.wake.signal();
    }
    pub fn post(&mut self, kind: Kind, id: u64, device: u64, now: i64, hz: i64) {
        let previous = &mut self.recent[kind as usize];
        if previous.is_some_and(|(token, then)| {
            token == id || now.saturating_sub(then) < ms_ticks(120., hz)
        }) {
            return;
        }
        *previous = Some((id, now));
        let cue = Cue {
            kind,
            device,
            epoch: self.state.epoch.load(Acquire),
            at: now,
        };
        if self.tx.try_send(cue).is_err() {
            self.state.lost.fetch_add(1, Relaxed);
        }
    }
    pub fn counters(&self) -> (u64, u64) {
        (
            self.state.played.load(Relaxed),
            self.state.lost.load(Relaxed),
        )
    }
}
impl Drop for Feedback {
    fn drop(&mut self) {
        self.state.stop.store(true, Release);
        self.cancel();
        if let Some(t) = self.worker.take() {
            let _ = t.join();
        }
    }
}
fn run(s: &State, rx: Receiver<Cue>, haptics: SyncSender<Vibration>, volume: f64, strength: u16) {
    let sounds =
        [Kind::Profile, Kind::Locked, Kind::Released, Kind::Test].map(|k| k.render(volume));
    let mut audio = None;
    let hz = qpc_frequency();
    let mut epoch = s.epoch.load(Acquire);
    while !s.stop.load(Acquire) {
        if epoch != s.epoch.load(Acquire) {
            audio = None;
            epoch = s.epoch.load(Acquire);
        }
        let Ok(cue) = rx.recv_timeout(Duration::from_millis(100)) else {
            continue;
        };
        let now = qpc_now();
        if s.stop.load(Acquire)
            || cue.epoch != s.epoch.load(Acquire)
            || now < cue.at
            || now - cue.at > hz / 2
        {
            s.lost.fetch_add(1, Relaxed);
            continue;
        }
        if epoch != cue.epoch {
            epoch = cue.epoch;
            audio = None;
        }
        let until = now + ms_ticks(cue.kind.ms() as f64, hz);
        let mut ok = true;
        if volume > 0. {
            let output = audio.get_or_insert_with(|| WasapiOutput::start(false));
            if !output.enqueue_stereo(&sounds[cue.kind as usize]) {
                audio = None;
                ok = false;
            }
        }
        if strength > 0
            && haptics
                .try_send(Vibration {
                    epoch: cue.device,
                    until,
                    strength,
                })
                .is_err()
        {
            ok = false;
        }
        while !s.stop.load(Acquire) && s.epoch.load(Acquire) == cue.epoch {
            let remaining = until - qpc_now();
            if remaining <= 0 {
                break;
            }
            s.wake.wait((remaining * 1000 / hz).max(1) as u32);
        }
        if strength > 0 {
            let _ = haptics.try_send(Vibration {
                epoch: cue.device,
                until: 0,
                strength: 0,
            });
        }
        if ok && s.epoch.load(Acquire) == cue.epoch {
            s.played.fetch_add(1, Relaxed);
        } else {
            s.lost.fetch_add(1, Relaxed);
        }
    }
}

#[cfg(test)]
mod checks {
    use super::*;

    #[test]
    fn cues_are_bounded_stereo_with_silent_edges_and_linear_volume() {
        for (kind, ms) in [
            (Kind::Profile, 120),
            (Kind::Locked, 40),
            (Kind::Released, 80),
            (Kind::Test, 100),
        ] {
            let full = kind.render(1.0);
            let half = kind.render(0.5);
            assert_eq!(full.len(), 2 * SAMPLE_RATE * ms / 1000);
            assert_eq!(full.len(), half.len());
            assert_eq!(full[0], 0.0);
            assert_eq!(full[full.len() - 1], 0.0);
            assert!(full.iter().any(|x| x.abs() > 0.2));
            assert!(
                full.chunks_exact(2)
                    .all(|f| f[0] == f[1] && f[0].abs() <= 0.25)
            );
            assert!(full.iter().zip(half).all(|(&x, y)| x * 0.5 == y));
            assert!(kind.render(0.0).iter().all(|&x| x == 0.0));
        }
    }
}
