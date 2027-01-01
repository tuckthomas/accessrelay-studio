//! Optional QPC intervals for offline comparisons. Only the selected controller
//! writer produces them. No controller values, device IDs or payloads cross here.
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

const LIMIT: usize = 4096;
const COMMAND: u32 = 1;
const LIVE: u32 = 2;
const ACCEPTED: u32 = 4;
pub(super) const NEUTRAL: u32 = 8;

pub(super) fn flags(command: bool, live: bool, accepted: bool) -> u32 {
    (u32::from(command) * COMMAND)
        | (u32::from(live) * LIVE)
        | (u32::from(live && accepted) * ACCEPTED)
}

#[repr(C)]
#[derive(Clone, Copy)]
pub(crate) struct Step {
    sequence: u64,
    epoch: u64,
    sample: i64,
    started: i64,
    before: i64,
    completed: i64,
    flags: u32,
    reserved: u32,
}
const _: () = assert!(size_of::<Step>() == 56);

pub(super) struct Steps {
    queue: Mutex<VecDeque<Step>>,
    sequence: AtomicU64,
    lost: AtomicU64,
}
impl Default for Steps {
    fn default() -> Self {
        Self {
            queue: Mutex::new(VecDeque::with_capacity(LIMIT)),
            sequence: AtomicU64::new(0),
            lost: AtomicU64::new(0),
        }
    }
}
impl Steps {
    pub(super) fn offer(
        &self,
        epoch: u64,
        sample: i64,
        started: i64,
        before: i64,
        completed: i64,
        mut flags: u32,
    ) {
        // Advance on every attempt so a skipped write is visible in the stream.
        // This counter has a single writer for the entire engine generation.
        let Some(sequence) = self.sequence.load(Relaxed).checked_add(1) else {
            self.lost.fetch_add(1, Relaxed);
            return;
        };
        self.sequence.store(sequence, Relaxed);
        let sample = if sample <= 0 || flags & COMMAND != 0 {
            flags |= COMMAND;
            started
        } else {
            sample
        };
        if sample <= 0 || sample > started || started > before || before > completed {
            self.lost.fetch_add(1, Relaxed);
            return;
        }
        let Ok(mut queue) = self.queue.try_lock() else {
            self.lost.fetch_add(1, Relaxed);
            return;
        };
        if queue.len() == LIMIT {
            queue.pop_front();
            self.lost.fetch_add(1, Relaxed);
        }
        queue.push_back(Step {
            sequence,
            epoch,
            sample,
            started,
            before,
            completed,
            flags,
            reserved: 0,
        });
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_steps_v1(
    id: u64,
    generation: u64,
    out: *mut Step,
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
            || !(1..=256).contains(&capacity)
            || bytes != size_of::<Step>()
        {
            return Err(invalid("controller timing batch"));
        }
        let e = engine(id)?;
        let port = e.port();
        if port.generation != generation {
            return Err(state("Controller timing owner expired"));
        }
        let steps = port
            .steps
            .as_deref()
            .ok_or_else(|| state("Controller timing disabled"))?;
        let mut queue = steps
            .queue
            .lock()
            .map_err(|_| state("Controller timing queue unavailable"))?;
        let n = queue.len().min(capacity);
        for (i, item) in queue.drain(..n).enumerate() {
            unsafe { out.add(i).write(item) };
        }
        unsafe {
            count.write(n);
            lost.write(steps.lost.load(Relaxed));
        }
        Ok(())
    })
}

#[cfg(test)]
mod checks {
    use super::*;

    #[test]
    fn invalid_batches_fail_before_engine_lookup() {
        let mut out = std::mem::MaybeUninit::<[Step; 257]>::uninit();
        let mut count = 0;
        let mut lost = 0;
        for (capacity, bytes) in [(0, 56), (257, 56), (1, 55)] {
            let result = unsafe {
                ar_engine_steps_v1(
                    0,
                    0,
                    out.as_mut_ptr().cast(),
                    capacity,
                    bytes,
                    &mut count,
                    &mut lost,
                )
            };
            assert_eq!(result, crate::abi::AR_ERR_INVALID_ARG);
        }
    }

    #[test]
    fn commands_and_observation_have_no_fictitious_physical_delivery() {
        let steps = Steps::default();
        steps.offer(7, 10, 11, 12, 13, flags(false, false, true));
        steps.offer(7, 10, 14, 15, 16, flags(true, true, true));
        steps.offer(8, 0, 17, 18, 19, flags(false, true, false));
        steps.offer(8, 20, 20, 21, 22, flags(true, true, true) | NEUTRAL);
        steps.offer(8, 24, 20, 21, 22, 0);
        steps.offer(8, 23, 24, 25, 24, 0);
        let q = steps.queue.lock().unwrap();
        assert_eq!(q.len(), 4);
        assert_eq!((q[3].sample, q[3].flags), (20, 15));
        assert_eq!((q[0].sample, q[0].flags), (10, 0));
        assert_eq!((q[1].sample, q[1].flags), (14, 7));
        assert_eq!((q[2].sample, q[2].flags), (17, 3));
        assert_eq!((q[2].sequence, q[2].epoch, q[2].reserved), (3, 8, 0));
        assert_eq!(steps.lost.load(Relaxed), 2);
    }

    #[test]
    fn contention_and_rollover_count_loss_without_blocking_the_writer() {
        let steps = Steps::default();
        let reader = steps.queue.lock().unwrap();
        steps.offer(1, 1, 2, 3, 4, 0);
        drop(reader);
        for _ in 0..=LIMIT {
            steps.offer(1, 1, 2, 3, 4, flags(false, true, true));
        }
        let q = steps.queue.lock().unwrap();
        assert_eq!(q.len(), LIMIT);
        assert_eq!(q.front().unwrap().sequence, 3);
        assert_eq!(q.back().unwrap().sequence, LIMIT as u64 + 2);
        assert_eq!(q.back().unwrap().flags, 6);
        assert_eq!(steps.lost.load(Relaxed), 2);
    }
}
