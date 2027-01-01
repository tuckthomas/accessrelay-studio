//! Optional landmarks. Only a bounded patch and the corresponding immutable
//! body sample cross this queue, never the source frame or release state.
use super::*;

struct Work {
    patch: Arc<HandPatch>,
    pose: Arc<Poses>,
    until: i64,
    _occupied: Option<Arc<()>>,
}
impl Work {
    fn current(&self, cap: &Capture, d: &Display) -> bool {
        let p = &self.pose;
        let token = if p.shot { p.token } else { 0 };
        cap.running()
            && d.selection.enabled.load(Acquire)
            && d.failed.load(Acquire) & 8 == 0
            && p.tag.owner == cap.port.epoch.load(Acquire)
            && p.tag.revision == d.revision.load(Acquire)
            && p.tag.meta.epoch == cap.source.load(Acquire)
            && token == d.priority.load(Acquire)
            && (p.diagnostic == 0
                || cap.port.recordings.diagnostic_ticket(cap, p.at) == p.diagnostic)
            && qpc_now() <= self.until
    }
}

pub(super) struct Lane {
    cap: Arc<Capture>,
    display: Arc<Display>,
    hz: i64,
    installed: bool,
    worker: Option<Worker<Work>>,
    // One being prepared, one pending and one in flight. Each image is at
    // most 1024 x 1024 BGRA; its storage is reused across shot tokens.
    patches: [Arc<HandPatch>; 3],
}

impl Lane {
    pub(super) fn new(
        cap: Arc<Capture>,
        display: Arc<Display>,
        runner: Option<Hands>,
        hz: i64,
    ) -> Self {
        let mut lane = Self {
            cap,
            display,
            hz,
            installed: false,
            worker: None,
            patches: std::array::from_fn(|_| Arc::default()),
        };
        if let Some(model) = runner {
            lane.install(model);
        }
        lane
    }
    pub(super) fn installed(&self) -> bool {
        self.installed
    }
    pub(super) fn active(&self) -> bool {
        self.worker.is_some() && self.display.failed.load(Acquire) & 8 == 0
    }
    pub(super) fn install(&mut self, mut runner: Hands) {
        self.installed = true;
        let hz = self.hz;
        let worker = Worker::<Work>::spawn(
            "ar-hand",
            self.cap.clone(),
            self.display.clone(),
            8,
            Work::current,
            move |job, cap, display| {
                let start = qpc_now();
                let result = runner.detect(&job.patch);
                let elapsed = elapsed_ms(qpc_now(), start, hz);
                let failed = result.is_err();
                if job.current(cap, display) {
                    if let Ok(Some(hand)) = result {
                        let _ = job.pose.hand.set((hand, elapsed));
                    }
                    display.present(&job.pose);
                }
                if failed && cap.running() {
                    // An optional landmark failure must not disable body pose.
                    display.failed.fetch_or(8, Release);
                }
                Ok(())
            },
        );
        match worker {
            Ok(worker) => self.worker = Some(worker),
            Err(_) => {
                self.display.failed.fetch_or(8, Release);
            }
        }
    }
    pub(super) fn offer(
        &mut self,
        image: Image<'_>,
        pose: &Arc<Poses>,
        people: &[Person],
        diagnostic: &Diagnostic,
    ) -> bool {
        let Some(worker) = &self.worker else {
            return false;
        };
        let until = if pose.shot {
            pose.until
                .min(pose.at.saturating_add(ms_ticks(105., self.hz)))
        } else {
            pose.until
        };
        if qpc_now() >= until || worker.queue.closed() {
            return false;
        }
        let Some(slot) = self.patches.iter_mut().find(|p| Arc::strong_count(p) == 1) else {
            return false;
        };
        let Some(patch) = Arc::get_mut(slot) else {
            return false;
        };
        if !matches!(patch.prepare(image, pose.region, people), Ok(true)) {
            return false;
        }
        let task = Work {
            patch: slot.clone(),
            pose: pose.clone(),
            until,
            _occupied: diagnostic.occupied.clone(),
        };
        task.current(&self.cap, &self.display) && worker.queue.offer(task)
    }
}

#[cfg(test)]
mod checks {
    use super::*;
    use crate::control::bus::Port;

    #[test]
    fn hand_completion_cannot_retag_another_shot_or_capture() {
        let (port, _commands) = Port::create(9).unwrap();
        let cap = Capture::new(port, None, false, true).unwrap();
        let display = Display::new(&mut Models::default(), false, true, true);
        cap.source.store(7, Release);
        display.priority.store(5, Release);
        let mut job = Work {
            pose: Arc::new(Poses {
                tag: display.tag(
                    1,
                    Metadata {
                        epoch: 7,
                        ..Default::default()
                    },
                ),
                at: 100,
                token: 5,
                shot: true,
                ..Default::default()
            }),
            patch: Arc::default(),
            until: i64::MAX,
            _occupied: None,
        };
        assert!(job.current(&cap, &display));
        display.priority.store(6, Release);
        assert!(!job.current(&cap, &display));
        display.priority.store(5, Release);
        cap.source.store(8, Release);
        assert!(!job.current(&cap, &display));
        cap.source.store(7, Release);
        job.until = 0;
        assert!(!job.current(&cap, &display));
        job.until = i64::MAX;
        Arc::get_mut(&mut job.pose).unwrap().diagnostic = 4;
        assert!(!job.current(&cap, &display)); // no diagnostic recording
        Arc::get_mut(&mut job.pose).unwrap().diagnostic = 0;
        cap.port.revoke();
        assert!(!job.current(&cap, &display));
    }

    #[test]
    fn pending_hands_do_not_block_predictions_or_rewind_the_overlay() {
        let display = Display::new(&mut Models::default(), false, true, true);
        let tag = display.tag(
            1,
            Metadata {
                epoch: 2,
                ..Default::default()
            },
        );
        let body = Arc::new(Poses {
            tag,
            at: 100,
            shot: true,
            token: 4,
            ..Default::default()
        });
        *display.prediction.lock().unwrap() = Some(body.clone());
        assert!(body.hand.get().is_none());
        let after = Arc::new(Poses {
            tag,
            at: 120,
            shot: true,
            diagnostic: 4,
            token: 4,
            ..Default::default()
        });
        display.present(&after);
        assert!(body.hand.set((Hand::default(), 3.)).is_ok());
        display.present(&body);
        assert_eq!(display.poses.lock().unwrap().as_ref().unwrap().at, 120);
        assert_eq!(display.prediction.lock().unwrap().as_ref().unwrap().at, 100);
        display.revision.fetch_add(1, AcqRel);
        let late = Arc::new(Poses {
            tag,
            at: 140,
            ..Default::default()
        });
        display.present(&late);
        assert_eq!(display.poses.lock().unwrap().as_ref().unwrap().at, 120);
    }
}
