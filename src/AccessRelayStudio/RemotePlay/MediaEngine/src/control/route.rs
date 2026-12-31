//! Only the control owner can choose a destination. Changing routes tears down the previous
//! session first. The USB/IP child is the existing bundled host and owns the virtual device.
use super::{Pad, wire};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    platform::Handle,
};
use std::{
    io::{Read, Write},
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{ChildStdin, ChildStdout, Command, Stdio},
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering::*},
        mpsc::{self, Receiver, SyncSender},
    },
    thread::{self, JoinHandle, Thread},
    time::{Duration, Instant},
};

pub(crate) struct Remote {
    tx: wire::Sender,
    thread: Thread,
    stop: Arc<AtomicBool>,
    epoch: u64,
    next: i64,
}
impl Remote {
    pub fn new(tx: wire::Sender, thread: Thread, stop: Arc<AtomicBool>) -> Self {
        Self {
            tx,
            thread,
            stop,
            epoch: 0,
            next: 0,
        }
    }
    fn release(&mut self) {
        if self.epoch != 0 {
            self.tx.detach(std::mem::take(&mut self.epoch));
            self.thread.unpark();
        }
    }
    fn poll(&mut self, now: i64, hz: i64) -> u64 {
        if self.stop.load(Acquire) || !self.tx.online() {
            self.release();
            return 0;
        }
        if self.epoch != 0 && !self.tx.current(self.epoch) {
            self.epoch = 0;
            self.next = now + hz;
        }
        if self.epoch == 0 && now >= self.next {
            self.next = now + hz;
            self.epoch = self.tx.attach().unwrap_or_default();
            if self.epoch != 0 {
                self.thread.unpark();
            }
        }
        self.epoch
    }
    fn write(&mut self, pad: Pad, sampled: i64) -> bool {
        let ok = self.tx.submit(self.epoch, pad, sampled);
        self.thread.unpark();
        ok
    }
}
impl Drop for Remote {
    fn drop(&mut self) {
        self.release();
    }
}

#[derive(Default)]
struct State {
    online: AtomicU64,
    stopping: AtomicBool,
    busy: AtomicI64,
    failures: AtomicU64,
    max_us: AtomicU64,
}
struct Report {
    epoch: u64,
    at: i64,
    pad: Pad,
}
pub(crate) struct Usb {
    tx: SyncSender<Report>,
    state: Arc<State>,
    wake: Arc<Handle>,
    thread: Option<JoinHandle<()>>,
    last: Option<(u64, Pad)>,
}
impl Usb {
    pub fn start(app: PathBuf, notify: Arc<Handle>) -> Option<Self> {
        if !app.is_absolute()
            || !app
                .join("VirtualController/AccessRelay.VirtualXboxHost.exe")
                .is_file()
            || !app.join("VirtualMicrophone/usbip.exe").is_file()
        {
            return None;
        }
        let state = Arc::new(State::default());
        let wake = Arc::new(Handle::event(false)?);
        let (tx, mut input) = mpsc::sync_channel(32);
        let shared = state.clone();
        let cancel = wake.clone();
        let thread = thread::Builder::new()
            .name("ar-usbip".into())
            .spawn(move || {
                let mut epoch = 0u64;
                while !shared.stopping.load(Acquire) {
                    epoch = epoch.wrapping_add(1).max(1);
                    supervise(&app, &shared, &mut input, &cancel, &notify, epoch);
                    shared.online.store(0, Release);
                    notify.signal();
                    if shared.stopping.load(Acquire) {
                        break;
                    }
                    shared.failures.fetch_add(1, Relaxed);
                    cancel.wait(1000);
                }
            })
            .ok()?;
        Some(Self {
            tx,
            state,
            wake,
            thread: Some(thread),
            last: None,
        })
    }
    fn write(&mut self, epoch: u64, pad: Pad, at: i64) -> bool {
        if epoch == 0 || self.state.online.load(Acquire) != epoch {
            return false;
        }
        if self.last == Some((epoch, pad)) {
            return true;
        }
        if self.tx.try_send(Report { epoch, pad, at }).is_err() {
            let _ = self
                .state
                .online
                .compare_exchange(epoch, 0, AcqRel, Acquire);
            self.wake.signal();
            return false;
        }
        self.last = Some((epoch, pad));
        true
    }
}
impl Drop for Usb {
    fn drop(&mut self) {
        self.state.stopping.store(true, Release);
        self.state.online.store(0, Release);
        self.wake.signal();
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

fn transfer(
    mut output: ChildStdout,
    mut stdin: ChildStdin,
    rx: &mut Receiver<Report>,
    state: &State,
    notify: &Handle,
    epoch: u64,
) {
    let mut buf = [0u8; 7];
    if output.read_exact(&mut buf[..6]).is_err() || &buf[..5] != b"READY" {
        return;
    }
    match buf[5] {
        b'\n' => {}
        b'\r' if output.read_exact(&mut buf[6..]).is_ok() && buf[6] == b'\n' => {}
        _ => return,
    }
    if state.stopping.load(Acquire) || stdin.write_all(&[0; 12]).is_err() {
        return;
    }
    state.online.store(epoch, Release);
    notify.signal();
    let hz = qpc_frequency();
    while !state.stopping.load(Acquire) && state.online.load(Acquire) == epoch {
        let report = match rx.recv_timeout(Duration::from_millis(25)) {
            Ok(r) if r.epoch == epoch => r,
            Ok(_) | Err(mpsc::RecvTimeoutError::Timeout) => continue,
            Err(_) => break,
        };
        let now = qpc_now();
        if report.at > now
            || now.saturating_sub(report.at) > hz / 20
            || state.online.load(Acquire) != epoch
        {
            break;
        }
        state.busy.store(now, Release);
        if stdin.write_all(&report.pad.usb()).is_err() {
            break;
        }
        let elapsed = qpc_now().saturating_sub(report.at);
        state.busy.store(0, Release);
        state.max_us.fetch_max(
            (elapsed as u64).saturating_mul(1_000_000) / hz as u64,
            Relaxed,
        );
    }
    state.online.store(0, Release);
    notify.signal();
    let _ = stdin.write_all(&[0; 12]);
}

fn supervise(
    app: &Path,
    state: &State,
    rx: &mut Receiver<Report>,
    cancel: &Handle,
    notify: &Handle,
    epoch: u64,
) {
    let dir = app.join("VirtualController");
    let Ok(mut child) = Command::new(dir.join("AccessRelay.VirtualXboxHost.exe"))
        .arg(app.join("VirtualMicrophone/usbip.exe"))
        .current_dir(dir)
        .creation_flags(0x08000000)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
    else {
        return;
    };
    let (Some(stdin), Some(out)) = (child.stdin.take(), child.stdout.take()) else {
        let _ = child.kill();
        let _ = child.wait();
        return;
    };
    state.busy.store(0, Release);
    thread::scope(|scope| {
        let sink = thread::Builder::new()
            .name("ar-usbip-reports".into())
            .spawn_scoped(scope, move || {
                transfer(out, stdin, rx, state, notify, epoch)
            });
        let start = Instant::now();
        let mut started = false;
        let hz = qpc_frequency();
        while sink.as_ref().is_ok_and(|s| !s.is_finished()) && !state.stopping.load(Acquire) {
            if !matches!(child.try_wait(), Ok(None)) {
                break;
            }
            let ready = state.online.load(Acquire) == epoch;
            let busy = state.busy.load(Acquire);
            if started && !ready
                || !started && !ready && start.elapsed() > Duration::from_secs(15)
                || busy > 0 && qpc_now().saturating_sub(busy) > hz / 4
            {
                break;
            }
            started |= ready;
            cancel.wait(40);
        }
        state.online.store(0, Release);
        notify.signal();
        // EOF asks the host to release held controls, detach USB/IP and exit.
        let grace = Instant::now();
        while matches!(child.try_wait(), Ok(None)) && grace.elapsed() < Duration::from_millis(750) {
            cancel.wait(25);
        }
        if !matches!(child.try_wait(), Ok(Some(_))) {
            let _ = child.kill();
        }
        let _ = child.wait();
        if let Ok(t) = sink {
            let _ = t.join();
        }
    });
}

pub(crate) enum Route {
    Observe,
    Remote(Remote),
    Usb(Usb),
}
impl Route {
    pub fn epoch(&mut self, now: i64, hz: i64) -> u64 {
        match self {
            Self::Observe => 1,
            Self::Usb(u) => u.state.online.load(Acquire),
            Self::Remote(r) => r.poll(now, hz),
        }
    }
    pub fn remote(&self) -> bool {
        matches!(self, Self::Remote(_))
    }
    pub fn live(&self) -> bool {
        !matches!(self, Self::Observe)
    }
    pub fn send(&mut self, epoch: u64, pad: Pad, at: i64) -> bool {
        if epoch == 0 {
            return false;
        }
        match self {
            Self::Observe => true,
            Self::Remote(r) => r.epoch == epoch && r.write(pad, at),
            Self::Usb(u) => u.write(epoch, pad, at),
        }
    }
    pub fn metrics(&self) -> (u64, u64) {
        match self {
            Self::Observe => (0, 0),
            Self::Remote(r) => {
                let c = r.tx.counters();
                (c[1], c[3])
            }
            Self::Usb(u) => (u.state.failures.load(Relaxed), u.state.max_us.load(Relaxed)),
        }
    }
}
