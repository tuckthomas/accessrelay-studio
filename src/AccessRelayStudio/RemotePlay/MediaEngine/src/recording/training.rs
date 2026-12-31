//! Raw multi-region evidence only. The caller validates the add-on's layout once.
//! Labels, conversion, review and model training remain offline Studio operations.
use super::{
    evidence::{pad, region},
    tap::{Input, Item, Observation},
    *,
};
use crate::{engine::Error, live_v3::*, vision::frame::Frame};
use serde_json::json;
use std::collections::HashSet;
const MAX_TRACE: usize = 10000;

#[derive(Deserialize)]
struct Crop {
    left: f64,
    top: f64,
    width: f64,
    height: f64,
}
impl Crop {
    fn value(&self) -> Region {
        Region {
            left: self.left,
            top: self.top,
            width: self.width,
            height: self.height,
        }
    }
}
#[derive(Deserialize)]
struct Output {
    name: String,
    file: String,
    width: usize,
    height: usize,
    crop: Crop,
}
impl Output {
    fn bytes(&self) -> usize {
        self.width * self.height * 4
    }
}
#[derive(Deserialize)]
struct Layout {
    version: u32,
    width: usize,
    height: usize,
    streams: Vec<Output>,
}
fn layout(cfg: &Config) -> io::Result<Layout> {
    let l: Layout = serde_json::from_value(cfg.context["geometry"].clone())?;
    if !(1..=4).contains(&l.version)
        || !(1..=8).contains(&l.streams.len())
        || !(1..=16384).contains(&l.width)
        || !(1..=16384).contains(&l.height)
        || l.width * l.height > 3840 * 2160
        || !cfg.context["metadata"].is_object()
        || !cfg.context["metadata"]["captureEvidence"].is_object()
    {
        return Err(io::Error::other("Invalid training layout"));
    }
    let mut names = HashSet::new();
    for (i, r) in l.streams.iter().enumerate() {
        if !(1..=4096).contains(&r.width)
            || !(1..=4096).contains(&r.height)
            || !r.crop.value().valid()
            || r.name.len() > 64
            || r.name.is_empty()
            || r.file.len() > 70
            || !r.file.ends_with(".bgra")
            || !r
                .file
                .trim_end_matches(".bgra")
                .bytes()
                .all(|v| v.is_ascii_alphanumeric() || v == b'-' || v == b'_')
            || !names.insert(r.file.to_ascii_lowercase())
            || i == 0
                && (r.width != 256
                    || r.height != 256
                    || r.file != "frames.bgra"
                    || r.name != "player")
        {
            return Err(io::Error::other("Invalid training stream"));
        }
    }
    let bytes = l.streams.iter().map(Output::bytes).sum::<usize>() as u64;
    if bytes > cfg.bytes
        || bytes > 64 << 20
        || cfg.bytes
            > if l.version == 1 {
                2u64 << 30
            } else {
                4u64 << 30
            }
    {
        return Err(io::Error::other("Training stream exceeds its size limit"));
    }
    Ok(l)
}
pub(super) fn validate(c: &Config) -> Result<(), Error> {
    layout(c).map_err(|e| invalid(&e.to_string()))?;
    if available(&c.root).unwrap_or_default() < RESERVE + c.bytes + (64 << 20) {
        return Err(state(
            "Training needs space for the take and 5 GiB of free disk",
        ));
    }
    Ok(())
}
struct Stream {
    spec: Output,
    file: BufWriter<File>,
    columns: Vec<usize>,
    pixels: Vec<u8>,
    length: u64,
}
impl Stream {
    fn prepare(&mut self, frame: &Frame, crop: Region) -> io::Result<()> {
        let m = frame.meta;
        if !crop.valid() || frame.pixels.len() != m.stride() * m.height {
            return Err(io::Error::other(
                "Training requires valid BGRA pixels and a valid crop",
            ));
        }
        let (w, h) = (self.spec.width, self.spec.height);
        self.columns.resize(w, 0);
        for (x, v) in self.columns.iter_mut().enumerate() {
            *v = (((crop.left + (x as f64 + 0.5) / w as f64 * crop.width) * m.width as f64)
                as usize)
                .min(m.width - 1)
                * 4;
        }
        self.pixels.resize(self.spec.bytes(), 0);
        for (y, row) in self.pixels.chunks_exact_mut(w * 4).enumerate() {
            let pos = (((crop.top + (y as f64 + 0.5) / h as f64 * crop.height) * m.height as f64)
                as usize)
                .min(m.height - 1)
                * m.stride();
            for (px, &x) in row.chunks_exact_mut(4).zip(&self.columns) {
                px.copy_from_slice(&frame.pixels[pos + x..pos + x + 4]);
            }
        }
        Ok(())
    }
}
fn observation(o: &Observation, version: u32) -> io::Result<Value> {
    if version < 3 {
        return Ok(Value::Null);
    }
    let r = &o.result;
    let t = &r.tracking;
    if r.flags & ACQUIRED == 0 || !r.region.valid() || r.capture != o.meta.capture {
        return Err(io::Error::other(
            "Region tracking was lost. Take marked incomplete.",
        ));
    }
    let expected = t.expected.read().unwrap_or_default();
    let observed = t.observed.read().unwrap_or_default();
    if version == 4
        && (r.flags & HAS_IDENTITY == 0
            || expected.is_empty()
            || expected != observed
            || t.case_sensitive != 1
            || t.verified <= 0
            || t.verified > r.sequence
            || t.joint_count != 17
            || o.court.len() < 3)
    {
        return Err(io::Error::other(
            "Player identity, pose or scene evidence was lost. Take marked incomplete.",
        ));
    }
    let identity=(r.flags&HAS_IDENTITY!=0).then(||json!({"expectedTag":expected,"observedTag":observed,
        "caseSensitive":t.case_sensitive==1,"confidence":t.identity_confidence,"verifiedSequence":t.verified,
        "recognizedLine":t.recognized.read().unwrap_or("")}));
    let joints = t
        .joints
        .iter()
        .take(t.joint_count as usize)
        .map(|j| json!({"x":j.x,"y":j.y,"confidence":j.confidence,"z":j.z}))
        .collect::<Vec<_>>();
    let court = o
        .court
        .iter()
        .map(|p| json!({"x":p.x,"y":p.y}))
        .collect::<Vec<_>>();
    Ok(
        json!({"sequence":o.meta.sequence,"valid":true,"player":region(r.region),"meter":(r.flags&HAS_METER!=0).then(||region(t.meter)),
        "court":court,"confidence":t.confidence,"message":r.message.read().unwrap_or(""),"identity":identity,"keypoints":joints,
        "feedback":(r.flags&HAS_FEEDBACK!=0).then(||region(t.feedback)),"meterDetected":r.flags&METER_FOUND!=0,"courtConfidence":t.court_confidence,
        "acquisitionComplete":r.flags&COMPLETE!=0,"bodyBounds":(r.flags&HAS_BODY!=0).then(||region(t.body)),
        "captureBackend":if o.meta.backend==4{"Windows Graphics Capture"}else{"Remote Play"}}),
    )
}
fn paddles(mask: u8) -> String {
    if mask == 0 {
        return "none".to_string();
    }
    ["smallLeft", "smallRight", "largeLeft", "largeRight"]
        .into_iter()
        .enumerate()
        .filter_map(|(i, s)| (mask & (1 << i) != 0).then_some(s))
        .collect::<Vec<_>>()
        .join(", ")
}
fn trace(v: &Input) -> Value {
    json!({"kind":if v.deadline{"deadlineOutput"}else{"poll"},"sampleTicks":v.raw.at,"beforeSubmitTicks":v.before,
        "afterSubmitTicks":v.sent,"physical":pad(v.raw.pad),"requestedOutput":pad(v.output),"connected":v.raw.connected!=0,
        "connectionVersion":v.raw.device_epoch,"heldPaddles":paddles(v.raw.held),"pressedPaddles":paddles(v.raw.taps),
        "outputAvailable":v.live,"acceptedForLocalHandoff":v.accepted})
}
struct Take {
    streams: Vec<Stream>,
    width: usize,
    height: usize,
    version: u32,
    cost: u64,
    rows: Vec<Value>,
    trace: Vec<Input>,
    epoch: u64,
    device: u64,
    sequence: i64,
    last_pipeline: Value,
}
impl Take {
    fn report(&self, job: &Job, s: &Status, complete: bool, reason: &str) -> io::Result<()> {
        let mut doc = job.cfg.context["metadata"].clone();
        doc["sessionId"] = json!(job.cfg.id);
        doc["createdAtUtc"] = json!(job.cfg.created);
        doc["frames"] = Value::Array(self.rows.clone());
        doc["complete"] = json!(complete);
        doc["completionReason"] = json!(reason);
        doc["droppedFrames"] = json!(s.missed);
        doc["capturePipeline"]["writerQueueDrops"] = json!(s.missed);
        doc["capturePipeline"]["atLastRecordedFrame"] = self.last_pipeline.clone();
        doc["captureEvidence"]["controllerSamples"] = json!(self.trace.len());
        doc["captureEvidence"]["droppedControllerSamples"] = json!(job.counts.inputs.load(Relaxed));
        atomic(&job.cfg.folder().join("session.json"), &doc)
    }
    fn frame(&mut self, o: &Observation, f: &Frame, s: &mut Status, queued: i64) -> io::Result<()> {
        let m = f.meta;
        let start = qpc_now();
        if self.epoch != 0 && self.epoch != m.epoch
            || self.sequence >= m.sequence
            || m.width != self.width
            || m.height != self.height
            || o.context.flags & ARMED != 0
            || o.context.token != 0
            || !o.fresh
        {
            return Err(io::Error::other(
                "Training source, timing or manual ownership changed. Take marked incomplete.",
            ));
        }
        self.epoch = m.epoch;
        self.sequence = m.sequence;
        let tracking = observation(o, self.version)?;
        for stream in &mut self.streams {
            let crop = match (self.version, stream.spec.name.as_str()) {
                (3 | 4, "player") => o.result.region,
                (3 | 4, "meter") if o.result.flags & HAS_METER != 0 => o.result.tracking.meter,
                _ => stream.spec.crop.value(),
            };
            stream.prepare(f, crop)?;
        }
        let prepared = qpc_now();
        let offset = self.streams[0].length;
        let mut evidence = Vec::new();
        for (i, r) in self.streams.iter_mut().enumerate() {
            r.file.write_all(&r.pixels)?;
            if i != 0 {
                evidence.push(json!({"name":r.spec.name,"file":r.spec.file,"offsetBytes":r.length,"byteLength":r.spec.bytes()}));
            }
            r.length += r.spec.bytes() as u64;
        }
        self.rows.push(json!({"sequence":m.sequence,"captureTicks":m.capture,"file":"frames.bgra","offsetBytes":offset,"byteLength":256*256*4,
            "shotToken":o.context.token,"physicalShootHeld":o.context.held_since>0,"observedTicks":o.at,"sourceGeneration":m.epoch,
            "evidence":evidence,"compositorTicks":m.compositor,"tracking":tracking,"preparationMs":ms(prepared-start),
            "writerQueueMs":ms(start-queued),"writeMs":ms(qpc_now()-prepared)}));
        self.last_pipeline = json!({"sampleTicks":o.at,"framesPublished":m.sequence,"frameTiming":{"firstPacketTicks":m.timing.first_qpc,
            "markerArrivalTicks":m.timing.marker_qpc,"bufferExitTicks":m.timing.exit_qpc,"decoderInputTicks":m.timing.input_qpc,"decoderOutputTicks":m.timing.output_qpc}});
        s.bytes += self.cost;
        s.saved += 1;
        if s.first == 0 {
            s.first = m.capture;
        }
        s.last = m.capture;
        Ok(())
    }
    fn consume(&mut self, job: &Job, rx: tap::Inlet, s: &mut Status) -> io::Result<&'static str> {
        let mut closed = None;
        let mut check = job.start;
        loop {
            if closed.is_none() {
                closed = job.reason();
            }
            if closed.is_some() {
                job.pause();
            }
            let Ok(q) = rx.recv_timeout(Duration::from_millis(15)) else {
                if closed.is_some() {
                    break;
                }
                continue;
            };
            match q.item {
                Item::Input(input) => {
                    if self.trace.len() >= MAX_TRACE {
                        job.counts.inputs.fetch_add(1, Relaxed);
                        return Err(io::Error::other(
                            "Training exceeded the controller sample limit",
                        ));
                    }
                    if input.raw.connected == 0
                        || self.device != 0 && self.device != input.raw.device_epoch
                    {
                        return Err(io::Error::other(
                            "Physical controller changed during training",
                        ));
                    }
                    self.device = input.raw.device_epoch;
                    self.trace.push(input);
                }
                Item::Frame(entry, frame) => {
                    if s.bytes + self.cost > job.cfg.bytes {
                        closed = Some("Training reached its storage limit.");
                        s.missed += 1;
                        continue;
                    }
                    if self.rows.len() >= 2400 {
                        return Err(io::Error::other("Unexpected capture rate during training"));
                    }
                    if let Some(f) = frame
                        && qpc_now() - q.at <= qpc_frequency()
                    {
                        self.frame(&entry, &f, s, q.at)?;
                    } else {
                        s.missed += 1;
                    }
                }
                _ => {}
            }
            if qpc_now() - check >= qpc_frequency() / 4 {
                check = qpc_now();
                s.free = available(&job.cfg.root)?;
                if s.free <= RESERVE + self.cost + (64 << 20) {
                    return Err(io::Error::other(DISK_LIMIT));
                }
                s.observed = job.counts.frames.load(Relaxed);
                job.publish(*s, 1, "Recording a manual training take.");
            }
        }
        if self.rows.is_empty()
            || self.trace.is_empty()
            || closed == Some(ENDED)
            || job.counts.inputs.load(Relaxed) > 0
            || job.counts.events.load(Relaxed) > 0
        {
            return Err(io::Error::other(
                "Training data or controller samples are missing. Take marked incomplete.",
            ));
        }
        Ok("Take saved. Review and label the evidence before training.")
    }
}
pub(super) fn write(job: &Job, rx: tap::Inlet, s: &mut Status) -> io::Result<&'static str> {
    let l = layout(&job.cfg)?;
    s.width = l.width as u32;
    s.height = l.height as u32;
    let folder = job.cfg.folder();
    let mut take = Take {
        streams: vec![],
        version: l.version,
        width: l.width,
        height: l.height,
        rows: vec![],
        trace: Vec::with_capacity(MAX_TRACE),
        epoch: 0,
        device: 0,
        sequence: 0,
        cost: 0,
        last_pipeline: Value::Null,
    };
    take.report(job, s, false, "Recording training evidence.")?;
    atomic(
        &folder.join("labels.example.json"),
        &json!({"schemaVersion":1,"sessionId":job.cfg.id,"labelTimeBasis":"captured-target-game-phase",
        "split":"train","shots":[],"instructions":"Copy to labels.json and add only reviewed practice attempts."}),
    )?;
    for spec in l.streams {
        let file = BufWriter::with_capacity(1 << 20, File::create_new(folder.join(&spec.file))?);
        take.cost += spec.bytes() as u64;
        take.streams.push(Stream {
            spec,
            file,
            columns: vec![],
            pixels: vec![],
            length: 0,
        });
    }
    let mut result = take.consume(job, rx, s);
    job.pause();
    for stream in &mut take.streams {
        if let Err(e) = stream.file.flush() {
            result = Err(e);
        }
    }
    s.observed = job.counts.frames.load(Relaxed);
    s.missed = s.observed.saturating_sub(s.saved);
    let samples = take.trace.iter().map(trace).collect::<Vec<_>>();
    atomic(
        &folder.join("controller-trace.json"),
        &json!({"schemaVersion":1,"stopwatchFrequency":qpc_frequency(),
        "timingScope":"PC physical observations and local output submissions. Console receipt is unobserved.",
        "samples":samples,"droppedSamples":job.counts.inputs.load(Relaxed),"capacity":MAX_TRACE}),
    )?;
    match result {
        Ok(reason) => {
            take.report(job, s, true, reason)?;
            Ok(reason)
        }
        Err(e) => {
            take.report(job, s, false, &e.to_string())?;
            Err(e)
        }
    }
}
