//! A request admits one view. Only a pending pixel request can pin a capture
//! buffer. The consumer formats a bounded little-endian display packet off the
//! analysis thread. It cannot mutate a frame or run provider code.
use super::{
    frame::{Frame, Metadata},
    model::Analysis,
};
use crate::{
    abi::ffi_guard,
    d3d12::{qpc_frequency, qpc_now},
    engine::{engine, invalid, state},
    live_v3::*,
};
use std::sync::{
    Arc, Mutex,
    atomic::{AtomicU32, Ordering::*},
};

const PIXELS: u32 = 1;
const OVERLAY: u32 = 2;
const DATA: u32 = 4;
const LIMIT: usize = 384 * 1024;

#[derive(Default)]
pub(crate) struct Mailbox {
    requested: AtomicU32,
    inner: Mutex<View>,
}
struct View {
    epoch: u64,
    meta: Metadata,
    frame: Option<Arc<Frame>>,
    signal: Option<Reply>,
    tracking: Option<Reply>,
    polygon: Vec<Point>,
    acquired: Vec<Person>,
    labels: Vec<Line>,
}
impl Default for View {
    fn default() -> Self {
        Self {
            epoch: 0,
            meta: Default::default(),
            frame: None,
            signal: None,
            tracking: None,
            polygon: Vec::with_capacity(MAX_POLYGON),
            acquired: Vec::with_capacity(MAX_PEOPLE),
            labels: Vec::with_capacity(MAX_LINES),
        }
    }
}
impl Mailbox {
    pub(crate) fn requested(&self) -> bool {
        self.requested.load(Acquire) != 0
    }
    pub(crate) fn offer(
        &self,
        frame: &Arc<Frame>,
        epoch: u64,
        reply: &Reply,
        tracking: Option<&Reply>,
        analysis: &Analysis,
        signal: bool,
    ) {
        let Ok(mut view) = self.inner.try_lock() else {
            return;
        };
        let request = self.requested.swap(0, AcqRel);
        if request == 0 {
            return;
        }
        view.meta = frame.meta;
        view.epoch = epoch;
        view.frame = (request & PIXELS != 0 && !frame.pixels.is_empty()).then(|| frame.clone());
        view.signal = signal.then_some(*reply);
        view.tracking = tracking.copied();
        view.polygon.clear();
        view.acquired.clear();
        view.labels.clear();
        if tracking.is_some() {
            view.polygon.extend_from_slice(&analysis.court);
            let (people, lines) = analysis.acquisition_snapshot();
            view.acquired.extend_from_slice(people);
            view.labels.extend_from_slice(lines);
        }
    }
}

struct Writer<'a> {
    bytes: &'a mut [u8],
    position: usize,
}
impl Writer<'_> {
    fn put(&mut self, bytes: &[u8]) {
        if let Some(dest) = self
            .bytes
            .get_mut(self.position..self.position + bytes.len())
        {
            dest.copy_from_slice(bytes)
        }
        self.position += bytes.len();
    }
    fn number(&mut self, n: u32) {
        self.put(&n.to_le_bytes())
    }
    fn tick(&mut self, n: i64) {
        self.put(&n.to_le_bytes())
    }
    fn scalar(&mut self, n: f64) {
        self.put(&n.to_le_bytes())
    }
    fn text<const N: usize>(&mut self, t: &Text<N>) {
        let bytes = t.read().unwrap_or_default().as_bytes();
        self.number(bytes.len() as u32);
        self.put(bytes);
    }
    fn region(&mut self, r: Region) {
        for v in [r.left, r.top, r.width, r.height] {
            self.scalar(v)
        }
    }
    fn joints(&mut self, joints: &[Joint]) {
        self.number(joints.len() as u32);
        for j in joints {
            for v in [j.x, j.y, j.confidence, j.z] {
                self.scalar(v)
            }
        }
    }
    fn people(&mut self, people: &[Person]) {
        self.number(people.len() as u32);
        for p in people {
            self.region(p.bounds);
            self.scalar(p.confidence);
            self.joints(&p.keypoints)
        }
    }
    fn guides(&mut self, guides: Option<&(i64, crate::motion_v1::GuideDrawing)>) {
        let Some((capture, draw)) = guides.filter(|(_, d)| d.count != 0 && d.valid()) else {
            self.number(0);
            return;
        };
        self.number(draw.count);
        self.tick(*capture);
        let mut first = 0;
        for path in &draw.paths[..draw.count as usize] {
            let end = usize::from(path.end);
            self.number(u32::from(path.style));
            self.number((end - first) as u32);
            for point in &draw.points[first..end] {
                self.scalar(f64::from(point.x));
                self.scalar(f64::from(point.y));
            }
            first = end;
        }
    }
    fn view(&mut self, v: &View) {
        self.number(2);
        self.tick(v.meta.epoch as i64);
        self.tick(v.meta.sequence);
        self.tick(v.meta.capture);
        self.number(v.meta.width as u32);
        self.number(v.meta.height as u32);
        self.number(v.meta.backend);
        self.number(u32::from(v.signal.is_some()));
        if let Some(r) = &v.signal {
            let e = &r.estimate;
            self.number(r.flags);
            self.region(r.region);
            for n in [
                e.progress,
                e.target,
                e.velocity,
                e.time_ms,
                e.confidence,
                e.uncertainty_ms,
                e.context_load,
                e.stroke_ms,
            ] {
                self.scalar(n)
            }
            self.tick(e.backup);
            self.number(e.samples);
            self.text(&r.message);
            self.text(&e.limit);
        }
        self.number(u32::from(v.tracking.is_some()));
        if let Some(r) = &v.tracking {
            let t = &r.tracking;
            self.number(r.flags);
            self.region(r.region);
            self.region(t.meter);
            self.region(t.body);
            self.region(t.feedback);
            self.scalar(t.confidence);
            self.scalar(t.court_confidence);
            self.text(&r.message);
            self.scalar(t.identity_confidence);
            self.tick(t.verified);
            self.text(&t.expected);
            self.text(&t.observed);
            self.text(&t.recognized);
            self.number(t.case_sensitive);
            self.joints(&t.joints[..(t.joint_count as usize).min(17)]);
            self.number(v.polygon.len() as u32);
            for p in &v.polygon {
                self.scalar(p.x);
                self.scalar(p.y)
            }
            self.people(&v.acquired);
            self.number(v.labels.len() as u32);
            for l in &v.labels {
                self.text(&l.text);
                self.scalar(l.confidence);
                self.region(l.bounds)
            }
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_engine_preview_v1(
    id: u64,
    generation: u64,
    flags: u32,
    data: *mut u8,
    capacity: usize,
    written: *mut usize,
    pixels: *mut u8,
    room: usize,
    copied: *mut usize,
) -> i32 {
    ffi_guard(|| {
        if flags & !3 != 0
            || data.is_null()
            || capacity != LIMIT
            || written.is_null()
            || !written.is_aligned()
            || copied.is_null()
            || !copied.is_aligned()
            || room > 0 && pixels.is_null()
            || room > 64 << 20
        {
            return Err(invalid("preview buffer"));
        }
        unsafe {
            written.write(0);
            copied.write(0)
        }
        let owner = engine(id)?;
        let p = owner.port();
        if generation != p.generation || !p.alive() {
            return Err(state("Preview owner expired"));
        }
        let (mail, cap, display) = owner
            .vision
            .lock()
            .map_err(|_| state("Preview unavailable"))?
            .preview()
            .ok_or_else(|| state("No active capture"))?;
        let hz = qpc_frequency();
        let now = qpc_now();
        if flags & OVERLAY != 0 {
            display.demand.store(now + hz / 4, Release)
        }
        if flags & PIXELS != 0 {
            cap.requested_until.fetch_max(now + hz / 16, AcqRel);
        }
        let mut v = mail.inner.lock().map_err(|_| state("Preview expired"))?;
        mail.requested.store(flags | DATA, Release);
        let m = v.meta;
        let frame = v.frame.take();
        if m.capture <= 0
            || m.capture > now
            || now - m.capture > hz / 2
            || m.epoch != cap.source.load(Acquire)
            || v.epoch != p.epoch.load(Acquire)
        {
            return Ok(());
        }
        let mut w = Writer {
            bytes: unsafe { std::slice::from_raw_parts_mut(data, capacity) },
            position: 0,
        };
        w.view(&v);
        v.meta = Metadata::default();
        let epoch = v.epoch;
        drop(v);
        let (poses, scene, objects, status) = display.presentation(epoch, m, hz);
        let poses = poses.as_ref();
        w.number(u32::from(poses.is_some()));
        if let Some(sample) = poses {
            w.tick(sample.token);
            w.tick(sample.at);
            w.scalar(sample.elapsed);
            w.text(&sample.provider);
            w.people(&sample.people);
            let hand = sample.hand.get();
            w.number(u32::from(hand.is_some()));
            if let Some((hand, _)) = hand {
                w.number(hand.side);
                w.region(hand.region);
                w.scalar(hand.score);
                w.scalar(hand.handedness);
                w.joints(&hand.joints);
                w.number(hand.flags);
                for x in [
                    hand.center_x,
                    hand.center_y,
                    hand.radius,
                    hand.confidence,
                    hand.palm_distance,
                    hand.tip_distance,
                ] {
                    w.scalar(x)
                }
            }
        }
        w.number(u32::from(scene.is_some()));
        if let Some(view) = scene {
            w.tick(view.poses.at);
            w.people(&view.poses.people);
            w.number(view.tracks.len() as u32);
            for t in &view.tracks {
                w.tick(t.id);
                w.number(t.role as u32);
                w.number(t.index as u32);
                w.number(t.flags);
                w.scalar(t.separation);
                w.scalar(t.closing);
            }
            w.text(&view.assessment.category);
        }
        w.number(status);
        if let Some(o) = objects {
            w.text(&o.model);
            w.tick(o.capture);
            w.tick(o.sequence);
            w.tick(o.completed);
            w.number(o.items.len() as u32);
            for item in &o.items {
                w.number(item.class_id as u32);
                w.text(&item.label);
                w.scalar(item.confidence);
                w.region(item.bounds);
            }
        }
        let revision = display.revision();
        let guides =
            display
                .guides
                .presentation(epoch, revision, m, now, hz, p.policy_owner.load(Acquire));
        w.guides(guides.as_ref());
        if w.position > capacity {
            return Err(invalid("preview packet size"));
        }
        if flags & PIXELS != 0
            && let Some(f) = frame
        {
            let length = m.stride() * m.height;
            if length <= room && f.pixels.len() >= length {
                unsafe {
                    std::ptr::copy_nonoverlapping(f.pixels.as_ptr(), pixels, length);
                    copied.write(length)
                }
            }
        }
        if !cap.running() || m.epoch != cap.source.load(Acquire) || epoch != p.epoch.load(Acquire) {
            unsafe { copied.write(0) }
            return Ok(());
        }
        unsafe { written.write(w.position) }
        Ok(())
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn guides_include_the_measured_time_and_only_used_points() {
        use crate::motion_v1::{GUIDE_ACCENT, GUIDE_FILL, GuideDrawing, GuidePath};
        let mut draw = GuideDrawing {
            count: 1,
            ..Default::default()
        };
        draw.paths[0] = GuidePath {
            end: 3,
            style: GUIDE_ACCENT | GUIDE_FILL,
        };
        draw.points[0].x = -0.5;
        let mut data = [0xa5; 80];
        let mut writer = Writer {
            bytes: &mut data,
            position: 0,
        };
        writer.guides(Some(&(777, draw)));
        assert_eq!(writer.position, 68);
        assert_eq!(&data[..4], &1u32.to_le_bytes());
        assert_eq!(&data[4..12], &777i64.to_le_bytes());
        assert_eq!(&data[12..16], &10u32.to_le_bytes());
        assert_eq!(&data[16..20], &3u32.to_le_bytes());
        assert_eq!(&data[20..28], &(-0.5f64).to_le_bytes());
        assert_eq!(data[68], 0xa5);
    }
    #[test]
    fn packed_text_does_not_export_trailing_storage() {
        let mut output = [0xa5; 16];
        let mut label = Text::<64>::default();
        label.put("X").unwrap();
        let mut w = Writer {
            bytes: &mut output,
            position: 0,
        };
        w.text(&label);
        assert_eq!(w.position, 5);
        assert_eq!(&output[..6], &[1, 0, 0, 0, b'X', 0xa5]);
    }
}
