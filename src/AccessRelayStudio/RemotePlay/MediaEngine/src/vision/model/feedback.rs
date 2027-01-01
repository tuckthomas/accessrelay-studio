//! An OCR and environment owner, separate from prediction. A receipt may have one
//! recognition and subsequent explicitly requested reviews. A previous image
//! cannot be used to grade a new button press.
use super::{
    Arc, AtomicI64, Capture, Display, Image, Job, Mutex, Ocr, Provider, Result, Worker, elapsed_ms,
    ms_ticks, qpc_frequency, qpc_now,
};
use crate::vision::model::{image::Thumbnail, ocr::Heading};
use crate::{
    control::{
        bus::Port,
        scheduler::{Receipt, Tune},
    },
    journal::{self, Header},
    live_v3::*,
};
use std::sync::atomic::Ordering::*;

#[derive(Default)]
pub(super) struct Probe {
    heading: Mutex<Heading>,
    at: AtomicI64,
}
impl Probe {
    pub(super) fn sample(&self, src: Image<'_>, at: i64) {
        if !src.pixels.is_empty()
            && let Ok(mut h) = self.heading.try_lock()
            && h.cleared(src, at)
        {
            self.at.store(at, Release);
        }
    }
    pub(super) fn reset(&self) {
        self.at.store(0, Release);
        if let Ok(mut h) = self.heading.try_lock() {
            *h = Heading::default();
        }
    }
}

#[derive(Clone, Copy)]
struct Attempt {
    epoch: u64,
    receipt: Receipt,
    capture: i64,
    processing: f64,
}
#[derive(Default)]
struct Candidate {
    key: (String, String),
    count: u32,
}
struct Reader {
    port: Arc<Port>,
    provider: Provider,
    probe: Arc<Probe>,
    ocr: Ocr,
    hz: i64,
    tag: (u64, u64),
    pixels: Thumbnail,
    lines: Vec<Line>,
    record: Vec<u8>,
    next_read: i64,
    next_env: i64,
    env: Candidate,
    pending: Option<Attempt>,
    after: i64,
    first: bool,
    last: Option<Attempt>,
    armed: bool,
}
pub(super) fn start(
    cap: Arc<Capture>,
    display: Arc<Display>,
    provider: Provider,
    ocr: Ocr,
    probe: Arc<Probe>,
) -> Result<Worker> {
    let port = cap.port.clone();
    port.reviews.store(0, Release);
    port.journal.listen(true);
    let mut reader = Reader {
        port,
        provider,
        probe,
        ocr,
        hz: qpc_frequency(),
        tag: (0, 0),
        pixels: Thumbnail::default(),
        lines: Vec::with_capacity(MAX_LINES),
        record: vec![0; MAX_RECORD],
        next_read: 0,
        next_env: 0,
        env: Candidate::default(),
        pending: None,
        after: 0,
        first: true,
        last: None,
        armed: false,
    };
    Worker::start("ar-feedback", cap, display, 16, move |job, c, d| {
        reader.work(job, c, d)
    })
}
impl Drop for Reader {
    fn drop(&mut self) {
        self.port.journal.listen(false);
        if !std::thread::panicking() {
            let _ = self.finish("Capture ended before a fresh result was confirmed.");
        }
    }
}
impl Reader {
    fn simple(&mut self, op: u32, at: i64, elapsed: f64) -> Result<PolicyResult> {
        self.provider.policy(
            PolicyInput {
                op,
                capture: at,
                elapsed_ms: elapsed,
                ..Default::default()
            },
            &[],
            &[],
            &mut [],
        )
    }
    fn finish(&mut self, reason: &str) -> Result<()> {
        if let Some(a) = self.pending.take() {
            self.evaluate(a, false, reason)?;
        }
        Ok(())
    }
    fn collect(&mut self, at: i64) -> Result<()> {
        while let Some((epoch, r)) = self.port.journal.collect(at) {
            self.finish("The next attempt finished before a fresh result was confirmed.")?;
            self.after = r.completed;
            self.first = true;
            self.next_read = 0;
            self.pending = Some(Attempt {
                epoch,
                receipt: r,
                capture: 0,
                processing: 0.,
            });
            if epoch != self.tag.0 {
                self.finish("Controller session changed.")?;
            } else if !r.assigned {
                self.finish("This attempt had no assigned trigger.")?;
            }
        }
        Ok(())
    }
    fn evaluate(&mut self, a: Attempt, review: bool, reason: &str) -> Result<()> {
        let r = a.receipt;
        let (current, active, timing, tempo) = {
            let e = self.port.evidence.lock().map_err(|_| FAULT)?;
            (
                self.port.alive()
                    && self.port.generation == r.generation
                    && e.epoch == a.epoch
                    && self.port.epoch.load(Acquire) == a.epoch
                    && e.receipt.is_some_and(|x| {
                        x.generation == r.generation && (review || x.token == r.token)
                    }),
                e.context.flags & ARMED != 0 && self.port.fresh_until.load(Acquire) >= qpc_now(),
                e.timing,
                e.tempo,
            )
        };
        let recognized = a.capture >= r.completed && r.completed > 0;
        let completed = r.accepted && !r.cancelled;
        if completed && !review && self.tag.0 == a.epoch {
            self.last = Some(a);
        }
        let flags = u32::from(completed) * COMPLETED
            | u32::from(r.eligible) * ELIGIBLE
            | u32::from(r.can_adapt) * CAN_ADAPT
            | u32::from(r.changing) * CHANGING
            | u32::from(r.gap) * USED_GAP
            | u32::from(r.backup) * USED_BACKUP
            | u32::from(current) * CURRENT
            | u32::from(r.assigned) * ASSIGNED
            | u32::from(active) * ACTIVE
            | u32::from(review) * REVIEWED
            | u32::from(recognized) * RECOGNIZED;
        let mut q = PolicyInput {
            op: if review { REVIEW } else { EVALUATE },
            flags,
            capture: a.capture,
            token: r.token as i64,
            press: r.press,
            start: r.start,
            anchor: r.scheduled,
            completed: r.completed,
            actual_start: r.actual_start,
            actual_anchor: r.actual,
            target: r.target,
            duration_ms: r.duration_ms,
            fraction: r.fraction,
            lateness_ms: if r.actual > 0 {
                elapsed_ms(r.actual, r.scheduled, self.hz)
            } else {
                0.
            },
            recovery_ms: r.recovery_ms,
            adjustment_ms: r.adjustment_ms,
            correction_ms: if review { timing } else { r.correction_ms },
            tempo_ms: if review { tempo } else { r.tempo_ms },
            current_ms: timing,
            current_tempo_ms: tempo,
            processing_ms: a.processing,
            end_ms: r.end_ms,
            curve: r.curve,
            timing_jitter_ms: r.applied.timing,
            tempo_jitter_ms: r.applied.tempo,
            drift: r.applied.drift,
            load: r.applied.load,
            outlier: r.applied.outlier as u32,
            ..Default::default()
        };
        q.disposition.put(if reason.is_empty() && !active {
            "Assistance is off. Timing held."
        } else {
            reason
        })?;
        let plan = self.provider.policy(q, &[], &[], &mut [])?;
        let change = plan.flags & (TIMING | TEMPO) != 0;
        let next = if plan.flags & TIMING != 0 {
            plan.timing_ms
        } else {
            timing
        };
        let next_tempo = if plan.flags & TEMPO != 0 {
            plan.tempo_ms
        } else {
            tempo
        };
        let eligible = current
            && r.press > self.port.preference_at.load(Acquire)
            && active
            && recognized
            && completed
            && r.eligible
            && r.can_adapt
            && !r.changing
            && r.assigned
            && !r.gap
            && !r.backup
            && reason.is_empty()
            && q.correction_ms == timing
            && q.tempo_ms == tempo;
        let accepted = change
            && eligible
            && self.port.tune(
                a.epoch,
                qpc_now(),
                Tune {
                    token: r.token,
                    capture: a.capture,
                    current: timing,
                    current_tempo: tempo,
                    timing: next,
                    tempo: next_tempo,
                    review,
                    keyed: self.provider.keyed,
                },
            );
        let mut header = Header {
            generation: r.generation,
            epoch: a.epoch,
            token: r.token,
            at: qpc_now(),
            captured: a.capture,
            timing,
            tempo,
            kind: journal::FEEDBACK,
            flags: u32::from(review) * journal::REVIEW,
            ..Default::default()
        };
        let mut message = plan.message.read()?;
        if accepted {
            header.timing = next;
            header.tempo = next_tempo;
            header.flags |= u32::from(plan.flags & TIMING != 0) * journal::TIMING
                | u32::from(plan.flags & TEMPO != 0) * journal::TEMPO;
            if plan.flags & SESSION_ONLY != 0 {
                header.flags |= journal::SESSION;
            } else {
                q.flags |= ACCEPTED;
            }
        } else if change {
            header.flags |= journal::REJECTED;
            message = "Timing held because the result or controller session changed.";
        }
        q.op = COMMIT;
        q.decision = plan.decision;
        q.applied = header.timing;
        let mut n = message.len().min(512);
        while !message.is_char_boundary(n) {
            n -= 1;
        }
        q.disposition.put(&message[..n])?;
        let doc = self.provider.policy(q, &[], &[], &mut self.record)?;
        self.port
            .recordings
            .feedback(header, &self.record[..doc.bytes]);
        self.port.journal.post(header, &self.record[..doc.bytes]);
        Ok(())
    }
    fn work(&mut self, job: &Job, c: &Capture, d: &Display) -> Result<()> {
        let at = job.tag.meta.capture;
        let tag = (job.tag.owner, job.tag.meta.epoch);
        if tag != self.tag {
            self.finish("The capture or controller session changed.")?;
            self.last = None;
            self.tag = tag;
            self.env = Candidate::default();
            self.next_read = 0;
            self.next_env = 0;
            self.armed = false;
            self.probe.reset();
            self.simple(GRADE_RESET, at, 0.)?;
        }
        let update = d.preferences.lock().map_err(|_| FAULT)?.take();
        if let Some((changed, data)) = update {
            self.provider.policy(
                PolicyInput {
                    op: GRADE_CHANGE,
                    capture: changed,
                    ..Default::default()
                },
                &[],
                &data,
                &mut [],
            )?;
            self.env = Candidate::default();
            self.next_env = at + self.hz;
        }
        self.collect(at)?;
        let armed = job.context.flags & ARMED != 0;
        if armed != self.armed {
            self.armed = armed;
            self.next_env = at + self.hz * 2;
            self.env = Candidate::default();
        }
        if self.pending.is_none() && self.port.reviews.swap(0, AcqRel) == job.tag.owner {
            if let Some(previous) = self.last {
                self.evaluate(previous, true, "")?;
            } else {
                self.port
                    .emit(at, crate::control::bus::FAILURE, 27, job.tag.owner, 0);
            }
        }
        if self.pending.is_none() && armed && job.context.held_since == 0 && at >= self.next_env {
            return self.environment(job, c, d);
        }
        let manual = self
            .port
            .practice
            .try_lock()
            .ok()
            .and_then(|x| x.upgrade())
            .filter(|x| x.active());
        let stroke = manual.as_ref().map_or(0, |s| s.pending.load(Acquire));
        if stroke > 0 && self.pending.is_some() {
            self.finish("A manual stroke was started.")?;
        }
        if at < self.next_read || stroke > at {
            return Ok(());
        }
        if self.pending.is_some_and(|a| a.receipt.cancelled) && job.context.held_since != 0 {
            self.after = at;
        }
        let elapsed = if stroke > 0 {
            elapsed_ms(at, stroke, self.hz)
        } else if self.pending.is_none() {
            -1.
        } else if self.first {
            0.
        } else {
            elapsed_ms(at, self.after, self.hz)
        };
        let area = self.simple(GRADE_SEARCH, at, elapsed)?;
        self.first = false;
        if area.flags & GRADING == 0 {
            self.next_read = at + self.hz / 2;
            return self.finish("Automatic feedback is off.");
        }
        if elapsed > area.window_ms {
            return self.finish("No fresh result was confirmed before the feedback window closed.");
        }
        let start = qpc_now();
        let image = Image::from(job.frame.as_ref());
        let region = area.region;
        // A pending grading read takes precedence over opportunistic HUD OCR.
        d.urgent.store(start + self.hz / 6, Release);
        self.crop(image, region)?;
        if !self
            .ocr
            .read(self.pixels.image(), &mut self.lines, || !job.current(c, d))
            .map_err(|_| FAULT)?
            || !job.current(c, d)
        {
            return Ok(());
        }
        let token = self.pending.map_or(stroke, |a| a.receipt.token as i64);
        let cleared = self.probe.at.load(Acquire);
        let out = self.provider.policy(
            PolicyInput {
                op: GRADE_READ,
                token,
                capture: at,
                cleared,
                region,
                ..Default::default()
            },
            &self.lines,
            &[],
            &mut [],
        )?;
        if out.flags & HEADING != 0
            && let Ok(mut h) = self.probe.heading.lock()
            && (!h.active() || out.flags & RESULT != 0)
        {
            h.set(image, region, out.heading);
        }
        if stroke > 0
            && out.flags & RESULT != 0
            && out.started > stroke
            && out.started <= at
            && job.current(c, d)
            && let Some(slot) = manual.filter(|s| s.pending.load(Acquire) == stroke)
        {
            let verdict = self.provider.policy(
                PolicyInput {
                    op: STROKE_GRADE,
                    token: stroke,
                    capture: at,
                    ..Default::default()
                },
                &[],
                &[],
                &mut [],
            )?;
            slot.verdict(
                stroke,
                verdict.flags & STROKE_ACCEPTED != 0,
                verdict.message.read()?,
            );
        }
        if out.flags & RESULT != 0
            && out.started > self.after
            && out.started <= at
            && job.current(c, d)
            && let Some(mut a) = self.pending.take()
        {
            a.capture = at;
            a.processing = elapsed_ms(qpc_now(), start, self.hz);
            self.evaluate(a, false, "")?;
        }
        self.next_read = qpc_now()
            + ms_ticks(
                if self.pending.is_some() || stroke > 0 {
                    10.
                } else {
                    90.
                },
                self.hz,
            );
        Ok(())
    }
    fn crop(&mut self, image: Image<'_>, r: Region) -> Result<()> {
        let w = ((image.w as f64 * r.width).round_ties_even() as usize).max(1);
        let h = ((image.h as f64 * r.height).round_ties_even() as usize).max(1);
        let dims = if w.max(h) > 2048 {
            image.fit(r, 2048, 2048)
        } else {
            [w, h]
        };
        self.pixels.copy(image, r, dims).map_err(|_| FAULT)
    }
    fn environment(&mut self, job: &Job, c: &Capture, d: &Display) -> Result<()> {
        let at = job.tag.meta.capture;
        self.next_env = at + self.hz * 2;
        let area = self.simple(ENV_SEARCH, at, 0.)?;
        let region = area.region;
        self.crop(Image::from(job.frame.as_ref()), region)?;
        self.lines.clear();
        let image = self.pixels.image();
        if area.flags & OCR_NEEDED != 0
            && !self
                .ocr
                .read(image, &mut self.lines, || !job.current(c, d))
                .map_err(|_| FAULT)?
        {
            return Ok(());
        }
        let current = self.port.evidence.lock().map_err(|_| FAULT)?.context;
        if !job.current(c, d)
            || current.flags & ARMED == 0
            || current.token != 0
            || current.held_since != 0
        {
            return Ok(());
        }
        let out = self.provider.policy(
            PolicyInput {
                op: ENV_READ,
                capture: at,
                region,
                width: image.w as u32,
                height: image.h as u32,
                ..Default::default()
            },
            &self.lines,
            image.pixels,
            &mut [],
        )?;
        self.next_env = qpc_now() + ms_ticks(area.interval_ms.max(1000.), self.hz);
        if out.flags & ENV_CHANGE == 0 {
            self.env = Candidate::default();
            return Ok(());
        }
        let key = (
            out.control.read()?.to_owned(),
            out.option.read()?.to_owned(),
        );
        if key != self.env.key {
            self.env.key = key;
            self.env.count = 0;
        }
        self.env.count += 1;
        if self.env.count >= out.confirmations {
            let payload = serde_json::to_vec(
                &serde_json::json!({"control":self.env.key.0,"option":self.env.key.1}),
            )
            .map_err(|_| FAULT)?;
            self.port.journal.post(
                Header {
                    generation: self.port.generation,
                    epoch: job.tag.owner,
                    captured: at,
                    at: qpc_now(),
                    kind: journal::ENVIRONMENT,
                    ..Default::default()
                },
                &payload,
            );
            self.env = Candidate::default();
        } else {
            self.next_env = qpc_now() + ms_ticks(650., self.hz);
        }
        Ok(())
    }
}
