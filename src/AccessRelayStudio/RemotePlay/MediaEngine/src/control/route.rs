//! Only the control owner can choose a destination. Changing routes tears down the previous
//! session first. The USB/IP child is the existing bundled host and owns the virtual device.
use super::{Pad, wire};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    platform::Handle,
    session::NetworkWake,
};
use std::{
    io::{Read, Write},
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering::*},
        mpsc::{self, Receiver, SyncSender},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

pub(crate) struct Remote {
    tx: wire::Sender,
    network: Arc<NetworkWake>,
    stop: Arc<AtomicBool>,
    epoch: u64,
    next: i64,
}
impl Remote {
    pub fn new(tx: wire::Sender, network: Arc<NetworkWake>, stop: Arc<AtomicBool>) -> Self {
        Self {
            tx,
            network,
            stop,
            epoch: 0,
            next: 0,
        }
    }
    fn release(&mut self) {
        if self.epoch != 0 {
            self.tx.detach(std::mem::take(&mut self.epoch));
            self.network.signal();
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
                self.network.signal();
            }
        }
        self.epoch
    }
    fn write(&mut self, pad: Pad, sampled: i64) -> bool {
        let ok = self.tx.submit(self.epoch, pad, sampled);
        self.network.signal();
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

fn read_ready(output: &mut impl Read) -> bool {
    let mut greeting = [0u8; 6];
    if output.read_exact(&mut greeting).is_err() {
        return false;
    }
    match &greeting {
        b"READY\n" => true,
        b"READY\r" => {
            let mut lf = [0u8; 1];
            output.read_exact(&mut lf).is_ok() && lf[0] == b'\n'
        }
        _ => false,
    }
}

fn transfer(
    mut output: impl Read,
    mut stdin: impl Write,
    rx: &mut Receiver<Report>,
    state: &State,
    notify: &Handle,
    epoch: u64,
    clock: impl Fn() -> i64,
) {
    if !read_ready(&mut output) {
        return;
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
        let now = clock();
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
        let elapsed = clock().saturating_sub(report.at);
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
                transfer(out, stdin, rx, state, notify, epoch, qpc_now)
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

// Only the setup caller waits or joins the USB child. The deadline owner swaps
// one pointer-sized mailbox after neutralizing the old writer. A live-to-live
// transition must finish closing the first route before creating the next one.
pub(crate) struct Exchange {
    requested: AtomicBool,
    done: Handle,
    value: std::sync::Mutex<Option<Route>>,
    guard: std::sync::Mutex<()>,
    live: AtomicBool,
}
impl Exchange {
    pub fn new() -> Option<Self> {
        Some(Self {
            requested: AtomicBool::new(false),
            done: Handle::event(false)?,
            value: Default::default(),
            guard: Default::default(),
            live: AtomicBool::new(false),
        })
    }
    pub fn begin(&self, live: bool) {
        self.live.store(live, Release);
    }
    pub fn pending(&self) -> bool {
        self.requested.load(Acquire)
    }
    fn permits_handoff(&self, mode: u32) -> bool {
        !self.live.load(Acquire) || mode == 0
    }
    pub fn swap(&self, active: &mut Route) -> bool {
        let Ok(mut slot) = self.value.try_lock() else {
            return false;
        };
        let Some(next) = slot.as_mut() else {
            return false;
        };
        std::mem::swap(active, next);
        self.live.store(active.live(), Release);
        self.requested.store(false, Release);
        self.done.signal();
        true
    }
}
impl Remote {
    pub fn endpoint(&self) -> Self {
        Self::new(self.tx.clone(), self.network.clone(), self.stop.clone())
    }
}
#[unsafe(no_mangle)]
pub extern "C" fn ar_engine_route_v1(id: u64, generation: u64, mode: u32) -> i32 {
    use crate::engine::{engine, invalid, state};
    crate::abi::ffi_guard(|| {
        let owner = engine(id)?;
        let port = owner.port();
        let x = &port.destination;
        let _transfer = x
            .guard
            .try_lock()
            .map_err(|_| state("Controller handoff is busy"))?;
        if port.generation != generation || !port.alive() || x.pending() {
            return Err(state("Controller generation expired"));
        }
        if !x.permits_handoff(mode) {
            return Err(state("Close the previous output before connecting another"));
        }
        let next = match mode {
            0 => Route::Observe,
            1 if owner.local_allowed => {
                let mut root = std::env::current_exe().map_err(|_| state("No application root"))?;
                if !root.pop() {
                    return Err(invalid("application folder"));
                }
                Route::Usb(
                    Usb::start(root, port.wake.clone())
                        .ok_or_else(|| state("Virtual Xbox host unavailable"))?,
                )
            }
            2 => Route::Remote(
                owner
                    .remote
                    .as_ref()
                    .ok_or_else(|| state("No matching media session"))?
                    .endpoint(),
            ),
            _ => return Err(invalid("controller destination")),
        };
        *x.value
            .lock()
            .map_err(|_| state("Controller exchange unavailable"))? = Some(next);
        // Swapping endpoints does not grant permission to send. A Stop All
        // may have arrived while setup was opening the virtual USB device.
        port.muted.store(true, Release);
        x.requested.store(true, Release);
        port.revoke();
        if !x.done.wait(750) || !port.alive() {
            port.shutdown();
            // Either side of a timed-out exchange may own a USB child. Do
            // not leave it in a port retained by an observer after shutdown.
            let pending = x.value.lock().unwrap_or_else(|e| e.into_inner()).take();
            drop(pending);
            return Err(state("Controller handoff failed. The session was stopped."));
        }
        let previous = x
            .value
            .lock()
            .map_err(|_| state("Controller exchange failed"))?
            .take();
        drop(previous);
        Ok(())
    })
}

#[cfg(test)]
mod checks;

#[cfg(test)]
mod tests {
    use super::read_ready;

    #[test]
    fn usb_greeting_consumes_exactly_one_complete_ready_line() {
        for mut data in [&b"READY\nrest"[..], &b"READY\r\nrest"[..]] {
            assert!(read_ready(&mut data));
            assert_eq!(data, b"rest");
        }
        for mut data in [
            &b"READY"[..],
            &b"READX\n"[..],
            &b"READY\r"[..],
            &b"READY\rX"[..],
            &b"READY "[..],
        ] {
            assert!(!read_ready(&mut data));
        }
    }
}
