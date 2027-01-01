//! Durable-work handoff. No file handles, callbacks or database locks on producers.
//! Consumers can drain a stopped capture while the same engine is still attached.
use crate::{
    abi::ffi_guard,
    control::{bus::Port, scheduler::Receipt},
    engine::{Error, engine, invalid, state},
    live_v3::MAX_RECORD,
};
use std::{
    collections::VecDeque,
    sync::{
        Mutex,
        atomic::{AtomicBool, AtomicU64, Ordering::*},
    },
};

#[cfg(test)]
mod telemetry_checks;

pub const FEEDBACK: u32 = 1;
pub const ENVIRONMENT: u32 = 2;
// Event kind 3 is reserved. Stroke recordings use the practice queue.
pub const POLICY_EVENT: u32 = 4;
pub const TIMING: u32 = 1;
pub const TEMPO: u32 = 2;
pub const SESSION: u32 = 4;
pub const REJECTED: u32 = 8;
pub const REVIEW: u32 = 16;
#[derive(Clone, Copy, Default)]
#[repr(C)]
pub struct Header {
    pub generation: u64,
    pub epoch: u64,
    pub token: u64,
    pub at: i64,
    pub captured: i64,
    pub lost: u64,
    pub timing: f64,
    pub tempo: f64,
    pub kind: u32,
    pub flags: u32,
    pub bytes: u32,
    pub reserved: u32,
}
struct Document {
    header: Header,
    body: Box<[u8]>,
}
pub(crate) struct Journal {
    docs: Mutex<VecDeque<Document>>,
    incoming: Mutex<VecDeque<(u64, Receipt)>>,
    enabled: AtomicBool,
    pub lost: AtomicU64,
}
impl Default for Journal {
    fn default() -> Self {
        Self {
            docs: Mutex::new(VecDeque::with_capacity(32)),
            incoming: Mutex::new(VecDeque::with_capacity(32)),
            enabled: AtomicBool::new(false),
            lost: AtomicU64::new(0),
        }
    }
}
impl Journal {
    /// Called under the vision lifecycle lock before starting any producer.
    /// Leave the queue intact at Stop so its old owner can drain final results.
    /// A failed startup can skip that drain entirely. Never give its documents
    /// to a new policy or profile on the same controller generation.
    pub fn begin_capture(&self) -> Result<(), Error> {
        let mut docs = self.docs.lock().map_err(|_| state("History unavailable"))?;
        if !docs.is_empty() {
            self.lost.fetch_add(docs.len() as u64, Relaxed);
            docs.clear();
        }
        Ok(())
    }

    pub fn listen(&self, active: bool) {
        self.enabled.store(false, Release);
        if let Ok(mut q) = self.incoming.lock() {
            q.clear();
        }
        self.enabled.store(active, Release);
    }
    pub fn receipt(&self, epoch: u64, r: Receipt) {
        if !self.enabled.load(Acquire) {
            return;
        }
        if let Ok(mut q) = self.incoming.try_lock() {
            if !self.enabled.load(Acquire) {
                return;
            }
            if q.len() >= 32 {
                q.pop_front();
                self.lost.fetch_add(1, Relaxed);
            }
            q.push_back((epoch, r));
        } else {
            self.lost.fetch_add(1, Relaxed);
        }
    }
    pub fn collect(&self, through: i64) -> Option<(u64, Receipt)> {
        let mut q = self.incoming.lock().ok()?;
        if q.front()?.1.completed > through {
            return None;
        }
        q.pop_front()
    }
    pub fn post(&self, mut header: Header, body: &[u8]) {
        if body.is_empty() || body.len() > MAX_RECORD {
            self.lost.fetch_add(1, Relaxed);
            return;
        }
        header.bytes = body.len() as u32;
        let body = Box::from(body);
        if let Ok(mut docs) = self.docs.lock() {
            if docs.len() >= 32 {
                docs.pop_front();
                self.lost.fetch_add(1, Relaxed);
            }
            docs.push_back(Document { header, body });
        } else {
            self.lost.fetch_add(1, Relaxed);
        }
    }
}

fn take_next(port: &Port, generation: u64) -> Result<(Header, Option<Box<[u8]>>), Error> {
    if port.generation != generation {
        return Err(state("History session expired"));
    }
    let journal = &port.journal;
    let doc = journal
        .docs
        .lock()
        .map_err(|_| state("History unavailable"))?
        .pop_front();
    let (mut header, body) = match doc {
        Some(d) => (d.header, Some(d.body)),
        None => (
            Header {
                generation,
                ..Default::default()
            },
            None,
        ),
    };
    header.lost = journal.lost.load(Acquire);
    Ok((header, body))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_pull_history_v1(
    id: u64,
    generation: u64,
    header: *mut Header,
    size: usize,
    output: *mut u8,
    capacity: usize,
) -> i32 {
    ffi_guard(|| {
        if header.is_null()
            || !header.is_aligned()
            || size != size_of::<Header>()
            || output.is_null()
            || capacity != MAX_RECORD
        {
            return Err(invalid("history ABI"));
        }
        let e = engine(id)?;
        let (result, body) = take_next(e.port(), generation)?;
        if let Some(data) = body {
            unsafe {
                std::ptr::copy_nonoverlapping(data.as_ptr(), output, data.len());
            }
        }
        unsafe {
            header.write(result);
        }
        Ok(())
    })
}
