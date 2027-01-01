//! Manual takes are granted by the controller owner and revoked on any change
//! to the physical device, output, editor, menu or session.
use super::{
    bus::{Command, Port},
    input::Sample,
};
use crate::{
    abi::ffi_guard,
    d3d12::qpc_now,
    engine::{Error, engine, invalid, state},
    platform::Handle,
};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicI64, AtomicU32, Ordering::*},
        mpsc::{self, Receiver, SyncSender},
    },
    thread::{self, JoinHandle},
    time::Duration,
};
mod stroke;
mod take;
const INPUT: u32 = 1;
const STROKE: u32 = 2;
pub const TRAINING: u32 = 3;
const REQUEST: u32 = 0;
const ACTIVE: u32 = 1;
const STOP: u32 = 2;
const FAILURE: u32 = 3;

pub(crate) struct Slot {
    pub key: u64,
    pub kind: u32,
    port: Weak<Port>,
    state: AtomicU32,
    ready: Handle,
    tx: Option<SyncSender<Sample>>,
    pub pending: AtomicI64,
    verdict: Mutex<Option<(i64, bool, String)>>,
    stop_at: AtomicI64,
}
impl Slot {
    pub fn active(&self) -> bool {
        self.state.load(Acquire) == ACTIVE
    }
    pub fn grant(&self) -> bool {
        let ok = self
            .state
            .compare_exchange(REQUEST, ACTIVE, AcqRel, Acquire)
            .is_ok();
        self.ready.signal();
        ok
    }
    fn end(&self, value: u32) {
        self.stop_at
            .compare_exchange(0, qpc_now(), AcqRel, Acquire)
            .ok();
        if self
            .state
            .fetch_update(AcqRel, Acquire, |old| (old < STOP).then_some(value))
            .is_ok()
        {
            self.ready.signal();
            if let Some(p) = self.port.upgrade() {
                p.wake.signal();
            }
        }
    }
    pub fn cancel(&self) {
        self.end(FAILURE);
    }
    pub fn sample(&self, raw: Sample) {
        if raw.connected == 0 || self.tx.as_ref().is_some_and(|tx| tx.try_send(raw).is_err()) {
            self.cancel();
        }
    }
    pub fn verdict(&self, at: i64, keep: bool, reason: &str) {
        if self.active()
            && at > 0
            && self.pending.load(Acquire) == at
            && let Ok(mut v) = self.verdict.lock()
        {
            *v = Some((at, keep, reason.to_string()));
        }
    }
}
pub(crate) struct Lease(pub Arc<Slot>);
impl Lease {
    pub fn claim(
        port: &Arc<Port>,
        kind: u32,
        tx: Option<SyncSender<Sample>>,
    ) -> Result<Self, Error> {
        Self::claim_at(port, kind, tx, port.epoch.load(Acquire))
    }

    // A cancelled manual take must never borrow a replacement controller's
    // epoch if Stop or a disconnect raced the desktop's neutral check.
    fn claim_at(
        port: &Arc<Port>,
        kind: u32,
        tx: Option<SyncSender<Sample>>,
        epoch: u64,
    ) -> Result<Self, Error> {
        if !port.alive() || port.epoch.load(Acquire) != epoch {
            return Err(state("Controller ownership changed before manual capture"));
        }
        let at = qpc_now();
        let slot = Arc::new(Slot {
            key: at as u64,
            kind,
            port: Arc::downgrade(port),
            state: AtomicU32::new(REQUEST),
            ready: Handle::event(false).ok_or_else(|| state("No controller recording event"))?,
            tx,
            pending: AtomicI64::new(0),
            verdict: Mutex::new(None),
            stop_at: AtomicI64::new(0),
        });
        {
            let mut claim = port
                .practice
                .lock()
                .map_err(|_| state("Manual capture unavailable"))?;
            if claim
                .upgrade()
                .is_some_and(|c| c.state.load(Acquire) < STOP)
            {
                return Err(state("Finish the current manual capture first"));
            }
            *claim = Arc::downgrade(&slot);
        }
        if !port.send(epoch, at, Command::Manual(slot.key))
            || !slot.ready.wait(500)
            || !slot.active()
            || !port.alive()
            || port.epoch.load(Acquire) != epoch
        {
            slot.cancel();
            return Err(state(
                "Manual capture requires an idle connected controller. Disable assistance, scripts, navigation and voice commands first.",
            ));
        }
        Ok(Self(slot))
    }
    pub fn finish(&self) {
        self.0.end(STOP)
    }
}
impl Drop for Lease {
    fn drop(&mut self) {
        self.finish();
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct Config {
    kind: u32,
    channels: u32,
    verified: bool,
    target: u32,
    existing: u32,
    countdown: u32,
    profile: String,
    ticket: u64,
    epoch: u64,
}
impl Config {
    fn validate(&self) -> bool {
        self.ticket != 0
            && self.epoch != 0
            && match self.kind {
                INPUT => self.channels != 0 && self.channels & !super::CONTROLS == 0,
                STROKE => {
                    self.countdown <= 10
                        && self.existing < 32
                        && (1..=32).contains(&self.target)
                        && self.profile.len() <= 256
                }
                _ => false,
            }
    }
}
pub(crate) struct Session {
    ticket: u64,
    slot: Arc<Slot>,
    thread: Option<JoinHandle<()>>,
    result: Arc<Mutex<Vec<u8>>>,
}
impl Drop for Session {
    fn drop(&mut self) {
        self.slot.end(STOP);
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}
fn run(cfg: Config, lease: Lease, mut sink: impl FnMut(Value), rx: Receiver<Sample>) {
    let s = &lease.0;
    let mut input = take::Input::new(cfg.channels);
    let mut strokes = stroke::Capture::new(&cfg);
    let mut next = 0;
    let hz = crate::d3d12::qpc_frequency();
    let mut done = false;
    while !done {
        if !s.port.upgrade().is_some_and(|p| p.alive()) {
            s.cancel();
        }
        let state = s.state.load(Acquire);
        if state == FAILURE {
            break;
        }
        let sample = rx.recv_timeout(Duration::from_millis(20)).ok();
        if state == STOP && sample.is_none() {
            break;
        }
        let at = sample.map_or_else(qpc_now, |f| f.at);
        if let Some(raw) = sample {
            if cfg.kind == INPUT {
                done = input.record(raw, hz);
            } else {
                done = strokes.sample(s, raw, hz);
            }
        }
        if !done && at >= next {
            let value = if cfg.kind == INPUT {
                input.report(false, at, hz)
            } else {
                strokes.report(false, at, hz)
            };
            sink(value);
            next = at + hz / 10;
        }
    }
    lease.finish();
    let at = s.stop_at.load(Acquire);
    let mut value = if cfg.kind == INPUT {
        input.report(true, at, hz)
    } else {
        strokes.report(true, at, hz)
    };
    if s.state.load(Acquire) == FAILURE {
        value["failed"] = json!(true);
        value["message"] =
            json!("Manual capture cancelled after controller ownership changed or input was lost.");
        value["frames"] = Value::Null;
    }
    sink(value);
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_take_v1(
    id: u64,
    generation: u64,
    data: *const u8,
    len: usize,
) -> i32 {
    ffi_guard(|| {
        if data.is_null() || !(1..=4096).contains(&len) {
            return Err(invalid("manual capture setup"));
        }
        let cfg: Config = serde_json::from_slice(unsafe { std::slice::from_raw_parts(data, len) })
            .map_err(|_| invalid("manual capture profile"))?;
        let e = engine(id)?;
        if e.port().generation != generation || !cfg.validate() {
            return Err(invalid("manual capture owner or channels"));
        }
        if cfg.kind == STROKE
            && cfg.verified
            && !e
                .vision
                .lock()
                .map_err(|_| state("Vision unavailable"))?
                .grading()
        {
            return Err(state(
                "Start verified feedback before collecting graded strokes",
            ));
        }
        let mut manager = e
            .practice
            .lock()
            .map_err(|_| state("Manual capture unavailable"))?;
        if manager
            .as_ref()
            .and_then(|s| s.thread.as_ref())
            .is_some_and(|t| !t.is_finished())
        {
            return Err(state("Stop or save the previous recording first"));
        }
        let (tx, rx) = mpsc::sync_channel(1024);
        let lease = Lease::claim_at(e.port(), cfg.kind, Some(tx), cfg.epoch)?;
        let slot = lease.0.clone();
        let ticket = cfg.ticket;
        let result = Arc::new(Mutex::new(br#"{"active":true,"finished":false}"#.to_vec()));
        let copy = result.clone();
        let worker=thread::Builder::new().name("ar-manual-take".into()).spawn(move||{
            let mut sink=|body:Value|{
                if let (Ok(bytes),Ok(mut dest))=(serde_json::to_vec(&body),copy.lock()){*dest=bytes;}
            };
            if std::panic::catch_unwind(std::panic::AssertUnwindSafe(||run(cfg,lease,&mut sink,rx))).is_err(){
                sink(json!({"active":false,"finished":true,"failed":true,"message":"Manual capture failed."}));
            }
        }).map_err(|_|state("Cannot create manual input worker"))?;
        *manager = Some(Session {
            ticket,
            slot,
            thread: Some(worker),
            result,
        });
        Ok(())
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_take_read_v1(
    id: u64,
    ticket: u64,
    stop: u32,
    buf: *mut u8,
    capacity: usize,
    written: *mut usize,
) -> i32 {
    ffi_guard(|| {
        if stop > 1
            || buf.is_null()
            || capacity == 0
            || capacity > 2 << 20
            || written.is_null()
            || !written.is_aligned()
        {
            return Err(invalid("manual capture buffer"));
        }
        let e = engine(id)?;
        let mut manager = e
            .practice
            .lock()
            .map_err(|_| state("Manual capture unavailable"))?;
        let s = manager
            .as_mut()
            .filter(|s| s.ticket == ticket)
            .ok_or_else(|| state("Manual recording has changed"))?;
        if stop != 0 {
            s.slot.end(STOP);
            if let Some(t) = s.thread.take() {
                let _ = t.join();
            }
        }
        let body = s
            .result
            .lock()
            .map_err(|_| state("Recording snapshot unavailable"))?;
        if body.len() > capacity {
            return Err(invalid("manual take exceeds buffer"));
        }
        unsafe {
            buf.copy_from_nonoverlapping(body.as_ptr(), body.len());
            written.write(body.len());
        }
        Ok(())
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_cancelled_start_cannot_request_a_replacement_controller() {
        let (port, rx) = Port::create(7).unwrap();
        let observed = port.epoch.load(Acquire);
        port.revoke();
        for kind in [INPUT, STROKE] {
            assert!(Lease::claim_at(&port, kind, None, observed).is_err());
        }
        assert!(rx.try_recv().is_err());
        assert!(port.practice.lock().unwrap().upgrade().is_none());
    }
}
