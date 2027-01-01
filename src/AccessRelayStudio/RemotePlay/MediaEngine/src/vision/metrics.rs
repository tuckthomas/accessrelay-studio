//! Lossy telemetry only. Capture cannot wait for the consumer, even while it
//! copies a batch. This queue owns numbers, never pictures or provider pointers.
use crate::{
    abi::ffi_guard,
    engine::{engine, invalid, state},
};
use std::{
    collections::VecDeque,
    sync::{
        Mutex,
        atomic::{AtomicU64, Ordering::*},
    },
};

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub(crate) struct Sample {
    pub epoch: u64,
    pub sequence: i64,
    pub capture: i64,
    pub started: i64,
    pub completed: i64,
    pub compositor: i64,
    pub prepared: i64,
    pub inference: i64,
    pub readback: u64,
    pub token: i64,
    pub confidence: f64,
    pub flags: u32,
    pub disposition: u32,
    // The current decoder output anchors this frame. An acknowledgement
    // can refer to an earlier frame, so preserve its own decode timestamp.
    pub decoder_input: i64,
    pub decoder_output: i64,
    pub submitted: i64,
    pub shown_decode: i64,
    pub shown: i64,
}
// Matched by RustMediaEngineNative.FrameSample.
const _: () = assert!(size_of::<Sample>() == 136);
const LIMIT: usize = 2048;
pub(super) struct Metrics {
    queue: Mutex<VecDeque<Sample>>,
    lost: AtomicU64,
}
impl Default for Metrics {
    fn default() -> Self {
        Self {
            queue: Mutex::new(VecDeque::with_capacity(LIMIT)),
            lost: AtomicU64::new(0),
        }
    }
}
impl Metrics {
    pub fn offer(&self, s: Sample) {
        let Ok(mut q) = self.queue.try_lock() else {
            self.lost.fetch_add(1, Relaxed);
            return;
        };
        if q.len() == LIMIT {
            q.pop_front();
            self.lost.fetch_add(1, Relaxed);
        }
        q.push_back(s);
    }

    fn drain(
        &self,
        out: &mut [std::mem::MaybeUninit<Sample>],
    ) -> Result<(usize, u64), crate::engine::Error> {
        let mut q = self
            .queue
            .lock()
            .map_err(|_| state("metric queue unavailable"))?;
        let n = q.len().min(out.len());
        for (i, item) in q.drain(..n).enumerate() {
            out[i].write(item);
        }
        Ok((n, self.lost.load(Relaxed)))
    }
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_metrics_v1(
    id: u64,
    generation: u64,
    out: *mut Sample,
    capacity: usize,
    bytes: usize,
    count: *mut usize,
    lost: *mut u64,
) -> i32 {
    ffi_guard(|| {
        if out.is_null()
            || count.is_null()
            || lost.is_null()
            || !out.is_aligned()
            || !count.is_aligned()
            || !lost.is_aligned()
            || capacity == 0
            || capacity > 256
            || bytes != size_of::<Sample>()
        {
            return Err(invalid("metric batch"));
        }
        let e = engine(id)?;
        if e.port().generation != generation {
            return Err(state("metric owner expired"));
        }
        let metrics = e
            .vision
            .lock()
            .map_err(|_| state("Vision unavailable"))?
            .metrics()
            .ok_or_else(|| state("No capture"))?;
        let batch = unsafe { std::slice::from_raw_parts_mut(out.cast(), capacity) };
        let (n, losses) = metrics.drain(batch)?;
        unsafe {
            count.write(n);
            lost.write(losses);
        }
        Ok(())
    })
}

#[cfg(test)]
mod telemetry_checks;

#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn pressure_has_explicit_loss_and_leaves_newest_sample() {
        let data = Metrics::default();
        for sequence in 1..=(LIMIT as i64 + 5) {
            data.offer(Sample {
                sequence,
                ..Default::default()
            });
        }
        let saved = data.queue.lock().unwrap();
        data.offer(Sample::default());
        assert_eq!(data.lost.load(Relaxed), 6);
        assert_eq!(saved.len(), LIMIT);
        assert_eq!(saved.front().unwrap().sequence, 6);
        assert_eq!(saved.back().unwrap().sequence, LIMIT as i64 + 5);
    }
}
