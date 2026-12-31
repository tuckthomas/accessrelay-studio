use crate::{clock::FrameTiming, platform::Handle};
use std::sync::{
    Arc, Mutex,
    atomic::{AtomicBool, AtomicU64, Ordering::*},
};

/// Bounded overwrite slot. There is one consumer. Neither the decoder nor the
/// predictor waits on a busy downstream worker.
pub(crate) struct Latest<T> {
    item: Mutex<Option<T>>,
    wake: Handle,
    closed: AtomicBool,
    pub lost: AtomicU64,
}
impl<T> Latest<T> {
    pub fn new() -> Option<Arc<Self>> {
        Some(Arc::new(Self {
            item: Mutex::new(None),
            wake: Handle::event(false)?,
            closed: AtomicBool::new(false),
            lost: AtomicU64::new(0),
        }))
    }
    pub fn offer(&self, item: T) -> bool {
        if self.closed() {
            return false;
        }
        let Ok(mut slot) = self.item.try_lock() else {
            self.lost.fetch_add(1, Relaxed);
            return false;
        };
        if self.closed() {
            return false;
        }
        let old = slot.replace(item);
        drop(slot);
        if old.is_some() {
            self.lost.fetch_add(1, Relaxed);
        }
        self.wake.signal();
        true
    }
    pub fn take(&self) -> Option<T> {
        self.item.lock().ok()?.take()
    }
    pub fn wait(&self, timeout: u32) -> Option<T> {
        if self.closed() {
            return None;
        }
        if let Some(v) = self.take() {
            return Some(v);
        }
        if !self.wake.wait(timeout) || self.closed() {
            return None;
        }
        self.take()
    }
    pub fn close(&self) {
        self.closed.store(true, Release);
        self.wake.signal();
        if let Ok(mut lock) = self.item.lock() {
            *lock = None;
        }
    }
    pub fn closed(&self) -> bool {
        self.closed.load(Acquire)
    }
}

#[derive(Clone, Copy, Default)]
pub(crate) struct Metadata {
    pub epoch: u64,
    pub sequence: i64,
    pub capture: i64,
    pub compositor: Option<i64>,
    pub pts: Option<i64>,
    pub timing: FrameTiming,
    pub width: usize,
    pub height: usize,
    pub backend: u32,
}
impl Metadata {
    pub fn valid(&self) -> bool {
        self.epoch > 0
            && self.sequence > 0
            && self.capture > 0
            && self.pts.is_none_or(|p| p >= 0)
            && (1..=16384).contains(&self.width)
            && (1..=16384).contains(&self.height)
            && self.width * self.height <= 3840 * 2160
    }
    pub fn stride(&self) -> usize {
        self.width * 4
    }
}
#[derive(Default)]
pub(crate) struct Frame {
    pub readback_us: u64,
    pub gpu: Option<super::model::gpu::Surface>,
    pub meta: Metadata,
    pub pixels: Vec<u8>,
    pub mask: Vec<u32>,
}
impl Frame {
    pub fn resize(&mut self, meta: Metadata, mask: bool) -> bool {
        if !meta.valid() {
            return false;
        }
        self.pixels.resize(meta.stride() * meta.height, 0);
        self.mask.resize(
            if mask {
                meta.width.div_ceil(8) * meta.height
            } else {
                0
            },
            0,
        );
        self.meta = meta;
        true
    }
}
pub(crate) struct Pool {
    slots: Vec<Arc<Frame>>,
    next: usize,
}
impl Pool {
    pub fn new() -> Self {
        Self {
            slots: (0..6).map(|_| Arc::new(Frame::default())).collect(),
            next: 0,
        }
    }
    pub fn acquire(&mut self) -> Option<&mut Arc<Frame>> {
        for _ in 0..self.slots.len() {
            let index = self.next;
            self.next = (self.next + 1) % self.slots.len();
            if Arc::get_mut(&mut self.slots[index]).is_some() {
                return Some(&mut self.slots[index]);
            }
        }
        None
    }
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Colors {
    pub values: [f32; 11],
}
impl Colors {
    pub fn valid(&self) -> bool {
        let r = self.values;
        (0.0..=360.0).contains(&r[0])
            && (0.0..=180.).contains(&r[1])
            && r[2..7].iter().all(|x| (0.0..=256.).contains(x))
            && r[7..].iter().all(|x| (-255.0..=255.).contains(x))
            && r[9] <= r[10]
    }
    fn bits(&self, bgra: &[u8]) -> u32 {
        let [
            hue,
            tolerance,
            peak,
            chroma,
            floor,
            limit,
            red,
            rb,
            gb,
            rg_min,
            rg_max,
        ] = self.values;
        let (r, g, b) = (f32::from(bgra[2]), f32::from(bgra[1]), f32::from(bgra[0]));
        let hi = r.max(g).max(b);
        let lo = r.min(g).min(b);
        let d = hi - lo;
        let mut bits = if lo >= floor && d < limit { 2 } else { 0 };
        if r >= red && r - b >= rb && g - b >= gb && r - g >= rg_min && r - g <= rg_max {
            bits |= 4;
        }
        if hi >= peak && d >= chroma && d > 0. {
            let a = if hi == r {
                60. * (g - b) / d
            } else if hi == g {
                120. + 60. * (b - r) / d
            } else {
                240. + 60. * (r - g) / d
            };
            let dist = ((if a < 0. { a + 360. } else { a }) - hue).abs();
            let dist = dist.min(360. - dist);
            bits |= if (dist - tolerance).abs() < 0.001 {
                8
            } else {
                u32::from(dist < tolerance)
            };
        }
        bits
    }
    pub fn classify(&self, frame: &mut Frame) {
        let m = frame.meta;
        let stride = m.width.div_ceil(8);
        frame.mask.resize(stride * m.height, 0);
        for (row, words) in frame
            .pixels
            .chunks_exact(m.stride())
            .zip(frame.mask.chunks_exact_mut(stride))
        {
            for (block, word) in row.chunks(32).zip(words) {
                *word = block
                    .chunks_exact(4)
                    .enumerate()
                    .fold(0, |v, (i, p)| v | (self.bits(p) << (4 * i)));
            }
        }
    }
}
