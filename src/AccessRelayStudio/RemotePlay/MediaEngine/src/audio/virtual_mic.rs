//! The USB capture callback owns the virtual microphone clock. Only this
//! dedicated pipe thread may block on the host; the capture worker never does.
use super::{capture::sanitize, tap};
use crate::d3d12::qpc_now;
use std::{
    env, fs,
    io::{BufRead, BufReader, Read, Write},
    os::windows::process::CommandExt,
    process::{Child, Command, Stdio},
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicU64, Ordering::*},
        mpsc::{self, SyncSender, TrySendError},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

pub(super) const BLOCK: usize = 480;
const CAPACITY: usize = 32;
const LEGACY_HOST: &str =
    "Install the Experimental virtual microphone helper before using this route.";
const ATTACH_FAILURE: &str =
    "Windows did not attach the virtual microphone. Check the virtual device driver.";
static OPEN: AtomicBool = AtomicBool::new(false);
struct Owner;
impl Drop for Owner {
    fn drop(&mut self) {
        OPEN.store(false, Release);
    }
}

fn valid_identity(text: &str) -> bool {
    let id = text.trim_start_matches('\u{feff}').trim();
    if id == "1209:0001 PRIVATE-TEST" {
        return true;
    }
    let Some((vendor, product)) = id.split_once(':') else {
        return false;
    };
    if vendor.len() != 4
        || product.len() != 4
        || !vendor
            .bytes()
            .chain(product.bytes())
            .all(|c| c.is_ascii_hexdigit())
    {
        return false;
    }
    let (Ok(vid), Ok(pid)) = (
        u16::from_str_radix(vendor, 16),
        u16::from_str_radix(product, 16),
    ) else {
        return false;
    };
    !matches!(vid, 0 | u16::MAX) && !matches!(pid, 0 | u16::MAX) && (vid != 0x1209 || pid >= 0x2000)
}

struct Block {
    epoch: u64,
    id: u64,
    pcm: [f32; BLOCK],
}
struct State {
    epoch: AtomicU64,
    completed: AtomicU64,
}
impl State {
    fn clear(&self, sequence: u64) -> u64 {
        let epoch = self.epoch.fetch_add(1, AcqRel) + 1;
        self.completed.store(sequence, Release);
        epoch
    }
}

fn handshake(output: impl Read) -> Result<(), String> {
    let mut answer = String::new();
    BufReader::new(output.take(128))
        .read_line(&mut answer)
        .map_err(|_| ATTACH_FAILURE)?;
    match answer.trim_end() {
        "READY V2" => Ok(()),
        "READY" => Err(LEGACY_HOST.into()),
        _ => Err(ATTACH_FAILURE.into()),
    }
}

fn write_blocks(
    input: &mut impl Write,
    blocks: impl IntoIterator<Item = Block>,
    state: &State,
    mut observe: impl FnMut(Option<&[f32; BLOCK]>),
) -> std::io::Result<()> {
    let mut bytes = [0u8; BLOCK * 4 + 1];
    bytes[0] = 1;
    let mut epoch = 1;
    for block in blocks {
        let current = state.epoch.load(Acquire);
        if epoch != current {
            input.write_all(&[0])?;
            observe(None);
            epoch = current;
        }
        if current != block.epoch || block.id == 0 {
            continue;
        }
        for (dst, v) in bytes[1..].chunks_exact_mut(4).zip(&block.pcm) {
            dst.copy_from_slice(&v.to_le_bytes());
        }
        input.write_all(&bytes)?;
        if state.epoch.load(Acquire) == block.epoch {
            observe(Some(&block.pcm));
            // A clear can retire later queued blocks after the epoch check.
            // Never roll completion back to this older write.
            state.completed.fetch_max(block.id, Release);
        }
    }
    Ok(())
}

pub(super) struct Pipe {
    _owner: Owner,
    child: Child,
    tx: Option<SyncSender<Block>>,
    writer: Option<JoinHandle<()>>,
    state: Arc<State>,
    sequence: u64,
}
impl Pipe {
    pub fn open(prime_ms: usize, cancelled: impl Fn() -> bool) -> Result<Self, String> {
        // Stop and Start may arrive together. Let the previous owned helper
        // finish closing before deciding the endpoint is busy.
        let deadline = Instant::now() + Duration::from_millis(1600);
        while OPEN.compare_exchange(false, true, AcqRel, Acquire).is_err() {
            if cancelled() {
                return Err("Voice cancelled.".into());
            }
            if Instant::now() >= deadline {
                return Err("The virtual microphone is already in use.".into());
            }
            thread::park_timeout(Duration::from_millis(10));
        }
        let owner = Owner;
        let exe = env::current_exe().map_err(|_| "Cannot locate the Studio installation.")?;
        let dir = exe
            .parent()
            .ok_or("Studio installation directory unavailable.")?
            .join("VirtualMicrophone");
        let host = dir.join("AccessRelay.VirtualMicHost.exe");
        let usbip = dir.join("usbip.exe");
        if !host.is_file() || !usbip.is_file() {
            return Err(
                "Virtual microphone files are missing. See the virtual device build instructions."
                    .into(),
            );
        }
        let id = dir.join("AccessRelay.VirtualMicUsbId.txt");
        if !fs::metadata(&id).is_ok_and(|m| m.len() < 1024)
            || !fs::read_to_string(&id).is_ok_and(|s| valid_identity(&s))
        {
            return Err("Virtual microphone output requires a configured USB identity.".into());
        }
        if cancelled() {
            return Err("Voice cancelled.".into());
        }
        let child = Command::new(host)
            .current_dir(&dir)
            .arg(usbip)
            .creation_flags(0x08000000)
            .env("ACCESSRELAY_MIC_PRIME_MS", prime_ms.to_string())
            .env("ACCESSRELAY_MIC_PROTOCOL", "2")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|e| format!("Cannot start the bundled virtual microphone ({e})."))?;
        let (tx, rx) = mpsc::sync_channel::<Block>(CAPACITY);
        let (ready, signal) = mpsc::sync_channel(1);
        let state = Arc::new(State {
            epoch: 1.into(),
            completed: 0.into(),
        });
        let mut pipe = Self {
            _owner: owner,
            child,
            tx: Some(tx),
            writer: None,
            state: state.clone(),
            sequence: 0,
        };
        let mut input = pipe
            .child
            .stdin
            .take()
            .ok_or("Virtual microphone input unavailable.")?;
        let output = pipe
            .child
            .stdout
            .take()
            .ok_or("Virtual microphone handshake unavailable.")?;
        pipe.writer = Some(
            thread::Builder::new()
                .name("ar-virtual-mic".into())
                .spawn(move || {
                    if let Err(error) = handshake(output) {
                        let _ = ready.send(Err(error));
                        return;
                    }
                    if ready.send(Ok(())).is_err() {
                        return;
                    }
                    let mut outbound = tap::Outbound::default();
                    let _ = write_blocks(&mut input, rx, &state, |frame| match frame {
                        Some(pcm) => outbound.offer(pcm, qpc_now()),
                        None => outbound = Default::default(),
                    });
                })
                .map_err(|e| format!("Cannot start virtual microphone writer ({e})."))?,
        );
        let deadline = Instant::now() + Duration::from_secs(20);
        while !cancelled() {
            if Instant::now() >= deadline {
                return Err("Windows did not attach the virtual microphone in time.".into());
            }
            match signal.recv_timeout(Duration::from_millis(20)) {
                Ok(Ok(())) => return Ok(pipe),
                Ok(Err(e)) => return Err(e),
                Err(mpsc::RecvTimeoutError::Timeout) => {}
                Err(_) => return Err(ATTACH_FAILURE.into()),
            }
        }
        Err("Voice cancelled.".into())
    }
    pub fn check(&mut self) -> Result<(), String> {
        if self.writer.as_ref().is_some_and(|w| w.is_finished())
            || self.child.try_wait().map_err(|e| e.to_string())?.is_some()
        {
            return Err("The virtual microphone stopped.".into());
        }
        Ok(())
    }
    pub fn push(&mut self, samples: &[f32; BLOCK]) -> Result<bool, String> {
        let block = Block {
            epoch: self.state.epoch.load(Acquire),
            id: self.sequence + 1,
            pcm: samples.map(sanitize),
        };
        match self
            .tx
            .as_ref()
            .ok_or("The virtual microphone closed.")?
            .try_send(block)
        {
            Ok(()) => {
                self.sequence += 1;
                Ok(true)
            }
            Err(TrySendError::Full(_)) => Ok(false),
            Err(_) => Err("The virtual microphone stopped.".into()),
        }
    }
    pub fn drained(&self) -> bool {
        self.sequence == self.state.completed.load(Acquire)
    }
    pub fn clear(&mut self) {
        let epoch = self.state.clear(self.sequence);
        // A full queue already guarantees that the writer wakes and observes
        // the changed epoch. An empty queue needs a wake-up record.
        if let Some(tx) = &self.tx {
            let _ = tx.try_send(Block {
                epoch,
                id: 0,
                pcm: [0.; BLOCK],
            });
        }
    }
}
impl Drop for Pipe {
    fn drop(&mut self) {
        self.clear();
        self.tx.take();
        // Only the helper launched by this instance may be terminated.
        let deadline = Instant::now() + Duration::from_secs(1);
        while Instant::now() < deadline {
            if self.child.try_wait().ok().flatten().is_some() {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }
        if self.child.try_wait().ok().flatten().is_none() {
            let _ = self.child.kill();
        }
        let deadline = Instant::now() + Duration::from_millis(500);
        if let Some(t) = self.writer.take() {
            while !t.is_finished() && Instant::now() < deadline {
                thread::sleep(Duration::from_millis(5));
            }
            if t.is_finished() {
                let _ = t.join();
            }
        }
        let _ = self.child.try_wait();
    }
}

#[cfg(test)]
mod checks {
    use super::*;

    #[test]
    fn only_the_framed_helper_can_complete_startup() {
        for greeting in ["READY V2\n", "READY V2\r\n"] {
            handshake(greeting.as_bytes()).unwrap();
        }
        assert_eq!(handshake("READY\n".as_bytes()).unwrap_err(), LEGACY_HOST);
        for invalid in ["", "READY V", "READY V3\n", "other\nREADY V2\n"] {
            assert_eq!(handshake(invalid.as_bytes()).unwrap_err(), ATTACH_FAILURE);
        }
    }

    #[test]
    fn clear_during_completion_emits_one_reset_and_never_rewinds_the_drain_counter() {
        let state = State {
            epoch: 1.into(),
            completed: 0.into(),
        };
        let frame = |epoch, id, value| Block {
            epoch,
            id,
            pcm: [value; BLOCK],
        };
        let blocks = [
            frame(1, 1, 0.25),
            frame(1, 2, 0.75),
            frame(2, 0, 0.0),
            frame(2, 3, -0.5),
        ];
        let mut bytes = Vec::new();
        let mut observed = Vec::new();
        write_blocks(&mut bytes, blocks, &state, |pcm| {
            observed.push(pcm.map(|samples| samples[0]));
            if observed.len() == 1 {
                // Pause the writer between its last epoch check and completion.
                assert_eq!(state.clear(2), 2);
            } else {
                assert_eq!(state.completed.load(Acquire), 2);
            }
        })
        .unwrap();
        assert_eq!(state.completed.load(Acquire), 3);
        assert_eq!(observed, [Some(0.25), None, Some(-0.5)]);
        let size = BLOCK * 4 + 1;
        assert_eq!(bytes.len(), 2 * size + 1);
        assert_eq!(bytes[size], 0);
        for (start, value) in [(0, 0.25_f32), (size + 1, -0.5)] {
            assert_eq!(bytes[start], 1);
            assert!(
                bytes[start + 1..start + size]
                    .chunks_exact(4)
                    .all(|sample| sample == &value.to_le_bytes())
            );
        }
    }

    #[test]
    fn a_partial_write_does_not_acknowledge_or_publish_audio() {
        let state = State {
            epoch: 1.into(),
            completed: 0.into(),
        };
        let block = Block {
            epoch: 1,
            id: 1,
            pcm: [0.25; BLOCK],
        };
        let mut short = [0_u8; 8];
        assert!(
            write_blocks(&mut &mut short[..], [block], &state, |_| {
                panic!("partial audio reached the outbound tap")
            })
            .is_err()
        );
        assert_eq!(state.completed.load(Acquire), 0);
    }
}
