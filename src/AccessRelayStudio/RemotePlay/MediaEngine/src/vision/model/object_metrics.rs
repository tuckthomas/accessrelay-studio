//! One bounded telemetry owner per installed detector. Producers never wait
//! for readers, and only the explicit UI poll copies or sorts timing samples.
use std::{
    cell::Cell,
    sync::{
        Arc,
        atomic::{AtomicI64, AtomicU64, Ordering::Relaxed},
    },
};

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Timing {
    count: u32,
    reserved: u32,
    p50_ms: f64,
    p95_ms: f64,
    p99_ms: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct ObjectMetrics {
    admitted: u64,
    completed: u64,
    thumbnail_drops: u64,
    inference_drops: u64,
    stale_drops: u64,
    pub(crate) out_of_order: u64,
    pub(crate) history_gaps: u64,
    reads: u64,
    late_reads: u64,
    inference: Timing,
    capture_to_use: Timing,
    copy: Timing,
    metrics_id: u64,
}

const WINDOW: usize = 512;
struct Times {
    next: AtomicU64,
    ticks: [AtomicI64; WINDOW],
}
impl Default for Times {
    fn default() -> Self {
        Self {
            next: AtomicU64::new(0),
            ticks: std::array::from_fn(|_| AtomicI64::new(-1)),
        }
    }
}
impl Times {
    fn add(&self, start: i64, end: i64) {
        if end >= start {
            let slot = self.next.fetch_add(1, Relaxed) as usize % WINDOW;
            self.ticks[slot].store(end.saturating_sub(start), Relaxed);
        }
    }

    // Each slot is one complete measurement. A concurrent writer may appear
    // in this snapshot or the next. Never lock telemetry on an inference path.
    fn read(&self, hz: i64) -> Timing {
        let mut sorted = [0i64; WINDOW];
        let mut n = 0;
        for value in &self.ticks {
            let ticks = value.load(Relaxed);
            if ticks >= 0 {
                sorted[n] = ticks;
                n += 1;
            }
        }
        if n == 0 || hz <= 0 {
            return Timing::default();
        }
        sorted[..n].sort_unstable();
        let at = |p: usize| sorted[(n * p).div_ceil(100) - 1] as f64 * 1000. / hz as f64;
        Timing {
            count: n as u32,
            reserved: 0,
            p50_ms: at(50),
            p95_ms: at(95),
            p99_ms: at(99),
        }
    }
}

#[derive(Default)]
pub(crate) struct Counters {
    id: u64,
    admitted: AtomicU64,
    completed: AtomicU64,
    thumbnail_drops: AtomicU64,
    inference_drops: AtomicU64,
    stale_drops: AtomicU64,
    out_of_order: AtomicU64,
    history_gaps: AtomicU64,
    reads: AtomicU64,
    late_reads: AtomicU64,
    inference: Times,
    capture_to_use: Times,
    copy: Times,
}
impl Counters {
    pub(super) fn new(id: u64) -> Self {
        Self {
            id,
            ..Default::default()
        }
    }
    pub(crate) fn snapshot(&self, hz: i64) -> ObjectMetrics {
        ObjectMetrics {
            admitted: self.admitted.load(Relaxed),
            completed: self.completed.load(Relaxed),
            thumbnail_drops: self.thumbnail_drops.load(Relaxed),
            inference_drops: self.inference_drops.load(Relaxed),
            stale_drops: self.stale_drops.load(Relaxed),
            out_of_order: self.out_of_order.load(Relaxed),
            history_gaps: self.history_gaps.load(Relaxed),
            reads: self.reads.load(Relaxed),
            late_reads: self.late_reads.load(Relaxed),
            inference: self.inference.read(hz),
            capture_to_use: self.capture_to_use.read(hz),
            copy: self.copy.read(hz),
            metrics_id: self.id,
        }
    }
    pub(crate) fn copied(&self, start: i64, end: i64) {
        self.copy.add(start, end);
    }
    pub(super) fn completed(&self, start: i64, end: i64) {
        self.inference.add(start, end);
        self.completed.fetch_add(1, Relaxed);
    }
    pub(super) fn read(&self, capture: Option<i64>, now: i64) {
        self.reads.fetch_add(1, Relaxed);
        if let Some(at) = capture {
            self.capture_to_use.add(at, now);
        } else {
            self.late_reads.fetch_add(1, Relaxed);
        }
    }
    pub(super) fn stale(&self) {
        self.stale_drops.fetch_add(1, Relaxed);
    }
    pub(crate) fn out_of_order(&self) {
        self.out_of_order.fetch_add(1, Relaxed);
    }
    pub(crate) fn history_gap(&self) {
        self.history_gaps.fetch_add(1, Relaxed);
    }
    pub(crate) fn thumbnail_drop(&self) {
        self.thumbnail_drops.fetch_add(1, Relaxed);
    }
    pub(super) fn inference_drop(&self) {
        self.inference_drops.fetch_add(1, Relaxed);
    }
}

// Latest::offer can evict a queued value or refuse it on contention. Charge
// the unclaimed value's own detector, even if a different model replaces it.
pub(super) struct Queued<T> {
    pub value: T,
    pub metrics: Arc<Counters>,
    inference: bool,
    waiting: Cell<bool>,
}
impl<T> Queued<T> {
    pub(super) fn thumbnail(value: T, metrics: Arc<Counters>) -> Self {
        Self {
            value,
            metrics,
            inference: false,
            waiting: Cell::new(true),
        }
    }
    pub(super) fn inference(value: T, metrics: Arc<Counters>) -> Self {
        metrics.admitted.fetch_add(1, Relaxed);
        Self {
            value,
            metrics,
            inference: true,
            waiting: Cell::new(true),
        }
    }
    pub(super) fn claim(&self, current: bool) -> bool {
        if self.waiting.replace(false) && !current {
            self.metrics.stale();
        }
        current
    }
}
impl<T> Drop for Queued<T> {
    fn drop(&mut self) {
        if self.waiting.get() {
            if self.inference {
                self.metrics.inference_drop();
            } else {
                self.metrics.thumbnail_drop();
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::vision::frame::Latest;
    use std::mem::offset_of;

    #[test]
    fn object_metrics_v1_layout_and_unmeasured_times() {
        assert_eq!(size_of::<ObjectMetrics>(), 176);
        assert_eq!(size_of::<Timing>(), 32);
        assert_eq!(offset_of!(ObjectMetrics, inference), 72);
        assert_eq!(offset_of!(ObjectMetrics, capture_to_use), 104);
        assert_eq!(offset_of!(ObjectMetrics, copy), 136);
        assert_eq!(offset_of!(ObjectMetrics, metrics_id), 168);
        let snapshot = Counters::new(123).snapshot(1000);
        assert_eq!(snapshot.metrics_id, 123);
        assert_eq!(snapshot.inference.count, 0);
        assert_eq!(snapshot.capture_to_use.count, 0);
        assert_eq!(snapshot.copy.count, 0);
    }

    #[test]
    fn recent_timings_use_nearest_rank_without_resetting_on_poll() {
        let metrics = Counters::new(1);
        for duration in 1..=513 {
            metrics.copied(100, 100 + duration * 2);
        }
        metrics.copied(100, 99);
        for _ in 0..2 {
            let t = metrics.snapshot(2000).copy;
            assert_eq!(t.count, 512);
            assert_eq!((t.p50_ms, t.p95_ms, t.p99_ms), (257., 488., 508.));
        }
        metrics.read(None, 12);
        metrics.read(Some(1), 13);
        let s = metrics.snapshot(2000);
        assert_eq!((s.reads, s.late_reads), (2, 1));
        assert_eq!((s.capture_to_use.count, s.capture_to_use.p50_ms), (1, 6.));
    }

    #[test]
    fn evictions_and_expiry_charge_the_original_detector_once() {
        let first = Arc::new(Counters::new(1));
        let next = Arc::new(Counters::new(2));
        let thumbnails = Latest::new().unwrap();
        let inference = Latest::new().unwrap();
        assert!(thumbnails.offer(Queued::thumbnail(0, first.clone())));
        assert!(thumbnails.offer(Queued::thumbnail(1, next.clone())));
        assert!(!thumbnails.take().unwrap().claim(false));
        assert!(inference.offer(Queued::inference(0, first.clone())));
        assert!(inference.offer(Queued::inference(1, next.clone())));
        assert!(inference.take().unwrap().claim(true));
        // A job can finish and expire before publication.
        next.completed(20, 27);
        next.stale();
        let old = first.snapshot(1000);
        let new = next.snapshot(1000);
        assert_eq!(
            (old.thumbnail_drops, old.inference_drops, old.stale_drops),
            (1, 1, 0)
        );
        assert_eq!(
            (new.thumbnail_drops, new.inference_drops, new.stale_drops),
            (0, 0, 2)
        );
        assert_eq!((old.admitted, old.completed), (1, 0));
        assert_eq!((new.admitted, new.completed), (1, 1));
        assert_eq!((new.inference.count, new.inference.p95_ms), (1, 7.));
    }
}
