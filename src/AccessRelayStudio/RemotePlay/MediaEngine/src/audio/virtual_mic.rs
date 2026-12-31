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
                    let mut answer = String::new();
                    let mut reader = BufReader::new(output.take(128));
                    if reader.read_line(&mut answer).is_err() {
                        return;
                    }
                    if answer.trim_end() == "READY" {
                        let _ = ready.send(Err(LEGACY_HOST.to_string()));
                        return;
                    }
                    if answer.trim_end() != "READY V2" || ready.send(Ok(())).is_err() {
                        return;
                    }
                    let mut bytes = [0u8; BLOCK * 4 + 1];
                    bytes[0] = 1;
                    let mut outbound = tap::Outbound::default();
                    let mut epoch = 1;
                    while let Ok(block) = rx.recv() {
                        let current = state.epoch.load(Acquire);
                        if epoch != current {
                            if input.write_all(&[0]).is_err() {
                                break;
                            }
                            outbound = Default::default();
                            epoch = current;
                        }
                        if current != block.epoch || block.id == 0 {
                            continue;
                        }
                        for (dst, v) in bytes[1..].chunks_exact_mut(4).zip(&block.pcm) {
                            dst.copy_from_slice(&v.to_le_bytes());
                        }
                        if input.write_all(&bytes).is_err() {
                            break;
                        }
                        if state.epoch.load(Acquire) == block.epoch {
                            outbound.offer(&block.pcm, qpc_now());
                            state.completed.store(block.id, Release);
                        }
                    }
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
        let epoch = self.state.epoch.fetch_add(1, AcqRel) + 1;
        self.state.completed.store(self.sequence, Release);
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
