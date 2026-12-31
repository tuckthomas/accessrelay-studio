//! Optional installed action bank. Compiled once during vision setup. A bounded
//! worker cannot retain controller ownership or submit reports by itself.
use super::{Code, Outcome, Pad, Program, Sample};
use crate::{
    control::elapsed_ms,
    d3d12::{qpc_frequency, qpc_now},
    engine::{Error, invalid},
    motion_v1::Action,
};
use serde::Deserialize;
use std::{
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering::*},
        mpsc::{SyncSender, sync_channel},
    },
    thread::{self, JoinHandle},
};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Spec {
    key: String,
    code: Code,
    hold: u32,
}
struct ActionProgram {
    program: Program,
    hold: i64,
}
#[derive(Default)]
pub(crate) struct Bank(Vec<ActionProgram>);
impl Bank {
    pub fn prepare(specs: Vec<Spec>) -> Result<(Self, Vec<String>), Error> {
        if specs.len() > 128 {
            return Err(invalid("installed action limit"));
        }
        let mut bank = Self::default();
        let mut keys = Vec::new();
        for spec in specs {
            if spec.key.is_empty()
                || spec.key.len() > 128
                || spec.hold > 1000
                || keys.contains(&spec.key)
            {
                return Err(invalid("installed action key"));
            }
            if let Ok(program) = Program::compile(spec.code, None, &[]) {
                keys.push(spec.key);
                bank.0.push(ActionProgram {
                    program,
                    hold: i64::from(spec.hold),
                });
            }
        }
        Ok((bank, keys))
    }
    pub fn start(mut self) -> std::io::Result<Option<Actions>> {
        if self.0.is_empty() {
            return Ok(None);
        }
        let (tx, rx) = sync_channel::<Tick>(1);
        let latest = Arc::new(Mutex::new(None));
        let out = latest.clone();
        let stopped = Arc::new(AtomicBool::new(false));
        let cancelled = stopped.clone();
        let worker = thread::Builder::new()
            .name("ar-installed-actions".into())
            .spawn(move || {
                let hz = qpc_frequency();
                let mut active = None::<(u64, u64, Action, i64)>;
                let mut finished = None::<u32>;
                while let Ok(t) = rx.recv() {
                    if cancelled.load(Acquire) {
                        break;
                    }
                    let now = qpc_now();
                    if now < t.at || now - t.at > hz / 50 {
                        continue;
                    }
                    let key = (t.epoch, t.owner, t.action, t.started);
                    let index = t.action.index.saturating_sub(1) as usize;
                    if active != Some(key) {
                        if let Some((_, _, prev, _)) = active
                            && let Some(p) = self.0.get_mut(prev.index.saturating_sub(1) as usize)
                        {
                            p.program.cancel(true);
                        }
                        active = Some(key);
                        finished = match self.0.get_mut(index) {
                            None => Some(2),
                            Some(p) => {
                                p.program.cancel(true);
                                p.program.start(4096, 0).err().map(|_| 3)
                            }
                        };
                    }
                    let mut result = Outcome::default();
                    if finished.is_none()
                        && let Some(p) = self.0.get_mut(index)
                    {
                        let ms = elapsed_ms(t.at, t.started, hz) as i64;
                        let input = Sample {
                            connected: 1,
                            at: t.at,
                            pad: Pad {
                                lx: (t.action.direction * 32767) as i16,
                                buttons: if ms < p.hold { 4096 } else { 0 },
                                ..Default::default()
                            },
                            ..Default::default()
                        };
                        finished = if !(0..1500).contains(&ms) {
                            Some(3)
                        } else {
                            match p.program.tick(
                                input,
                                Pad::default(),
                                ms,
                                Default::default(),
                                &mut result,
                            ) {
                                Ok(true) => None,
                                Ok(false) => Some(0),
                                _ => Some(3),
                            }
                        };
                        if finished.is_some() {
                            p.program.cancel(true);
                        }
                    }
                    if let Ok(mut slot) = out.lock() {
                        *slot = Some((
                            t,
                            Response {
                                at: t.at,
                                pad: result.pad,
                                finished,
                            },
                        ));
                    } else {
                        break;
                    }
                }
            })?;
        Ok(Some(Actions {
            tx: Some(tx),
            latest,
            stopped,
            worker: Some(worker),
        }))
    }
}
#[derive(Clone, Copy)]
struct Tick {
    epoch: u64,
    owner: u64,
    action: Action,
    started: i64,
    at: i64,
}
#[derive(Clone, Copy)]
pub(crate) struct Response {
    pub at: i64,
    pub pad: Pad,
    pub finished: Option<u32>,
}
pub(crate) struct Actions {
    tx: Option<SyncSender<Tick>>,
    latest: Arc<Mutex<Option<(Tick, Response)>>>,
    stopped: Arc<AtomicBool>,
    worker: Option<JoinHandle<()>>,
}
impl Actions {
    pub fn request(
        &self,
        epoch: u64,
        owner: u64,
        action: Action,
        started: i64,
        at: i64,
    ) -> Option<Response> {
        let _ = self.tx.as_ref()?.try_send(Tick {
            epoch,
            owner,
            action,
            started,
            at,
        });
        let (req, result) = (*self.latest.try_lock().ok()?)?;
        (req.owner == owner && req.epoch == epoch && req.action == action && req.started == started)
            .then_some(result)
    }
}
impl Drop for Actions {
    fn drop(&mut self) {
        self.stopped.store(true, Release);
        self.tx.take();
        if let Some(t) = self.worker.take() {
            let _ = t.join();
        }
    }
}
