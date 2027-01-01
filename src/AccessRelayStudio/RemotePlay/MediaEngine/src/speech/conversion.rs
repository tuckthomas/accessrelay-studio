//! Live conversion. The device thread only copies into reusable blocks and drains
//! completed blocks. All model I/O, including pipe backpressure, lives off that thread.
use super::{
    process::{Launch, Worker},
    wire,
};
use serde::Deserialize;
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicUsize, Ordering},
        mpsc::{self, Receiver, SyncSender, TryRecvError},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
const BLOCK: usize = 7680; // 160 ms, 48 kHz mono.
const MAX_REPLY: usize = 48000;
const WAITING: usize = 2;
const POOL: usize = WAITING + 2; // queued + in flight + partial capture
const OVERRUN: &str = "The selected voice model cannot keep up with the microphone.";
const CLOSED: &str = "The selected voice model stopped.";

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Config {
    launch: Launch,
    prime_ms: usize,
}
struct Block {
    samples: Box<[f32]>,
    count: usize,
    end_qpc: i64,
}
impl Block {
    fn new() -> Self {
        Self {
            samples: vec![0.; MAX_REPLY].into_boxed_slice(),
            count: 0,
            end_qpc: 0,
        }
    }
    fn convert(
        mut self,
        worker: &mut Worker,
        cancelled: impl Fn() -> bool,
    ) -> Result<Self, String> {
        worker.request(Duration::from_secs(8), cancelled, move |input, output| {
            wire::write_f32(input, &self.samples[..BLOCK])?;
            wire::flush(input)?;
            self.count = wire::length(output, MAX_REPLY)?;
            wire::read_f32(output, &mut self.samples[..self.count])?;
            Ok(self)
        })
    }
}
#[derive(Default)]
struct State {
    cancel: AtomicBool,
    queued: AtomicUsize,
}
pub(crate) struct Model {
    prime_ms: usize,
    pending: Block,
    spare: Vec<Block>,
    last_qpc: i64,
    outstanding: usize,
    discard: usize,
    submit: Option<SyncSender<Block>>,
    replies: Receiver<Result<Block, String>>,
    state: Arc<State>,
    io: Option<JoinHandle<()>>,
}
impl Model {
    pub fn open(config: serde_json::Value, cancelled: impl Fn() -> bool) -> Result<Self, String> {
        let Config { launch, prime_ms } =
            serde_json::from_value(config).map_err(|_| "Invalid voice model settings.")?;
        if prime_ms > 1000
            || !matches!(
                launch.args.first().map(String::as_str),
                Some("--engine" | "--reference" | "-I")
            )
        {
            return Err("Invalid voice model or startup buffer.".into());
        }
        let mut worker = Worker::open(&launch, Duration::from_secs(170), &cancelled)?;
        let (submit, recv) = mpsc::sync_channel::<Block>(WAITING);
        let (send, replies) = mpsc::sync_channel(POOL);
        let state = Arc::new(State::default());
        let active = state.clone();
        let io = thread::Builder::new()
            .name("ar-neural-voice".into())
            .spawn(move || {
                let stopped = || active.cancel.load(Ordering::Acquire);
                while let Ok(packet) = recv.recv() {
                    active.queued.fetch_sub(1, Ordering::AcqRel);
                    if stopped() {
                        break;
                    }
                    let result = packet.convert(&mut worker, stopped);
                    let failed = result.is_err();
                    if send.try_send(result).is_err() || failed {
                        break;
                    }
                }
            })
            .map_err(|_| "Cannot start voice conversion.")?;
        Ok(Self {
            prime_ms,
            pending: Block::new(),
            spare: (1..POOL).map(|_| Block::new()).collect(),
            last_qpc: 0,
            outstanding: 0,
            discard: 0,
            submit: Some(submit),
            replies,
            state,
            io: Some(io),
        })
    }
    pub fn prime_ms(&self) -> usize {
        self.prime_ms
    }
    /// Flush partial input and fence every in-flight reply at a mute/profile boundary.
    /// The caller supplies silence to push the model's own lookahead through.
    pub fn discard_pending(&mut self) {
        self.pending.samples[..BLOCK].fill(0.);
        self.pending.count = 0;
        self.pending.end_qpc = 0;
        self.last_qpc = 0;
        self.discard = self.outstanding;
    }
    pub fn full(&self) -> bool {
        self.spare.is_empty() || self.state.queued.load(Ordering::Acquire) >= WAITING
    }
    fn queue(&mut self) -> Result<(), String> {
        let sender = self.submit.as_ref().ok_or(CLOSED)?;
        let empty = self.spare.pop().ok_or(OVERRUN)?;
        let packet = std::mem::replace(&mut self.pending, empty);
        self.state.queued.fetch_add(1, Ordering::AcqRel);
        if let Err(error) = sender.try_send(packet) {
            self.state.queued.fetch_sub(1, Ordering::AcqRel);
            return Err(match error {
                mpsc::TrySendError::Full(_) => OVERRUN,
                mpsc::TrySendError::Disconnected(_) => CLOSED,
            }
            .into());
        }
        self.outstanding += 1;
        Ok(())
    }
    pub fn push(&mut self, mut samples: &[f32], end_qpc: i64) -> Result<(), String> {
        while !samples.is_empty() {
            let at = self.pending.count;
            let count = (BLOCK - at).min(samples.len());
            self.pending.samples[at..at + count].copy_from_slice(&samples[..count]);
            self.pending.count += count;
            self.pending.end_qpc = end_qpc;
            samples = &samples[count..];
            if self.pending.count == BLOCK {
                self.queue()?;
            }
        }
        Ok(())
    }
    pub fn read(&mut self, mut sink: impl FnMut(&[f32])) -> Result<(), String> {
        loop {
            let mut packet = match self.replies.try_recv() {
                Ok(result) => result?,
                Err(TryRecvError::Empty) => break,
                Err(TryRecvError::Disconnected) => return Err(CLOSED.into()),
            };
            self.outstanding -= 1;
            if self.discard > 0 {
                self.discard -= 1;
                packet.samples.fill(0.);
                packet.end_qpc = 0;
                packet.count = 0;
                self.spare.push(packet);
                continue;
            }
            // A discontinuity must not resurrect a block from before a clock reset.
            if packet.end_qpc > 0 && packet.end_qpc < self.last_qpc {
                return Err("Voice sample timestamps moved backwards.".into());
            }
            self.last_qpc = packet.end_qpc.max(self.last_qpc);
            if packet.count != 0 {
                sink(&packet.samples[..packet.count]);
            }
            packet.count = 0;
            packet.end_qpc = 0;
            self.spare.push(packet);
        }
        Ok(())
    }
    pub fn finish(
        &mut self,
        mut sink: impl FnMut(&[f32]),
        cancelled: impl Fn() -> bool,
    ) -> Result<(), String> {
        let start = Instant::now();
        let mut tail = 4;
        while tail != 0 || self.outstanding != 0 {
            if cancelled() {
                return Err("Voice conversion cancelled.".into());
            }
            self.read(&mut sink)?;
            // Keep the completed part of a recording if the model stalls in its lookahead.
            if start.elapsed() >= Duration::from_secs(5) {
                break;
            }
            if tail > 0 && !self.full() {
                self.pending.samples[self.pending.count..BLOCK].fill(0.);
                self.queue()?;
                tail -= 1;
            } else if self.outstanding != 0 {
                thread::sleep(Duration::from_millis(2));
            }
        }
        self.stop();
        Ok(())
    }
    fn stop(&mut self) {
        self.state.cancel.store(true, Ordering::Release);
        self.submit.take();
        if let Some(io) = self.io.take() {
            let _ = io.join();
        }
    }
}
impl Drop for Model {
    fn drop(&mut self) {
        self.stop();
    }
}

#[cfg(test)]
mod checks {
    use super::*;
    fn fixture() -> (Model, Receiver<Block>, SyncSender<Result<Block, String>>) {
        let (submit, recv) = mpsc::sync_channel(WAITING);
        let (send, replies) = mpsc::sync_channel(POOL);
        let model = Model {
            prime_ms: 40,
            pending: Block::new(),
            spare: (1..POOL).map(|_| Block::new()).collect(),
            last_qpc: 0,
            outstanding: 0,
            discard: 0,
            submit: Some(submit),
            replies,
            state: Arc::new(State::default()),
            io: None,
        };
        (model, recv, send)
    }

    #[test]
    fn slow_failed_and_reopened_workers_never_share_audio() {
        let (mut slow, queue, replies) = fixture();
        slow.push(&vec![0.25; BLOCK * WAITING], 100).unwrap();
        assert!(slow.full());
        assert_eq!(slow.push(&vec![0.5; BLOCK], 101).unwrap_err(), OVERRUN);
        assert_eq!(slow.outstanding, WAITING);
        assert_eq!(slow.state.queued.load(Ordering::Acquire), WAITING);
        let late = queue.try_recv().unwrap();
        drop(slow);
        assert!(replies.try_send(Ok(late)).is_err());

        let (mut failed, queue, replies) = fixture();
        failed.push(&vec![0.75; BLOCK], 200).unwrap();
        let _ = queue.try_recv().unwrap();
        assert!(replies.try_send(Err("model error".into())).is_ok());
        assert_eq!(
            failed
                .read(|_| panic!("failed model returned audio"))
                .unwrap_err(),
            "model error"
        );
        drop(failed);

        let (mut fresh, queue, replies) = fixture();
        fresh.push(&vec![-0.25; BLOCK - 3], 1).unwrap();
        assert!(queue.try_recv().is_err());
        fresh.push(&[-0.5; 3], 2).unwrap();
        let packet = queue.try_recv().unwrap();
        fresh.state.queued.fetch_sub(1, Ordering::AcqRel);
        assert_eq!(packet.end_qpc, 2);
        assert!(replies.try_send(Ok(packet)).is_ok());
        let mut delivered = 0;
        fresh
            .read(|pcm| {
                delivered += 1;
                assert_eq!(pcm.len(), BLOCK);
                assert!(pcm[..BLOCK - 3].iter().all(|&x| x == -0.25));
                assert_eq!(&pcm[BLOCK - 3..], &[-0.5; 3]);
            })
            .unwrap();
        assert_eq!(delivered, 1);
        assert_eq!(fresh.spare.len(), POOL - 1);
    }

    #[test]
    fn mute_barrier_discards_queued_replies_and_partial_samples() {
        let (mut model, recv, send) = fixture();
        model.push(&vec![0.1; BLOCK * 2 + 20], 10).unwrap();
        assert!(model.full());
        model.discard_pending();
        assert_eq!(model.pending.count, 0);
        assert!(model.pending.samples[..BLOCK].iter().all(|s| *s == 0.));
        for _ in 0..WAITING {
            let packet = recv.try_recv().unwrap();
            model.state.queued.fetch_sub(1, Ordering::AcqRel);
            assert!(send.try_send(Ok(packet)).is_ok());
        }
        model
            .read(|_| panic!("A pre-mute packet escaped."))
            .unwrap();
        assert!(!model.full());
        assert_eq!(model.outstanding, 0);
        assert_eq!(model.spare.len(), POOL - 1);
        model.push(&vec![0.5; BLOCK], 1).unwrap();
        let fresh = recv.try_recv().unwrap();
        model.state.queued.fetch_sub(1, Ordering::AcqRel);
        assert!(send.try_send(Ok(fresh)).is_ok());
        let mut count = 0;
        model
            .read(|samples| {
                count += samples.len();
                assert!(samples.iter().all(|&sample| sample == 0.5));
            })
            .unwrap();
        assert_eq!(count, BLOCK);
    }
}
