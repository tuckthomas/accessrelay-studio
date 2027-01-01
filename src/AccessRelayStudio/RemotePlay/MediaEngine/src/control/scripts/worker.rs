use super::*;
use crate::{
    abi::ffi_guard,
    control::bus::Port,
    engine::{engine, state},
};
use std::{
    sync::{
        Arc,
        atomic::Ordering::*,
        mpsc::{self, Receiver, SyncSender, TryRecvError, TrySendError},
    },
    thread::{self, JoinHandle},
};

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub(crate) struct OutcomeStatus {
    pub pad: Pad,
    pub control: u32,
    pub kind: u32,
    pub phase: u32,
    pub elapsed: i64,
    pub duration: i64,
    pub flags: u32,
    pub completed: u32,
    pub failed: u32,
    pub sound: [u8; 16],
    pub lua_us: u32,
    pub gc_us: u32,
}
impl From<Outcome> for OutcomeStatus {
    fn from(v: Outcome) -> Self {
        Self {
            pad: v.pad,
            control: v.control,
            kind: v.kind,
            phase: v.phase,
            elapsed: v.elapsed,
            duration: v.duration,
            flags: u32::from(v.alternate)
                | u32::from(v.virtual_hold) << 1
                | u32::from(v.review) << 2
                | u32::from(v.external) << 3,
            completed: v.completed,
            failed: v.failed,
            // v1 is a snapshot. The controller receives the entire ordered batch.
            sound: v.sounds.ids().last().copied().unwrap_or_default(),
            lua_us: v.lua_us,
            gc_us: v.gc_us,
        }
    }
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub(crate) struct Telemetry {
    pub latest: OutcomeStatus,
    pub epoch: u64,
    pub at: i64,
    pub completions: u64,
    pub failures: u64,
    pub started: i64,
    pub ended: i64,
    pub last_completed: u32,
    pub max_vm_us: u32,
    pub max_gc_us: u32,
    pub max_worker_us: u32,
    pub total_vm_us: u64,
    pub total_gc_us: u64,
}

type Request = (u64, Tick, Option<u32>);
type Reply = (u64, Outcome);
const REQUEST_CAPACITY: usize = 2;
// After discarding stale replies, only the queued requests, the one being
// evaluated and the request about to be posted can produce a reply.
const REPLY_CAPACITY: usize = REQUEST_CAPACITY + 2;

pub(crate) struct Bridge {
    tx: Option<SyncSender<Request>>,
    rx: Receiver<Reply>,
    thread: Option<JoinHandle<()>>,
    pub pending: Option<i64>,
    revision: u64,
    reset: bool,
    pub enabled: bool,
    pub(crate) bound: u32,
    consume: u32,
    last: Option<u32>,
    skip: bool,
    pub conflict: bool,
    pub status: Telemetry,
}
impl Bridge {
    fn channels(scripts: &Scripts, button: u32) -> (Self, Receiver<Request>, SyncSender<Reply>) {
        let (tx, requests) = mpsc::sync_channel(REQUEST_CAPACITY);
        let (results, rx) = mpsc::sync_channel(REPLY_CAPACITY);
        let bridge = Self {
            tx: Some(tx),
            rx,
            thread: None,
            pending: None,
            revision: 0,
            reset: false,
            bound: scripts.bindings.iter().fold(0, |mask, b| mask | b.control),
            consume: scripts.consume,
            last: None,
            skip: false,
            enabled: scripts.enabled,
            conflict: scripts.conflict(button),
            status: Telemetry::default(),
        };
        (bridge, requests, results)
    }
    pub fn start(mut scripts: Scripts, port: Arc<Port>, button: u32) -> Option<Self> {
        let (mut bridge, requests, results) = Self::channels(&scripts, button);
        let thread = thread::Builder::new()
            .name("ar-script".into())
            .spawn(move || {
                while let Ok((rev, tick, prior)) = requests.recv() {
                    if !port.alive() {
                        break;
                    }
                    let mut tick = tick;
                    if tick.flags & RESET != 0 {
                        scripts.reset(true);
                        scripts.enabled = tick.flags & DISABLED == 0;
                        tick.flags &= !RESET;
                    }
                    if let Some(pressed) = prior {
                        scripts.cancel();
                        scripts.initial = false;
                        scripts.previous = Some(pressed);
                    }
                    let outcome = scripts.tick(tick);
                    // A missing reply expires under the controller's existing
                    // deadline. Only a disconnected controller ends the worker.
                    if let Err(TrySendError::Disconnected(_)) = results.try_send((rev, outcome)) {
                        break;
                    }
                    port.wake.signal();
                }
                port.wake.signal();
            })
            .ok()?;
        bridge.thread = Some(thread);
        Some(bridge)
    }
    pub fn cancel(&mut self) {
        self.pending = None;
        while self.rx.try_recv().is_ok() {}
        self.revision = self.revision.wrapping_add(1);
        self.status.latest = OutcomeStatus::default();
        self.status.last_completed = 0;
        self.reset = true;
        self.last = None;
        self.skip = false;
    }
    pub fn interrupt(&mut self) {
        self.pending = None;
        self.revision = self.revision.wrapping_add(1);
        self.status.latest = OutcomeStatus::default();
        self.skip = true;
    }
    /// A shot or an idle profile has no VM work. Preserve the edge mask across
    /// intervening physical samples so a held level cannot become a fresh tap.
    pub fn direct(
        &mut self,
        input: Sample,
        mut manual: Pad,
        claim: bool,
        plugin: bool,
        external: u32,
    ) -> Option<Pad> {
        let pressed = input.pad.mask(input.held);
        let rises = self.last.map_or(0, |last| pressed & !last) | Pad::default().mask(input.taps);
        if (!claim || plugin)
            && (self.status.latest.control != 0 || (rises | external) & self.bound != 0)
        {
            return None;
        }
        if self.status.latest.control != 0 {
            self.interrupt();
        }
        self.skip = true;
        self.last = Some(pressed);
        manual.consume(self.consume);
        Some(manual)
    }
    pub fn request(&mut self, at: i64, mut tick: Tick, claim: bool) -> bool {
        if self.pending.is_some() {
            return false;
        }
        // An interrupted evaluation can complete after cancel or interrupt.
        // No pending request owns these replies. Later replies remain fenced
        // by the revision check in poll.
        if self.skip || self.reset {
            while self.rx.try_recv().is_ok() {}
        }
        let prior = if self.skip { self.last } else { None };
        self.last = Some(tick.input.pad.mask(tick.input.held));
        tick.flags |= u32::from(claim) * CLAIM
            | u32::from(self.reset) * RESET
            | u32::from(!self.enabled) * DISABLED;
        if self
            .tx
            .as_ref()
            .is_some_and(|tx| tx.try_send((self.revision, tick, prior)).is_ok())
        {
            self.pending = Some(at);
            self.reset = false;
            self.skip = false;
            return true;
        }
        false
    }
    pub fn poll(&mut self, now: i64, hz: i64, epoch: u64) -> Result<Option<Outcome>, ()> {
        loop {
            let at = match self.pending {
                Some(t) => t,
                None => return Ok(None),
            };
            if now < at || now - at > hz / 50 {
                return Err(());
            }
            match self.rx.try_recv() {
                Ok((rev, result)) if rev == self.revision => {
                    self.pending = None;
                    let s = &mut self.status;
                    s.epoch = epoch;
                    s.at = at;
                    s.latest = result.into();
                    if result.completed != 0 {
                        s.completions += 1;
                        s.last_completed = result.completed;
                        s.ended = at;
                    }
                    if result.control != 0 && result.elapsed == 0 {
                        s.started = at;
                        s.last_completed = 0;
                    }
                    if result.failed != 0 {
                        s.failures += 1;
                        s.last_completed = 0;
                    }
                    s.max_gc_us = s.max_gc_us.max(result.gc_us);
                    s.max_vm_us = s.max_vm_us.max(result.lua_us);
                    s.total_vm_us += u64::from(result.lua_us);
                    s.total_gc_us += u64::from(result.gc_us);
                    s.max_worker_us = s.max_worker_us.max(((now - at) * 1_000_000 / hz) as u32);
                    return Ok(Some(result));
                }
                Ok(_) => continue,
                Err(TryRecvError::Empty) => return Ok(None),
                Err(TryRecvError::Disconnected) => return Err(()),
            }
        }
    }
}
impl Drop for Bridge {
    fn drop(&mut self) {
        self.tx.take();
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_script_status_v1(
    id: u64,
    out: *mut Telemetry,
    len: usize,
) -> i32 {
    ffi_guard(|| {
        if out.is_null() || !out.is_aligned() || len != size_of::<Telemetry>() {
            return Err(invalid("script status layout"));
        }
        let e = engine(id)?;
        let port = e.port();
        let mut s = *port
            .scripts
            .lock()
            .map_err(|_| state("Script status unavailable"))?;
        if s.epoch != port.epoch.load(Acquire) || !port.alive() {
            s.latest = OutcomeStatus::default();
            s.last_completed = 0;
        }
        unsafe {
            out.write(s);
        }
        Ok(())
    })
}

/// Stateless rehearsal. No live engine, route or device is resolved by this export.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_rehearse_v1(
    config: *const u8,
    length: usize,
    ticks: *const Tick,
    input_size: usize,
    rows: *mut OutcomeStatus,
    output_size: usize,
    count: usize,
) -> i32 {
    ffi_guard(|| {
        if config.is_null()
            || !(1..=64 << 20).contains(&length)
            || ticks.is_null()
            || !ticks.is_aligned()
            || rows.is_null()
            || !rows.is_aligned()
            || input_size != size_of::<Tick>()
            || output_size != size_of::<OutcomeStatus>()
            || !(1..=100000).contains(&count)
        {
            return Err(invalid("rehearsal layout"));
        }
        let mut scripts = Scripts::decode(unsafe { std::slice::from_raw_parts(config, length) })?;
        let mut last = 0;
        for i in 0..count {
            let t = unsafe { ticks.add(i).read() };
            if t.ms < last
                || t.ms > i64::MAX - 60000
                || t.flags & !31 != 0
                || t.input.connected > 1
                || t.external.count_ones() > 1
                || t.external & !CONTROLS != 0
                || !t.signals.values.iter().all(|v| v.is_finite())
            {
                return Err(invalid("script sample"));
            }
            last = t.ms;
            let result = scripts.tick(t);
            unsafe {
                rows.add(i).write(result.into());
            }
        }
        Ok(())
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn interrupted_replies_leave_room_for_the_current_tick() {
        let scripts = Scripts::decode(
            br#"{"enabled":true,"bindings":[],"plans":[],"recordings":[],"scripts":[],"signals":[]}"#,
        )
        .unwrap();
        let (mut bridge, requests, results) = Bridge::channels(&scripts, 0);
        // Keep interrupting before polling. Completed replies must not pile up.
        for _ in 0..=REPLY_CAPACITY {
            assert!(bridge.request(10, Tick::default(), false));
            let rev = requests.try_recv().unwrap().0;
            bridge.interrupt();
            assert!(results.try_send((rev, Outcome::default())).is_ok());
        }
        // Simulate the active evaluation and all queued requests returning
        // after the last drain, ahead of the one response we still own.
        let mut delayed = Vec::new();
        for _ in 0..=REQUEST_CAPACITY {
            assert!(bridge.request(20, Tick::default(), false));
            delayed.push(requests.try_recv().unwrap().0);
            bridge.interrupt();
        }
        assert!(bridge.request(30, Tick::default(), false));
        let current = requests.try_recv().unwrap().0;
        let stale = Outcome {
            failed: 4096,
            ..Default::default()
        };
        for rev in delayed {
            assert!(results.try_send((rev, stale)).is_ok());
        }
        let fresh = Outcome {
            completed: 8192,
            ..Default::default()
        };
        assert!(results.try_send((current, fresh)).is_ok());
        assert_eq!(bridge.poll(31, 1000, 1).unwrap().unwrap().completed, 8192);
        assert_eq!(bridge.status.failures, 0);
        assert!(bridge.poll(32, 1000, 1).unwrap().is_none());
    }
}
