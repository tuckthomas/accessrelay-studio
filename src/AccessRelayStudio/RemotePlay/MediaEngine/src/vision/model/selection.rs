//! Models are opened by the configuration caller. The live thread only reads
//! a small routing snapshot. A late completion belongs to its original detector.
use super::super::{
    Stop,
    objects::{Modes, Sampler},
};
use super::{
    Body, Detections, Display, Hands, Models, Objects, Policy, Pose, object_metrics::Counters,
};
use crate::{
    abi::AR_ERR_NOT_READY,
    d3d12::qpc_now,
    engine::{Error, invalid, state},
    live_v3::FAULT,
};
use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex, RwLock, TryLockError,
        atomic::{AtomicBool, AtomicU32, Ordering::*},
    },
};

const POSE: u32 = 1 << 3;
const HAND: u32 = 1 << 7;
const CUDA: u32 = 1 << 8;
const OBJECTS: u32 = 1 << 5;
const OBJECTS_CUDA: u32 = 1 << 11;
const FALLBACKS: u32 = 63 << 17;

#[derive(Default)]
struct Pending {
    pose: Option<(Pose, bool)>,
    hand: Option<Hands>,
    pose_stop: Option<Arc<Stop>>,
    hand_stop: Option<Arc<Stop>>,
}

pub(super) struct Detector {
    pub(super) metrics: Arc<Counters>,
    pub(super) sampler: Mutex<Sampler>,
    pub(super) model: Mutex<Objects>,
    pub(super) results: Mutex<VecDeque<Arc<Detections>>>,
    pub(super) failed: AtomicBool,
    stop: Arc<Stop>,
}
struct Route {
    detector: Option<Arc<Detector>>,
    policy: Policy,
    changed: i64,
    cuda: bool,
}
impl Route {
    fn new(model: Option<Objects>, cuda: bool, changed: i64) -> Self {
        let policy = model.as_ref().map(|m| m.policy).unwrap_or_default();
        let detector = model.map(|m| {
            let metrics = Arc::new(Counters::new(m.metrics_id()));
            Arc::new(Detector {
                stop: m.runner.stop.clone(),
                sampler: Mutex::new(m.sampler(metrics.clone())),
                metrics,
                model: Mutex::new(m),
                results: Mutex::new(VecDeque::with_capacity(8)),
                failed: AtomicBool::new(false),
            })
        });
        Self {
            detector,
            policy,
            changed,
            cuda,
        }
    }
    fn terminate(&self) {
        if let Some(d) = &self.detector {
            d.stop.terminate();
        }
    }
}

pub(crate) struct Selection {
    pub(super) deferred: bool,
    pub(super) enabled: AtomicBool,
    pub(crate) supported: bool,
    flags: AtomicU32,
    pending: Mutex<Pending>,
    // A UI telemetry read must not cause a concurrent scheduling read to fail.
    route: RwLock<Route>,
}
impl Selection {
    pub(super) fn new(models: &mut Models, tracking: bool, deferred: bool, enabled: bool) -> Self {
        let supported = !tracking && (models.primary.is_some() || deferred);
        let flags = models.modes() & (POSE | HAND | CUDA | OBJECTS | OBJECTS_CUDA);
        Self {
            deferred,
            supported,
            enabled: AtomicBool::new(enabled),
            flags: AtomicU32::new(flags),
            pending: Mutex::default(),
            route: RwLock::new(Route::new(models.objects.take(), models.objects_cuda, 0)),
        }
    }
    pub(crate) fn modes(&self, current: u32) -> u32 {
        current & !(POSE | HAND | CUDA | OBJECTS | OBJECTS_CUDA | FALLBACKS)
            | self.flags.load(Acquire)
    }
    pub(super) fn primary_cuda(&self) -> bool {
        self.flags.load(Acquire) & CUDA != 0
    }
    pub(super) fn pose_changed(&self, slot: usize, rank: u32) {
        let shift = 17 + 3 * slot;
        let _ = self
            .flags
            .fetch_update(AcqRel, Acquire, |f| Some(f & !(7 << shift) | rank << shift));
    }
    pub(super) fn on_cpu(&self, detector: &Arc<Detector>) {
        if let Ok(mut route) = self.route.write()
            && route
                .detector
                .as_ref()
                .is_some_and(|d| Arc::ptr_eq(d, detector))
        {
            route.cuda = false;
            route.changed = qpc_now();
            self.flags.fetch_and(!OBJECTS_CUDA, Release);
        }
    }
    pub(crate) fn stop(&self) {
        if let Ok(p) = self.pending.lock() {
            for stop in [&p.pose_stop, &p.hand_stop].into_iter().flatten() {
                stop.terminate();
            }
        }
        if let Ok(route) = self.route.read() {
            route.terminate();
        }
    }
    pub(crate) fn install(&self, mut models: Models) -> Result<(), Error> {
        if !self.supported {
            return Err(state("Live model changes unavailable"));
        }
        if let Some(model) = models.objects.take() {
            let mut next = Route::new(Some(model), models.objects_cuda, 0);
            let old = {
                let mut route = self
                    .route
                    .write()
                    .map_err(|_| state("Detector unavailable"))?;
                next.changed = qpc_now();
                let flags = OBJECTS | if next.cuda { OBJECTS_CUDA } else { 0 };
                let _ = self.flags.fetch_update(AcqRel, Acquire, |f| {
                    Some(f & !(OBJECTS | OBJECTS_CUDA) | flags)
                });
                std::mem::replace(&mut *route, next)
            };
            old.terminate();
            return Ok(());
        }
        let mut p = self
            .pending
            .lock()
            .map_err(|_| state("Pose loader unavailable"))?;
        if self.deferred
            && self.flags.load(Acquire) & POSE == 0
            && let Some(model) = models.primary.take()
        {
            p.pose_stop = Some(model.runner.stop.clone());
            p.pose = Some((model, models.cuda[0]));
            self.flags
                .fetch_or(POSE | if models.cuda[0] { CUDA } else { 0 }, Release);
        } else if self.flags.load(Acquire) & (POSE | HAND) == POSE
            && let Some(model) = models.hands.take()
        {
            p.hand_stop = Some(model.runner.stop.clone());
            p.hand = Some(model);
            self.flags.fetch_or(HAND, Release);
        } else {
            return Err(invalid("Duplicate or unavailable live model"));
        }
        Ok(())
    }
    pub(crate) fn configure(&self, enabled: bool, modes: &[u8]) -> Result<(), Error> {
        let modes = Modes::parse(modes).ok_or_else(|| invalid("Object choices"))?;
        if enabled && (!self.supported || self.flags.load(Acquire) & POSE == 0) {
            return Err(state("Pose has not been loaded"));
        }
        let mut route = self
            .route
            .write()
            .map_err(|_| state("Detector unavailable"))?;
        if modes.first().is_some() && route.detector.is_none() {
            return Err(state("Object model has not been loaded"));
        }
        if modes.first().is_none() && route.detector.is_some() {
            let old = std::mem::replace(&mut *route, Route::new(None, false, qpc_now()));
            self.flags.fetch_and(!(OBJECTS | OBJECTS_CUDA), Release);
            self.enabled.store(enabled, Release);
            drop(route);
            old.terminate();
            return Ok(());
        }
        if route.policy.modes != modes {
            route.policy.modes = modes;
            route.changed = qpc_now();
        }
        self.enabled.store(enabled, Release);
        Ok(())
    }
    pub(super) fn attach(&self, body: &mut Body) -> Result<(), i32> {
        if body.primary.is_none()
            || (!body.hands.installed() && self.flags.load(Acquire) & HAND != 0)
        {
            let mut p = self.pending.lock().map_err(|_| FAULT)?;
            if let Some((primary, cuda)) = p.pose.take() {
                body.primary = Some(primary);
                body.cuda[0] = cuda;
            }
            if let Some(hand) = p.hand.take() {
                drop(p);
                body.hands.install(hand);
            }
        }
        Ok(())
    }
    pub(crate) fn metrics(&self) -> Result<Option<Arc<Counters>>, Error> {
        let r = self.route.try_read().map_err(|error| match error {
            TryLockError::WouldBlock => (AR_ERR_NOT_READY, "Detector selection busy".into()),
            TryLockError::Poisoned(_) => state("Detector unavailable"),
        })?;
        Ok(r.detector.as_ref().map(|d| d.metrics.clone()))
    }
    pub(super) fn scheduled(
        &self,
        movement: bool,
        signals: bool,
    ) -> Option<(Policy, Arc<Counters>)> {
        let r = self.route.try_read().ok()?;
        let detector = r.detector.as_ref()?;
        (r.policy.modes.active(movement, signals) && !detector.failed.load(Acquire))
            .then(|| (r.policy, detector.metrics.clone()))
    }
    pub(super) fn work(&self, at: i64) -> Option<(Arc<Detector>, Policy, i64)> {
        let r = self.route.try_read().ok()?;
        if r.changed > at || r.policy.modes.first().is_none() {
            return None;
        }
        Some((r.detector.clone()?, r.policy, r.changed))
    }
    pub(super) fn accepts(&self, detector: &Arc<Detector>, changed: i64) -> bool {
        self.route.try_read().ok().is_some_and(|r| {
            r.changed == changed
                && r.detector
                    .as_ref()
                    .is_some_and(|d| Arc::ptr_eq(d, detector))
                && !detector.failed.load(Acquire)
        })
    }
    pub(super) fn clear(&self) {
        if let Ok(r) = self.route.read()
            && let Some(d) = &r.detector
            && let Ok(mut l) = d.results.lock()
        {
            l.clear();
        }
    }
    pub(crate) fn failed(&self) -> bool {
        self.route
            .try_read()
            .ok()
            .is_some_and(|r| r.detector.as_ref().is_some_and(|d| d.failed.load(Acquire)))
    }
}
impl Display {
    pub(super) fn object_snapshot(
        &self,
        role: Option<usize>,
        r: &mut crate::live_v3::Request,
        now: i64,
        allow: impl Fn(&Detections, Policy) -> bool,
    ) -> Option<Arc<Detections>> {
        let route = self.selection.route.try_read().ok()?;
        let policy = route.policy;
        r.object_mode = policy.modes.mode(role.or_else(|| policy.modes.first())?);
        if r.object_mode == 0 {
            return None;
        }
        r.model = policy.id;
        let detector = route.detector.as_ref()?;
        if self.failed.load(Acquire) & 2 != 0 || detector.failed.load(Acquire) {
            r.object_state = 4;
            return None;
        }
        r.object_state = 3;
        let result = detector.results.try_lock().ok().and_then(|history| {
            history
                .iter()
                .rev()
                .find(|v| v.capture >= route.changed && allow(v, policy))
                .cloned()
        });
        // Preview and recording ask for presentation snapshots. Only the
        // providers actually consuming detection data affect the late rate.
        if role.is_some() {
            detector
                .metrics
                .read(result.as_ref().map(|v| v.capture), now);
        }
        let result = result?;
        r.object_capture = result.capture;
        r.object_sequence = result.sequence;
        r.object_state = 5;
        Some(result)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn metrics_distinguish_empty_selection_and_live_replacement() {
        let selection = Selection::new(&mut Models::default(), false, true, true);
        assert!(matches!(selection.metrics(), Ok(None)));
        let _publishing = selection.route.write().unwrap();
        assert!(matches!(selection.metrics(), Err((AR_ERR_NOT_READY, _))));
    }
    #[test]
    fn object_preferences_are_per_subscriber_and_bounded() {
        let x = Modes::parse(&[0, 1, 0, 2]).unwrap();
        assert_eq!(x.mode(0), 0);
        assert_eq!(x.mode(1), 1);
        assert_eq!(x.mode(2), 0);
        assert_eq!(x.mode(3), 2);
        assert!(!x.active(false, false));
        assert!(x.active(true, false));
        assert!(x.active(false, true));
        assert!(Modes::parse(&[0, 3]).is_none());
        assert!(Modes::parse(&[0; 35]).is_none());
        assert!(Modes::parse(&[2]).is_none());
    }
}
