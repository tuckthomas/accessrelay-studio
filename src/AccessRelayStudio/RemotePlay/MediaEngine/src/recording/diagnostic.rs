//! A busy gzip worker skips the image and retains the observation. Bound metadata
//! separately so a prolonged run with zero saved images cannot grow forever.
use super::{evidence::Evidence, tap::Item, *};
use flate2::{Compression, write::GzEncoder};
use serde_json::json;
use std::collections::HashMap;

const MAX_FRAMES: usize = 36000;
const MAX_REPORT: usize = 64 << 20;
struct Images {
    rows: Vec<(i64, Vec<u8>)>,
    ack: HashMap<i64, bool>,
    evidence: Evidence,
    size: usize,
    limit: u64,
}
pub(super) fn confirmation(row: &mut Value, ack: &HashMap<i64, bool>, at: i64) {
    if let Some(accepted) = ack.get(&at) {
        row["predictionAcknowledged"] = json!(true);
        row["predictionAccepted"] = json!(accepted);
    }
}
impl Images {
    fn report(
        &self,
        job: &Job,
        s: &Status,
        done: bool,
        failed: bool,
        reason: &str,
    ) -> io::Result<()> {
        let path = job.cfg.folder().join("diagnostic.json");
        let pending = path.with_extension("json.tmp");
        let mut f = BufWriter::new(File::create_new(&pending)?);
        let mut bytes = serde_json::to_vec(&json!({
            "version":1,"createdAtUtc":job.cfg.created,"stopwatchFrequency":qpc_frequency(),"startedTicks":job.start,"finalized":done,
            "failed":failed,"message":reason,"stopReason":done.then_some(reason),"context":job.cfg.context,
            "scope":"Native-resolution BGRA8 gzip images and diagnostic observations. Host timestamps and local handoffs only.",
            "limits":{"durationSeconds":(job.cfg.duration_ms>0).then_some(job.cfg.duration_ms as f64/1000.),"compressedBytes":self.limit,
                "sizeLimitMayExceedByOneImage":false,"pendingImages":2,"maximumFrames":MAX_FRAMES,"metadataBytes":MAX_REPORT},
            "observedFrames":s.observed,"storedFrames":s.saved,"droppedFrames":s.missed,
            "lostMetadata":job.counts.events.load(Relaxed),"compressedBytes":s.bytes
        }))?;
        bytes.pop();
        f.write_all(&bytes)?;
        f.write_all(b",\"frames\":[")?;
        for (i, (at, bytes)) in self.rows.iter().enumerate() {
            if i > 0 {
                f.write_all(b",")?
            }
            if self.ack.contains_key(at) {
                let mut row: Value = serde_json::from_slice(bytes)?;
                confirmation(&mut row, &self.ack, *at);
                serde_json::to_writer(&mut f, &row)?;
            } else {
                f.write_all(bytes)?;
            }
        }
        f.write_all(b"]}")?;
        f.flush()?;
        drop(f);
        fs::rename(pending, path)
    }
    fn store(
        &self,
        job: &Job,
        s: &mut Status,
        row: &mut Value,
        frame: &crate::vision::frame::Frame,
        space: &mut impl FnMut(&Path) -> io::Result<u64>,
    ) -> io::Result<Option<&'static str>> {
        s.free = space(&job.cfg.root)?;
        if s.free <= RESERVE + (64 << 20) + frame.pixels.len() as u64 {
            return Ok(Some(DISK_LIMIT));
        }
        let mut encoder = GzEncoder::new(Vec::new(), Compression::fast());
        encoder.write_all(&frame.pixels)?;
        let image = encoder.finish()?;
        if image.len() as u64 > self.limit.saturating_sub(s.bytes) {
            return Ok(Some(LIMIT));
        }
        let name = format!("frame-{:08}.bgra.gz", frame.meta.sequence);
        let path = job.cfg.folder().join(&name);
        let tmp = path.with_extension("gz.tmp");
        File::create_new(&tmp)?.write_all(&image)?;
        fs::rename(tmp, path)?;
        row["file"] = json!(name);
        row["compressedBytes"] = json!(image.len());
        s.saved += 1;
        s.bytes += image.len() as u64;
        Ok(None)
    }
    fn consume(
        &mut self,
        job: &Job,
        rx: tap::Inlet,
        s: &mut Status,
        mut space: impl FnMut(&Path) -> io::Result<u64>,
    ) -> io::Result<&'static str> {
        let mut reason = None;
        let mut last = job.start;
        let mut skip = None;
        let mut failure = None;
        loop {
            if reason.is_none() {
                reason = job.reason();
            }
            if reason.is_some() {
                job.pause();
            }
            let Ok(q) = rx.recv_timeout(Duration::from_millis(25)) else {
                if let Some(stop) = reason {
                    return failure.map_or(Ok(stop), Err);
                }
                continue;
            };
            match q.item {
                Item::Decision(time, accepted) => {
                    self.ack.insert(time, accepted);
                }
                Item::Frame(entry, pixels) => {
                    let now = qpc_now();
                    let m = entry.meta;
                    if s.first == 0 {
                        s.first = m.capture;
                    }
                    s.last = m.capture;
                    s.width = m.width as u32;
                    s.height = m.height as u32;
                    let mut row = self.evidence.frame(&entry, ms(now - q.at));
                    let result = if let Some(status) = skip {
                        status
                    } else if now - q.at > qpc_frequency() {
                        "writerExpired"
                    } else if let Some(f) = pixels
                        && f.pixels.len() == m.stride() * m.height
                    {
                        match self.store(job, s, &mut row, &f, &mut space) {
                            Ok(None) => "saved",
                            Ok(Some(stop)) => {
                                reason = Some(stop);
                                let status = if stop == DISK_LIMIT {
                                    "diskReserve"
                                } else {
                                    "sizeLimit"
                                };
                                skip = Some(status);
                                status
                            }
                            Err(error) => {
                                // Retain this observation and drain already queued
                                // metadata and decisions, without further image writes.
                                job.pause();
                                failure = Some(error);
                                skip = Some("writerFailed");
                                "writeFailed"
                            }
                        }
                    } else {
                        "writerQueueFull"
                    };
                    row["imageStatus"] = json!(result);
                    row["writeMs"] = json!(ms(qpc_now() - now));
                    let bytes = serde_json::to_vec(&row)?;
                    self.size += bytes.len();
                    self.rows.push((m.capture, bytes));
                    if self.rows.len() >= MAX_FRAMES || self.size >= MAX_REPORT {
                        job.pause();
                        return failure.map_or(Ok(LIMIT), Err);
                    }
                    s.observed = job.counts.frames.load(Relaxed);
                    s.missed = s.observed.saturating_sub(s.saved);
                    if now - last > qpc_frequency() / 4 {
                        job.publish(
                            *s,
                            if reason.is_some() { 2 } else { 1 },
                            if reason.is_some() {
                                "Saving diagnostic images."
                            } else {
                                "Recording diagnostic images."
                            },
                        );
                        last = now;
                    }
                }
                _ => {}
            }
        }
    }
}
pub(super) fn write(job: &Job, rx: tap::Inlet, s: &mut Status) -> io::Result<&'static str> {
    if job.cfg.mode == CLIPS {
        return super::clips::write(job, rx, s);
    }
    write_images(job, rx, s, available)
}
pub(super) fn write_images(
    job: &Job,
    rx: tap::Inlet,
    s: &mut Status,
    space: impl FnMut(&Path) -> io::Result<u64>,
) -> io::Result<&'static str> {
    let mut images = Images {
        rows: Vec::new(),
        ack: HashMap::new(),
        evidence: Default::default(),
        size: 0,
        limit: if job.cfg.bytes == 0 {
            IMAGE_LIMIT
        } else {
            job.cfg.bytes.min(IMAGE_LIMIT)
        },
    };
    images.report(job, s, false, false, "Recording diagnostics.")?;
    let result = images.consume(job, rx, s, space);
    job.pause();
    s.observed = job.counts.frames.load(Relaxed);
    s.missed = s.observed.saturating_sub(s.saved);
    match result {
        Ok(reason) => {
            images.report(job, s, true, false, reason)?;
            Ok(reason)
        }
        Err(err) => {
            let _ = images.report(job, s, true, true, &err.to_string());
            Err(err)
        }
    }
}
