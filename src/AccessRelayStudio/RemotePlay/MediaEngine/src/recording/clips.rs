//! A single owner cuts the rolling stream. The separate file worker receives
//! immutable cuts, sharing packet storage across concurrent or overlapping shots.
use super::{
    evidence::{self, Evidence},
    tap::{Item, Trigger},
    video::{self, Packet, Stream, Window},
    *,
};
use crate::control::{ms_ticks, scheduler::Receipt};
use serde_json::json;
use std::{
    collections::{HashMap, HashSet, VecDeque},
    sync::mpsc,
};
const MAX_RING: usize = 64 << 20;
const MAX_ROWS: usize = 16 << 20;
const MAX_CUTS: usize = 3;
fn ticks(n: i32) -> i64 {
    ms_ticks(f64::from(n), qpc_frequency())
}
struct Row {
    at: i64,
    pts: Option<i64>,
    bytes: Vec<u8>,
    counted: AtomicBool,
}
struct Shot {
    number: u32,
    start: Trigger,
    attempt: Option<Receipt>,
    end: i64,
    feedback: Option<Value>,
    captured: Option<i64>,
}
struct Cut {
    shot: Shot,
    rows: Vec<Arc<Row>>,
    packets: Vec<Packet>,
    matched: HashSet<i64>,
    ack: HashMap<i64, bool>,
    reason: &'static str,
}
#[derive(Default)]
struct Ring {
    packets: VecDeque<Packet>,
    size: usize,
    rows: VecDeque<Arc<Row>>,
    metadata: usize,
    key: i64,
    ack: HashMap<i64, bool>,
    shots: Vec<Shot>,
    number: u32,
    evidence: Evidence,
}
impl Ring {
    fn add(&mut self, p: Packet) {
        let now = p.at;
        if p.key {
            self.key = now;
        }
        self.size += p.data.len();
        self.packets.push_back(p);
        while self.packets.front().is_some_and(|f| {
            self.size > MAX_RING || self.packets.len() > 600 || now - f.at > ticks(9000) || !f.key
        }) {
            self.size -= self.packets.pop_front().unwrap().data.len();
        }
        if self.packets.is_empty() {
            self.key = 0;
        }
    }
    fn row(&mut self, o: &tap::Observation, queued: i64, job: &Job) -> io::Result<()> {
        let bytes = serde_json::to_vec(&self.evidence.frame(o, ms(qpc_now() - queued)))?;
        self.metadata += bytes.len();
        let at = o.meta.capture;
        self.rows.push_back(Arc::new(Row {
            at,
            pts: o.meta.pts,
            bytes,
            counted: AtomicBool::new(false),
        }));
        while self.rows.front().is_some_and(|r| {
            self.metadata > MAX_ROWS || self.rows.len() > 900 || at - r.at > ticks(6000)
        }) {
            let old = self.rows.pop_front().unwrap();
            if self
                .shots
                .iter()
                .any(|s| old.at >= s.start.context.trigger_at - ticks(300) && old.at <= s.end)
            {
                job.counts.events.fetch_add(1, Relaxed);
            }
            self.metadata -= old.bytes.len();
            self.ack.remove(&old.at);
        }
        self.ack.retain(|t, _| at - *t <= ticks(6000));
        Ok(())
    }
    fn cut(&self, shot: Shot) -> Cut {
        let from = shot.start.context.trigger_at - ticks(300);
        let mut times = HashMap::new();
        let mut ack = HashMap::new();
        let rows = self
            .rows
            .iter()
            .filter(|r| r.at >= from && r.at <= shot.end)
            .map(|r| {
                if let Some(&answer) = self.ack.get(&r.at) {
                    ack.insert(r.at, answer);
                }
                times
                    .entry(r.pts.unwrap_or(r.at))
                    .and_modify(|v| *v = 0)
                    .or_insert(r.at);
                r.clone()
            })
            .collect::<Vec<_>>();
        let (mut packets, mut matched) = (Vec::new(), HashSet::new());
        let mut key = None;
        let mut bounds = None;
        let mut end = 0;
        let exact = |p: &Packet| {
            times
                .get(&p.pts.unwrap_or(p.at))
                .copied()
                .filter(|t| *t > 0 && (p.at - *t).abs() <= qpc_frequency())
        };
        for (i, p) in self.packets.iter().enumerate() {
            if p.key && bounds.is_none() {
                key = Some(i);
            }
            if let (Some(k), Some(t)) = (key, exact(p)) {
                bounds.get_or_insert((k, t - p.at));
                end = i;
            }
        }
        if let Some((k, mut offset)) = bounds {
            let mut last_match = None;
            for i in k..=end {
                let src = &self.packets[i];
                if src.epoch != self.packets[k].epoch
                    || i > k && src.pts.is_some() && src.pts <= self.packets[i - 1].pts
                {
                    break;
                }
                let mut p = src.clone();
                let hit = exact(src);
                if let Some(t) = hit {
                    offset = t - p.at;
                }
                p.at += offset;
                // A burst may compress the interval before this match. Only interpolate
                // unobserved reference pictures. Never move a known capture timestamp.
                if packets.last().is_some_and(|prev: &Packet| prev.at >= p.at) {
                    let first = last_match.map_or(0, |v: usize| v + 1);
                    let count = packets.len() - first + 1;
                    let left = if first == 0 {
                        p.at - (count as i64) * qpc_frequency() / 60
                    } else {
                        packets[first - 1].at
                    };
                    if p.at - left < count as i64 {
                        break;
                    }
                    for (n, prev) in packets[first..].iter_mut().enumerate() {
                        prev.at = left + (p.at - left) * (n as i64 + 1) / (count as i64);
                    }
                }
                if hit.is_some() {
                    last_match = Some(packets.len());
                    matched.insert(p.at);
                }
                packets.push(p);
            }
        }
        let reason = if self.rows.back().is_none_or(|r| r.at < shot.end) {
            "stopped"
        } else if shot.captured.is_some() {
            "feedback"
        } else {
            "timeout"
        };
        Cut {
            shot,
            rows,
            packets,
            matched,
            ack,
            reason,
        }
    }
    fn ready(&mut self, tx: &mpsc::SyncSender<Cut>, stop: bool) -> io::Result<()> {
        let last = self.rows.back().map_or(0, |r| r.at);
        let mut i = 0;
        while i < self.shots.len() {
            let shot = &self.shots[i];
            if !stop
                && last
                    <= shot.end
                        + if shot.captured.is_some() {
                            0
                        } else {
                            ticks(250)
                        }
            {
                i += 1;
                continue;
            }
            let shot = self.shots.remove(i);
            let cut = self.cut(shot);
            tx.try_send(cut)
                .map_err(|_| io::Error::other("Clip storage queue full or unavailable"))?;
        }
        Ok(())
    }
    fn run(
        &mut self,
        job: &Job,
        rx: tap::Inlet,
        tx: mpsc::SyncSender<Cut>,
    ) -> io::Result<&'static str> {
        let _apartment = crate::platform::Apartment::mta()
            .ok_or_else(|| io::Error::other("Clip COM initialization failed"))?;
        let mut stream = Stream::default();
        let mut window = Window::default();
        let mut frames = Vec::with_capacity(8);
        let mut reason = None;
        loop {
            if reason.is_none() {
                reason = job.reason();
            }
            if reason.is_some() {
                job.pause();
            }
            let incoming = rx.recv_timeout(Duration::from_millis(20)).ok();
            let done = incoming.is_none() && reason.is_some();
            if let Some(q) = incoming {
                let expired = qpc_now() - q.at > ticks(2000);
                match q.item {
                    Item::Trigger(start) => {
                        if self.shots.len() >= 64 || self.number >= 4096 {
                            return Err(io::Error::other(
                                "Shot recording reached its safety limit",
                            ));
                        }
                        self.number += 1;
                        let end = start.context.trigger_at + ticks(4000);
                        self.shots.push(Shot {
                            number: self.number,
                            start,
                            end,
                            feedback: None,
                            captured: None,
                            attempt: None,
                        });
                    }
                    Item::Receipt(epoch, r) => {
                        if let Some(s) = self.shots.iter_mut().find(|s| {
                            s.start.owner == epoch && s.start.context.trigger_at == r.press
                        }) {
                            s.attempt = Some(r);
                        }
                    }
                    Item::Feedback(h, bytes) => {
                        if let Some(s) = self.shots.iter_mut().find(|s| {
                            s.start.owner == h.epoch
                                && s.attempt.is_some_and(|r| {
                                    r.token == h.token && r.generation == h.generation
                                })
                        }) {
                            s.feedback = serde_json::from_slice(&bytes).ok();
                            if h.captured >= s.start.context.trigger_at
                                && h.captured <= s.start.context.trigger_at + ticks(4000)
                            {
                                s.captured = Some(h.captured);
                                s.end = h.captured + ticks(500);
                            }
                        }
                    }
                    Item::Decision(at, accepted) => {
                        self.ack.insert(at, accepted);
                    }
                    Item::Packet(p, seq) => {
                        if expired {
                            stream.gap();
                            job.counts.packets.fetch_add(1, Relaxed);
                        } else if let Some(packet) = stream.packet(&p, seq) {
                            self.add(packet);
                        }
                    }
                    Item::Frame(o, pixels) => {
                        self.row(&o, q.at, job)?;
                        if !expired && let Some(f) = pixels {
                            window.submit(job, &f, &mut frames)?;
                        }
                    }
                    Item::Input(_) => {}
                }
            }
            if job.source.is_some()
                && (qpc_now() - self.key > ticks(2000) || job.counts.idr.swap(false, AcqRel))
            {
                stream.ask(job);
            }
            if done {
                window.finish(false, &mut frames)?
            } else {
                window.poll(false, &mut frames)?
            }
            for p in frames.drain(..) {
                self.add(p);
            }
            self.ready(&tx, done)?;
            if done {
                break;
            }
        }
        Ok(reason.unwrap_or(SAVED))
    }
}

fn report(
    job: &Job,
    s: &Status,
    clips: &[Value],
    done: bool,
    failed: bool,
    reason: &str,
) -> io::Result<()> {
    atomic(
        &job.cfg.folder().join("diagnostic.json"),
        &json!({
            "version":2,"createdAtUtc":job.cfg.created,"stopwatchFrequency":qpc_frequency(),"startedTicks":job.start,"finalized":done,
            "failed":failed,"message":reason,"stopReason":done.then_some(reason),"context":job.cfg.context,
            "scope":"Local capture timestamps. Silent compressed H.264 video. Overlapping clips count a captured frame once.",
            "encoder":if job.cfg.hwnd==0{"H264 source"}else{"Windows hardware encoder"},
            "preRollMs":300,"feedbackTailMs":500,"noFeedbackMs":4000,
            "observedFrames":s.observed,"storedFrames":s.saved,"droppedFrames":s.missed,"compressedBytes":s.bytes,
            "lostMetadata":job.counts.events.load(Relaxed),"lostPackets":job.counts.packets.load(Relaxed),"clips":clips
        }),
    )
}
fn save(job: &Job, s: &mut Status, cut: Cut) -> io::Result<Value> {
    save_with_space(job, s, cut, available(&job.cfg.root)?)
}
fn save_with_space(job: &Job, s: &mut Status, cut: Cut, free: u64) -> io::Result<Value> {
    let number = cut.shot.number;
    let name = format!("shot-{number:05}");
    let mut video = None;
    let mut count = 0;
    s.free = free;
    let need = cut.packets.iter().map(|p| p.data.len() as u64).sum::<u64>();
    if s.free <= RESERVE + need + (16 << 20) {
        return Err(io::Error::other(DISK_LIMIT));
    }
    if !cut.packets.is_empty() {
        let file = format!("{name}.mp4");
        s.bytes += video::save(job, &file, &cut.packets)?;
        video = Some(file);
    }
    let mut rows = Vec::with_capacity(cut.rows.len());
    for row in &cut.rows {
        let mut data: Value = serde_json::from_slice(&row.bytes)?;
        super::diagnostic::confirmation(&mut data, &cut.ack, row.at);
        let stored = cut.matched.contains(&row.at);
        data["imageStatus"] = json!(if stored {
            "encoded"
        } else {
            "unmatchedSourcePts"
        });
        if stored {
            count += 1;
        }
        rows.push(data);
    }
    let ctx = cut.shot.start.context;
    let clip = json!({"number":number,"pressTicks":ctx.trigger_at,"report":format!("{name}.json"),"video":video,
        "videoFrames":cut.packets.len(),"skippedFrames":cut.rows.len()-count,"endReason":cut.reason,"feedbackTicks":cut.shot.captured});
    let mut trigger = evidence::trigger(ctx);
    trigger["movementHistory"]=Value::Array(cut.shot.start.history.iter().map(|p|json!({"timestamp":p.at,
        "composedLeftX":p.x,"composedLeftY":p.y,"composedLeftTrigger":p.lt,"composedRightTrigger":p.rt})).collect());
    let mut document = json!({
        "version":2,"stopwatchFrequency":qpc_frequency(),"shot":clip,"trigger":trigger,"sessionGeneration":job.port.generation,
        "attempt":cut.shot.attempt.map(evidence::receipt),"feedback":cut.shot.feedback,
        "videoStartTicks":cut.packets.first().map(|p|p.at)
    });
    document["frames"] = Value::Array(rows);
    atomic(&job.cfg.folder().join(format!("{name}.json")), &document)?;
    // Cuts share their rows. Commit each observation exactly once and only
    // after its shot report exists, even if another overlapping cut succeeds.
    if video.is_some() {
        s.clips += 1;
    }
    for row in &cut.rows {
        if !row.counted.swap(true, AcqRel) {
            if cut.matched.contains(&row.at) {
                s.saved += 1;
            } else {
                s.missed += 1;
            }
        }
    }
    Ok(clip)
}
pub(super) fn write(job: &Job, rx: tap::Inlet, s: &mut Status) -> io::Result<&'static str> {
    let mut clips = Vec::new();
    report(job, s, &clips, false, false, "Recording shot clips.")?;
    let result = thread::scope(|scope| -> io::Result<&'static str> {
        let (tx, cuts) = mpsc::sync_channel(MAX_CUTS);
        let capture = scope.spawn(move || Ring::default().run(job, rx, tx));
        let mut failure = None;
        let mut check = 0;
        loop {
            s.observed = job.counts.frames.load(Relaxed);
            if qpc_now() - check >= qpc_frequency() / 2 {
                check = qpc_now();
                let stop = job.stop.load(Acquire);
                job.publish(
                    *s,
                    if stop { 2 } else { 1 },
                    if stop {
                        "Saving clips."
                    } else {
                        "Recording shot clips."
                    },
                );
            }
            match cuts.recv_timeout(Duration::from_millis(100)) {
                Ok(cut) if failure.is_none() => match save(job, s, cut) {
                    Ok(clip) => {
                        clips.push(clip);
                        clips.sort_by_key(|c| c["number"].as_u64());
                        if let Err(err) =
                            report(job, s, &clips, false, false, "Recording shot clips.")
                        {
                            failure = Some(err);
                            job.pause();
                        }
                    }
                    Err(err) => {
                        failure = Some(err);
                        job.pause();
                    }
                },
                Ok(_) => {}
                Err(mpsc::RecvTimeoutError::Timeout) => {}
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
            }
        }
        let reason = capture
            .join()
            .map_err(|_| io::Error::other("Clip capture interrupted"))?;
        if let Some(err) = failure {
            return Err(err);
        }
        reason
    });
    job.pause();
    s.observed = job.counts.frames.load(Relaxed);
    match result {
        Ok(reason) => {
            let reason = if clips.is_empty() {
                "No trigger presses were recorded."
            } else if s.clips == 0 {
                "Saved shot details. No complete clip video was available."
            } else {
                reason
            };
            report(job, s, &clips, true, false, reason)?;
            Ok(reason)
        }
        Err(err) => {
            let _ = report(job, s, &clips, true, true, &err.to_string());
            Err(err)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::live_v3::Context;
    fn packet(at: i64, pts: i64, epoch: u64, key: bool) -> Packet {
        Packet {
            at,
            pts: Some(pts),
            epoch,
            key,
            width: 1280,
            height: 720,
            data: Arc::<[u8]>::from([1u8; 3]),
        }
    }
    fn shot(at: i64) -> Shot {
        Shot {
            number: 1,
            start: Trigger {
                owner: 1,
                context: Context {
                    trigger_at: at,
                    ..Default::default()
                },
                history: vec![],
            },
            end: at + ticks(4000),
            attempt: None,
            feedback: None,
            captured: None,
        }
    }
    fn row(at: i64, pts: i64) -> Arc<Row> {
        Arc::new(Row {
            at,
            pts: Some(pts),
            bytes: vec![],
            counted: AtomicBool::new(false),
        })
    }
    #[test]
    fn byte_and_age_pressure_drop_orphaned_frames_until_a_keyframe() {
        // Reuse one small payload to exercise the byte ceiling without a
        // large allocation. The packet count stays below its separate cap.
        let data = Arc::<[u8]>::from(vec![0; MAX_RING / 256]);
        let mut ring = Ring::default();
        for i in 1..=257 {
            let mut p = packet(i, i, 1, i == 1 || i == 4);
            p.data = data.clone();
            ring.add(p);
        }
        assert_eq!(ring.packets.front().unwrap().at, 4);
        assert_eq!(ring.size, 254 * data.len());
        let boundary = 4 + ticks(9000);
        ring.add(packet(boundary, 258, 1, false));
        assert_eq!(ring.packets.front().unwrap().at, 4);
        ring.add(packet(boundary + 1, 259, 1, false));
        assert!(ring.packets.is_empty());
        assert_eq!((ring.size, ring.key), (0, 0));
        ring.add(packet(boundary + 2, 260, 1, false));
        ring.add(packet(boundary + 3, 261, 1, true));
        assert_eq!(ring.packets.len(), 1);
        assert_eq!(ring.key, boundary + 3);
    }
    #[test]
    fn cut_preserves_reference_frames_and_never_crosses_recovery() {
        let mut ring = Ring::default();
        for i in 1..=6 {
            ring.add(packet(
                ticks(100 * i),
                i as i64,
                if i < 5 { 1 } else { 2 },
                i == 1 || i == 5,
            ));
        }
        ring.rows
            .extend([row(ticks(210), 2), row(ticks(450), 4), row(ticks(560), 5)]);
        let cut = ring.cut(shot(ticks(230)));
        assert_eq!(cut.packets.len(), 4);
        assert!(cut.packets[0].key);
        assert_eq!(cut.packets[1].at, ticks(210));
        assert_eq!(cut.packets[3].at, ticks(450));
        assert_eq!(cut.matched.len(), 2);
    }
    #[test]
    fn duplicate_source_pts_is_not_matched_by_guessing() {
        let mut ring = Ring::default();
        ring.add(packet(ticks(100), 1, 1, true));
        ring.rows.extend([row(ticks(120), 1), row(ticks(125), 1)]);
        let cut = ring.cut(shot(ticks(150)));
        assert!(cut.packets.is_empty());
        assert!(cut.matched.is_empty());
    }

    #[test]
    fn overlapping_cuts_share_evidence_and_report_a_saturated_writer() {
        let mut ring = Ring::default();
        ring.add(packet(ticks(100), 1, 1, true));
        ring.rows.push_back(row(ticks(110), 1));
        ring.ack.insert(ticks(110), true);
        for n in 0..=MAX_CUTS {
            let mut current = shot(ticks(120 + n as i32));
            current.number = n as u32 + 1;
            ring.shots.push(current);
        }
        let (tx, rx) = mpsc::sync_channel(MAX_CUTS);
        ring.ready(&tx, false).unwrap();
        assert!(rx.try_recv().is_err());
        let error = ring.ready(&tx, true).unwrap_err();
        assert_eq!(error.to_string(), "Clip storage queue full or unavailable");
        let cuts = rx.try_iter().collect::<Vec<_>>();
        assert_eq!(cuts.len(), MAX_CUTS);
        for (i, cut) in cuts.iter().enumerate() {
            assert_eq!(cut.shot.number, i as u32 + 1);
            assert_eq!(cut.reason, "stopped");
            assert!(Arc::ptr_eq(&cut.rows[0], &ring.rows[0]));
            assert!(Arc::ptr_eq(&cut.packets[0].data, &ring.packets[0].data));
            assert_eq!(cut.packets[0].at, ticks(110));
            assert_eq!(cut.ack[&ticks(110)], true);
        }
    }

    #[test]
    #[ignore = "requires a private ACCESSRELAY_RECORDING_TEST_ROOT on M:"]
    fn interrupted_shot_does_not_count_a_row_before_an_overlapping_report_commits() {
        let test = super::super::faults::Scratch::new(CLIPS, 0);
        let job = &test.0;
        let mut ring = Ring::default();
        let at = job.start + ticks(20);
        ring.rows.push_back(Arc::new(Row {
            at,
            pts: Some(1),
            bytes: serde_json::to_vec(&json!({"captureTicks":at})).unwrap(),
            counted: AtomicBool::new(false),
        }));
        ring.ack.insert(at, false);
        let cut = |number| {
            let mut current = shot(at + ticks(number));
            current.number = number as u32;
            ring.cut(current)
        };
        let mut s = Status::default();
        let error = save_with_space(job, &mut s, cut(1), RESERVE).unwrap_err();
        assert_eq!(error.to_string(), DISK_LIMIT);
        let pending = job.cfg.folder().join("shot-00001.json.tmp");
        File::create_new(&pending).unwrap();
        assert!(save_with_space(job, &mut s, cut(1), u64::MAX).is_err());
        assert!(!ring.rows[0].counted.load(Acquire));
        assert_eq!((s.saved, s.missed, s.clips), (0, 0, 0));
        assert!(!job.cfg.folder().join("shot-00001.json").exists());
        fs::remove_file(pending).unwrap();

        // Both cuts have metadata but no corresponding source packet. No
        // encoder is opened. Count the missing picture once across reports.
        for number in [1, 2] {
            let clip = save_with_space(job, &mut s, cut(number), u64::MAX).unwrap();
            assert!(clip["video"].is_null());
            assert_eq!(clip["skippedFrames"], 1);
            assert_eq!((s.saved, s.missed, s.clips), (0, 1, 0));
            let report = test.report(clip["report"].as_str().unwrap());
            let frame = &report["frames"][0];
            assert_eq!(frame["captureTicks"], at);
            assert_eq!(frame["imageStatus"], "unmatchedSourcePts");
            assert_eq!(frame["predictionAcknowledged"], true);
            assert_eq!(frame["predictionAccepted"], false);
        }
    }
}
