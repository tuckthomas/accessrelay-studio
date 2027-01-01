//! Match every encoded access unit to its input. Neither codec clock nor
//! the encoder's nominal frame rate is a recording timestamp.
use super::{
    gst::{NS, Pipe},
    *,
};
use crate::{
    sps::{find_annex_b_nalus, parse_sps},
    video::Picture,
    vision::frame::{Frame, Metadata},
};
use std::collections::VecDeque;
#[derive(Clone)]
pub(super) struct Packet {
    pub at: i64,
    pub pts: Option<i64>,
    pub width: u32,
    pub height: u32,
    pub key: bool,
    pub epoch: u64,
    pub data: Arc<[u8]>,
}
#[derive(Default)]
pub(super) struct Stream {
    source: u64,
    serial: u64,
    epoch: u64,
    valid: bool,
    sps: Vec<u8>,
    pps: Vec<u8>,
    width: u32,
    height: u32,
    requested: i64,
}
impl Stream {
    pub fn gap(&mut self) {
        self.valid = false;
    }
    pub fn ask(&mut self, job: &Job) {
        let now = qpc_now();
        if self.requested == 0 || now - self.requested >= qpc_frequency() * 2 {
            job.idr();
            self.requested = now;
        }
    }
    pub fn packet(&mut self, p: &Picture, serial: u64) -> Option<Packet> {
        if self.serial.wrapping_add(1) != serial || p.au.discontinuity {
            self.gap();
        }
        self.serial = serial;
        self.accept(
            p.timing.epoch,
            p.timing.exit_qpc,
            Some(p.timing.pts_ns),
            &p.au.annex_b,
        )
    }
    fn accept(&mut self, source: u64, at: i64, pts: Option<i64>, data: &[u8]) -> Option<Packet> {
        if source != self.source {
            self.source = source;
            self.valid = false;
            self.sps.clear();
            self.pps.clear();
        }
        let mut key = false;
        let mut payload = false;
        let mut headers = false;
        let mut parameter = false;
        for (_, start, end) in find_annex_b_nalus(data) {
            let n = &data[start..end];
            match n[0] & 31 {
                7 => {
                    headers = true;
                    if n != self.sps {
                        self.valid = false;
                        if n.len() > 65536 {
                            return None;
                        }
                        let (s, _) = parse_sps(n)?;
                        self.width = s.width;
                        self.height = s.height;
                        self.sps = n.to_vec();
                        self.pps.clear();
                    }
                }
                8 => {
                    parameter = true;
                    if n != self.pps {
                        self.valid = false;
                        if n.len() > 65536 {
                            return None;
                        }
                        self.pps = n.to_vec();
                    }
                }
                5 => {
                    key = true;
                    payload = true;
                }
                1..=4 => payload = true,
                _ => {}
            }
        }
        if !payload || self.sps.is_empty() || self.pps.is_empty() || at <= 0 {
            return None;
        }
        if !self.valid {
            if !key {
                return None;
            }
            self.valid = true;
            self.epoch += 1;
        }
        let data = if key && (!headers || !parameter) {
            let mut bytes = Vec::with_capacity(data.len() + self.sps.len() + self.pps.len() + 8);
            for nal in [&self.sps, &self.pps] {
                bytes.extend_from_slice(&[0, 0, 0, 1]);
                bytes.extend_from_slice(nal);
            }
            bytes.extend_from_slice(data);
            Arc::from(bytes)
        } else {
            Arc::from(data)
        };
        Some(Packet {
            at,
            pts,
            width: self.width,
            height: self.height,
            key,
            epoch: self.epoch,
            data,
        })
    }
}
#[derive(Default)]
pub(super) struct Window {
    codec: Option<Pipe>,
    alternative: bool,
    identity: (u64, usize, usize, bool),
    pending: VecDeque<Metadata>,
    sent: u64,
    first: i64,
    received: u64,
    stream: Stream,
}
impl Window {
    pub(super) fn encoding(&self) -> &'static str {
        if self.alternative {
            "mfh264enc"
        } else {
            "nvd3d11h264enc"
        }
    }
    fn open(&mut self, job: &Job, frame: &Frame) -> io::Result<()> {
        let m = frame.meta;
        if self.identity != (m.epoch, m.width, m.height, frame.gpu.is_some()) {
            self.codec.take();
            self.pending.clear();
            self.identity = (m.epoch, m.width, m.height, frame.gpu.is_some());
            self.alternative = false;
            self.sent = 0;
            self.received = 0;
            self.first = m.capture;
            self.stream.gap();
        }
        if self.codec.is_none() {
            self.codec = Some(Pipe::encoder(
                &job.cfg.gst,
                frame,
                job.cfg.mode == CLIPS,
                self.alternative,
            )?);
        }
        Ok(())
    }
    fn drain(&mut self, game: bool, wait: u64, out: &mut Vec<Packet>) -> io::Result<()> {
        let Some(p) = &self.codec else { return Ok(()) };
        while !self.pending.is_empty() {
            let Some(bytes) = p.read(wait)? else { break };
            let m = self.pending.pop_front().unwrap();
            let at = if game {
                m.compositor.unwrap_or(m.capture)
            } else {
                m.capture
            };
            let packet = self
                .stream
                .accept(m.epoch, at, m.pts, &bytes)
                .ok_or_else(|| {
                    io::Error::other("The window encoder returned an incomplete H.264 picture")
                })?;
            self.received += 1;
            out.push(packet);
        }
        Ok(())
    }
    pub fn submit(&mut self, job: &Job, f: &Arc<Frame>, out: &mut Vec<Packet>) -> io::Result<()> {
        loop {
            let result = (|| -> io::Result<()> {
                self.open(job, f)?;
                self.drain(job.cfg.mode == GAME, 0, out)?;
                let codec = self.codec.as_ref().unwrap();
                if self.pending.len() >= 4 || !codec.available()? {
                    self.drain(job.cfg.mode == GAME, 100_000_000, out)?;
                    if self.pending.len() >= 4 {
                        return Err(io::Error::other("Window encoder stalled"));
                    }
                }
                self.codec.as_ref().unwrap().texture(f, self.sent * NS)?;
                self.sent += 1;
                self.pending.push_back(f.meta);
                self.drain(job.cfg.mode == GAME, 0, out)
            })();
            if result.is_ok() || self.alternative || self.received != 0 {
                return result;
            }
            self.alternative = true;
            self.codec.take();
            self.pending.clear();
            self.stream.gap();
            self.sent = 0;
        }
    }
    pub fn poll(&mut self, game: bool, out: &mut Vec<Packet>) -> io::Result<()> {
        self.drain(game, 0, out)?;
        if self
            .pending
            .front()
            .is_some_and(|m| qpc_now() - m.capture > qpc_frequency() * 4)
        {
            return Err(io::Error::other("Window encoder returned no picture"));
        }
        Ok(())
    }
    pub fn finish(&mut self, game: bool, out: &mut Vec<Packet>) -> io::Result<()> {
        if let Some(p) = &self.codec {
            p.end()?;
        }
        self.drain(game, 500_000_000, out)?;
        if !self.pending.is_empty() {
            return Err(io::Error::other(
                "Window recording ended with pending frames",
            ));
        }
        Ok(())
    }
}
pub(super) fn save(job: &Job, name: &str, frames: &[Packet]) -> io::Result<u64> {
    let path = job.cfg.folder().join(name);
    let pending = path.with_extension("mp4.tmp");
    let pipe = Pipe::mux(&job.cfg.gst, &pending)?;
    let mut prior = 0;
    for (i, frame) in frames.iter().enumerate() {
        let pts = ns(frame.at - frames[0].at).max(if i == 0 { 0 } else { prior + 11112 });
        let duration = frames
            .get(i + 1)
            .map_or(NS, |n| ns(n.at - frame.at).max(11112));
        let wait = Instant::now();
        while !pipe.available()? {
            if wait.elapsed() > Duration::from_secs(2) {
                return Err(io::Error::other("Clip storage stalled"));
            }
            thread::sleep(Duration::from_millis(5));
        }
        pipe.write(&frame.data, pts, duration)?;
        prior = pts;
    }
    pipe.complete()?;
    drop(pipe);
    fs::rename(&pending, &path)?;
    Ok(fs::metadata(path)?.len())
}

#[cfg(test)]
mod faults {
    use super::*;

    #[test]
    fn stalled_encoder_cannot_silently_finish_pending_frames() {
        let mut window = Window::default();
        // Model a codec which accepted a frame but never returned a picture.
        // No codec or clock delay is needed to exercise both writer checks.
        window.pending.push_back(Metadata {
            capture: qpc_now() - 5 * qpc_frequency(),
            ..Default::default()
        });
        let mut output = Vec::new();
        let error = window.poll(true, &mut output).unwrap_err();
        assert_eq!(error.to_string(), "Window encoder returned no picture");
        let error = window.finish(true, &mut output).unwrap_err();
        assert_eq!(
            error.to_string(),
            "Window recording ended with pending frames"
        );
        assert!(output.is_empty());
    }
}
