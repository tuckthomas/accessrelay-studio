//! Live video is independent of the vision session. Produce the same v1
//! manifest and CSV columns as GameRecorder, including a new file on recovery.
use super::{
    gst::{NS, Pipe},
    tap::{Input, Item},
    video::{Packet, Stream, Window},
    *,
};
use serde_json::json;
#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct Segment {
    file: String,
    start_ms: f64,
    start_ticks: i64,
    width: u32,
    height: u32,
    frames: u64,
    complete: bool,
}
struct Writer<'a> {
    job: &'a Job,
    status: &'a mut Status,
    segments: Vec<Segment>,
    frames: BufWriter<File>,
    input: BufWriter<File>,
    last: Option<Input>,
    held: Option<Input>,
    pipe: Option<Pipe>,
    pts: u64,
    epoch: u64,
    failures: u32,
}
impl Writer<'_> {
    fn manifest(&self, finished: bool, failed: bool, message: &str) -> io::Result<()> {
        let s = &self.status;
        let c = &self.job.cfg;
        atomic(
            &c.folder().join("recording.json"),
            &json!({
                "version":1,"id":c.id,"startedUtc":c.created,"finished":finished,"failed":failed,"message":message,
                "source":c.title,"encoding":c.encoding,"pluginId":c.plugin,"context":c.context,
                "stopwatchFrequency":qpc_frequency(),"startTicks":(s.first!=0).then_some(s.first),
                "durationMs":ms(s.last-s.first),"frames":s.saved,"missedFrames":s.missed,
                "missedInputs":self.job.counts.inputs.load(Relaxed),"segments":self.segments
            }),
        )
    }
    fn close(&mut self, complete: bool) -> io::Result<()> {
        if let Some(pipe) = self.pipe.take()
            && complete
        {
            pipe.complete()?;
            self.segments.last_mut().unwrap().complete = true;
        }
        Ok(())
    }
    fn input(&mut self, entry: Input) -> io::Result<()> {
        if self.status.saved == 0 {
            self.held = Some(entry);
            return Ok(());
        }
        let r = entry.raw;
        let paddles = r.held | r.taps;
        if let Some(last) = self.last
            && last.raw.pad == r.pad
            && last.raw.connected == r.connected
            && (last.raw.held | last.raw.taps) == paddles
            && last.output == entry.output
            && last.accepted == entry.accepted
        {
            return Ok(());
        }
        // A deadline has its own submission time. The physical sample keeps its original time.
        let at = if entry.deadline { entry.sent } else { r.at };
        let (p, o) = (r.pad, entry.output);
        writeln!(
            self.input,
            "{:.3},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{},{}",
            ms(at - self.status.first),
            at,
            entry.sent,
            u8::from(r.connected != 0),
            u8::from(entry.accepted),
            p.buttons,
            p.lt,
            p.rt,
            p.lx,
            p.ly,
            p.rx,
            p.ry,
            paddles,
            o.buttons,
            o.lt,
            o.rt,
            o.lx,
            o.ly,
            o.rx,
            o.ry
        )?;
        self.last = Some(entry);
        Ok(())
    }
    fn picture(&mut self, p: &Packet) -> io::Result<()> {
        if p.epoch != self.epoch || self.pipe.is_none() {
            if !p.key {
                self.status.missed += 1;
                return Ok(());
            }
            self.close(true)?;
            if self.segments.len() >= 4096 {
                return Err(io::Error::other("Too many recording discontinuities"));
            }
            let file = if self.segments.is_empty() {
                "game.mp4".to_owned()
            } else {
                format!("game-{}.mp4", self.segments.len() + 1)
            };
            self.pipe = Some(Pipe::mux(
                &self.job.cfg.gst,
                &self.job.cfg.folder().join(&file),
            )?);
            self.epoch = p.epoch;
            if self.status.saved == 0 {
                self.status.first = p.at;
                self.status.last = p.at;
            }
            self.status.width = p.width;
            self.status.height = p.height;
            self.pts = 0;
            self.segments.push(Segment {
                file,
                start_ms: ms(p.at - self.status.first),
                start_ticks: p.at,
                width: p.width,
                height: p.height,
                frames: 0,
                complete: false,
            });
            self.manifest(false, false, "Recording.")?;
        }
        let seg = self.segments.last_mut().unwrap();
        let pts =
            ns(p.at - seg.start_ticks).max(if seg.frames == 0 { 0 } else { self.pts + 11112 });
        let pipe = self.pipe.as_ref().unwrap();
        if !pipe.available()? {
            return Err(io::Error::other("The recording drive is falling behind"));
        }
        pipe.write(&p.data, pts, NS)?;
        self.pts = pts;
        let s = &mut self.status;
        writeln!(
            self.frames,
            "{},{:.3},{},{},{},{},{}",
            s.saved,
            ms(p.at - s.first),
            p.at,
            p.pts.unwrap_or(-1),
            p.data.len(),
            u8::from(p.key),
            seg.file
        )?;
        s.last = p.at;
        s.bytes += p.data.len() as u64;
        s.saved += 1;
        seg.frames += 1;
        if let Some(first) = self.held.take() {
            self.input(first)?;
        }
        Ok(())
    }
    fn consume(&mut self, job: &Job, rx: tap::Inlet) -> io::Result<&'static str> {
        let hz = qpc_frequency();
        let mut stream = Stream::default();
        let mut window = Window::default();
        let mut pictures = Vec::with_capacity(8);
        let mut check = job.start;
        let mut saved = job.start;
        let mut shown = 0;
        let mut next = 0;
        let mut last_status = 0;
        let mut closing = None;
        let mut missed = 0;
        self.manifest(false, false, "Waiting for a complete picture.")?;
        loop {
            let now = qpc_now();
            if closing.is_none() {
                closing = job.reason();
            }
            if closing.is_some() {
                job.pause();
            }
            if closing.is_none()
                && let Some(cap) = &job.capture
            {
                if let Some(f) = cap.frames.take() {
                    let at = f.meta.compositor.unwrap_or(f.meta.capture);
                    if at > shown && at >= next - hz / 500 {
                        shown = at;
                        next = (next + hz / 60).max(at - 2 * hz / 60);
                        if next < job.start {
                            next = at + hz / 60;
                        }
                        self.status.observed += 1;
                        window.submit(job, &f, &mut pictures)?;
                    }
                }
                window.poll(true, &mut pictures)?;
            }
            let value = rx
                .recv_timeout(Duration::from_millis(if closing.is_some() { 0 } else { 5 }))
                .ok();
            let done = closing.is_some() && value.is_none();
            if let Some(q) = value {
                match q.item {
                    Item::Input(v) => self.input(v)?,
                    Item::Packet(p, serial) => {
                        self.status.observed += 1;
                        if now - q.at > 2 * hz || closing == Some(DISK_LIMIT) {
                            stream.gap();
                            self.status.missed += 1;
                            stream.ask(job);
                        } else if let Some(packet) = stream.packet(&p, serial) {
                            pictures.push(packet);
                        } else {
                            self.status.missed += 1;
                            stream.ask(job);
                        }
                    }
                    _ => {}
                }
            }
            if job.counts.idr.swap(false, AcqRel) {
                stream.ask(job);
            }
            if done {
                window.finish(true, &mut pictures)?;
            }
            for packet in pictures.drain(..) {
                if let Err(e) = self.picture(&packet) {
                    self.status.missed += 1;
                    self.failures += 1;
                    self.close(false)?;
                    if self.failures >= 5 || job.capture.is_some() {
                        return Err(e);
                    }
                    stream.gap();
                    stream.ask(job);
                }
            }
            if now - last_status >= hz / 4 || done {
                let loss = job.counts.packets.load(Relaxed)
                    + job
                        .capture
                        .as_ref()
                        .map_or(0, |c| c.dropped.load(Relaxed) + c.frames.lost.load(Relaxed));
                self.status.missed += loss.saturating_sub(missed);
                missed = loss;
                last_status = now;
                job.publish(
                    *self.status,
                    if closing.is_some() { 2 } else { 1 },
                    if closing.is_some() {
                        "Saving recording."
                    } else if self.pipe.is_none() {
                        "Waiting for a complete picture."
                    } else {
                        "Recording."
                    },
                );
            }
            if done {
                break;
            }
            if now - check >= hz {
                self.frames.flush()?;
                self.input.flush()?;
                check = now;
                self.status.free = available(&job.cfg.root)?;
                if self.status.free <= RESERVE + (32 << 20) {
                    closing = Some(DISK_LIMIT);
                }
                if now - saved >= 30 * hz {
                    self.manifest(false, false, "Recording.")?;
                    saved = now;
                }
                if self.status.saved == 0 && now - job.start > 10 * hz {
                    return Err(io::Error::other("No complete video frame arrived"));
                }
            }
        }
        if self.status.saved == 0 {
            return Err(io::Error::other("No complete picture was recorded"));
        }
        Ok(closing.unwrap_or(SAVED))
    }
}
pub(super) fn write(job: &Job, rx: tap::Inlet, s: &mut Status) -> io::Result<&'static str> {
    let folder = job.cfg.folder();
    let mut frames = BufWriter::new(File::create_new(folder.join("frames.csv"))?);
    let mut input = BufWriter::new(File::create_new(folder.join("controller.csv"))?);
    writeln!(
        frames,
        "frame,video_ms,pc_ticks,source_pts_ns,bytes,keyframe,file"
    )?;
    writeln!(
        input,
        "video_ms,pc_ticks,sent_ticks,connected,sent,buttons,left_trigger,right_trigger,left_x,left_y,right_x,right_y,paddles,sent_buttons,sent_left_trigger,sent_right_trigger,sent_left_x,sent_left_y,sent_right_x,sent_right_y"
    )?;
    let mut writer = Writer {
        job,
        status: s,
        segments: vec![],
        frames,
        input,
        last: None,
        held: None,
        pipe: None,
        pts: 0,
        epoch: 0,
        failures: 0,
    };
    let thread = if let Some(c) = &job.capture {
        Some(
            c.spawn(Target::Window {
                hwnd: job.cfg.hwnd,
                pid: job.cfg.pid,
            })
            .map_err(|(_, e)| io::Error::other(e))?,
        )
    } else {
        None
    };
    let result = writer.consume(job, rx);
    job.pause();
    if let Some(c) = &job.capture {
        c.end();
    }
    if let Some(thread) = thread {
        let _ = thread.join();
    }
    let close = writer
        .close(true)
        .and_then(|_| writer.frames.flush())
        .and_then(|_| writer.input.flush());
    match result.and_then(|msg| close.map(|_| msg)) {
        Ok(reason) => {
            writer.manifest(true, false, reason)?;
            Ok(reason)
        }
        Err(e) => {
            let _ = writer.manifest(true, true, &e.to_string());
            Err(e)
        }
    }
}
