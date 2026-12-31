//! OCR and heading edge persistence use reusable, owner-local storage.
use super::{
    Result,
    image::{Image, Normalize, Sampler},
    ort::Runner,
};
use crate::{
    engine::invalid,
    live_v3::{Line, Region, Text},
};

#[derive(Default)]
struct Components {
    visited: Vec<u8>,
    queue: Vec<u32>,
    boxes: Vec<(Region, usize)>,
}
impl Components {
    fn find(&mut self, scores: &[f32], w: usize, h: usize) -> Result<()> {
        if !(1..=1536).contains(&w) || !(1..=1536).contains(&h) || scores.len() != w * h {
            return Err(invalid("OCR detector map"));
        }
        self.visited.resize(scores.len(), 0);
        self.visited.fill(0);
        self.boxes.clear();
        for start in 0..scores.len() {
            if self.visited[start] != 0
                || !scores[start].is_finite()
                || (scores[start] as f64) < 0.3
            {
                continue;
            }
            self.queue.clear();
            self.queue.push(start as u32);
            self.visited[start] = 1;
            let (mut x0, mut x1, mut y0, mut y1) = (start % w, start % w, start / w, start / w);
            let (mut head, mut sum) = (0, 0.);
            while head < self.queue.len() {
                let at = self.queue[head] as usize;
                head += 1;
                let (x, y) = (at % w, at / w);
                sum += scores[at] as f64;
                x0 = x0.min(x);
                x1 = x1.max(x);
                y0 = y0.min(y);
                y1 = y1.max(y);
                for i in [
                    if x > 0 { at - 1 } else { at },
                    if x + 1 < w { at + 1 } else { at },
                    at.wrapping_sub(w),
                    at + w,
                ] {
                    if i < scores.len()
                        && self.visited[i] == 0
                        && scores[i].is_finite()
                        && scores[i] as f64 >= 0.3
                    {
                        self.visited[i] = 1;
                        self.queue.push(i as u32);
                    }
                }
            }
            if head < 8 || sum / (head as f64) < 0.55 || x1 - x0 < 4 || y1 - y0 < 2 {
                continue;
            }
            let margin = ((y1 - y0) as f64 * 0.55).max(2.);
            let left = (x0 as f64 - margin).max(0.) / w as f64;
            let top = (y0 as f64 - margin).max(0.) / h as f64;
            let width = ((x1 + 1) as f64 + margin).min(w as f64) / w as f64 - left;
            let height = ((y1 + 1) as f64 + margin).min(h as f64) / h as f64 - top;
            if width < height * 0.7 || height > 0.12 {
                continue;
            }
            let item = Region {
                left,
                top,
                width,
                height,
            };
            let rank = self.boxes.partition_point(|(r, _)| r.width >= width);
            if rank < 64 {
                if self.boxes.len() == 64 {
                    self.boxes.pop();
                }
                self.boxes.insert(rank, (item, start));
            }
        }
        Ok(())
    }
}
pub(crate) struct Ocr {
    pub(super) detector: Runner,
    pub(super) recognizer: Runner,
    components: Components,
    sampler: Sampler,
    characters: Vec<String>,
    text: String,
}
impl Ocr {
    pub(super) fn new(detector: Runner, mut recognizer: Runner) -> Result<Self> {
        let alphabet = recognizer.metadata(c"character")?;
        let mut characters = vec![String::new()];
        for s in alphabet.trim_end_matches(['\r', '\n']).split('\n') {
            let s = s.trim_end_matches('\r');
            if s.len() > 64 || characters.len() >= 65535 {
                return Err(invalid("OCR alphabet size"));
            }
            characters.push(s.into());
        }
        characters.push(" ".into());
        recognizer.prepare(&[1, 3, 48, 320])?;
        Ok(Self {
            detector,
            recognizer,
            components: Components::default(),
            sampler: Sampler::default(),
            characters,
            text: String::with_capacity(512),
        })
    }
    pub(super) fn read(
        &mut self,
        image: Image<'_>,
        lines: &mut Vec<Line>,
        cancel: impl Fn() -> bool,
    ) -> Result<bool> {
        lines.clear();
        if cancel() {
            return Ok(false);
        }
        let scale = (1536. / image.w.max(image.h) as f64).min(1.);
        let dimension =
            |n: usize| ((n as f64 * scale / 32.).round_ties_even() as usize * 32).clamp(32, 1536);
        let (w, h) = (dimension(image.w), dimension(image.h));
        let input = self.detector.prepare(&[1, 3, h as i64, w as i64])?;
        let norm = Normalize::Bgr(1. / 127.5, -1.);
        self.sampler
            .fill(image, Region::FULL, [w, h], [w, h], norm, input)?;
        self.detector.run()?;
        let (shape, values) = self.detector.output(0)?;
        let [1, 1, mh, mw] = shape else {
            return Err(invalid("OCR detector shape"));
        };
        self.components.find(values, *mw as usize, *mh as usize)?;
        for &(bounds, _) in &self.components.boxes {
            if cancel() {
                lines.clear();
                return Ok(false);
            }
            let rw = ((48. * bounds.width * image.w as f64 / (bounds.height * image.h as f64))
                .ceil() as usize)
                .clamp(1, 320);
            let input = self.recognizer.prepare(&[1, 3, 48, 320])?;
            input.fill(0.);
            self.sampler
                .fill(image, bounds, [rw, 48], [320, 48], norm, input)?;
            self.recognizer.run()?;
            let (dims, values) = self.recognizer.output(0)?;
            let n = self.characters.len();
            if dims.len() != 3 || dims[0] != 1 || dims[2] != n as i64 || dims[1] > 4096 {
                return Err(invalid("OCR recognition dimensions"));
            }
            self.text.clear();
            let (mut previous, mut count, mut sum) = (usize::MAX, 0, 0.);
            for p in values.chunks_exact(n) {
                let mut best = 0;
                for k in 1..n {
                    if p[k] > p[best] {
                        best = k;
                    }
                }
                if best != 0 && best != previous {
                    if self.text.len() + self.characters[best].len() > 512
                        || !(0.0..=1.).contains(&p[best])
                    {
                        count = 0;
                        break;
                    }
                    self.text.push_str(&self.characters[best]);
                    sum += p[best] as f64;
                    count += 1;
                }
                previous = best;
            }
            if count == 0 || sum / (count as f64) < 0.65 {
                continue;
            }
            let mut text = Text::default();
            text.put(self.text.trim())
                .map_err(|_| invalid("OCR text length"))?;
            lines.push(Line {
                bounds,
                confidence: sum / count as f64,
                text,
            });
        }
        Ok(true)
    }
}

#[derive(Default)]
pub(crate) struct Heading {
    region: Region,
    edges: Vec<(f64, f64, f64, f64, i32)>,
    seen: bool,
    missing: u32,
    last: i64,
}
impl Heading {
    fn contrast(src: Image<'_>, r: Region, x: f64, y: f64, dx: f64, dy: f64) -> i32 {
        let light = |x: f64, y: f64| {
            let u = (((r.left + x * r.width) * src.w as f64) as usize).min(src.w - 1);
            let v = (((r.top + y * r.height) * src.h as f64) as usize).min(src.h - 1);
            let p = &src.pixels[4 * (v * src.w + u)..];
            (p[0] as i32 + 2 * p[1] as i32 + p[2] as i32) / 4
        };
        light(x, y) - light(x + dx, y + dy)
    }
    pub fn set(&mut self, src: Image<'_>, parent: Region, b: Region) {
        self.edges.clear();
        self.seen = false;
        self.missing = 0;
        self.last = 0;
        self.region = Region {
            left: parent.left + b.left * parent.width,
            top: parent.top + b.top * parent.height,
            width: parent.width * b.width,
            height: parent.height * b.height,
        };
        if !self.region.valid() || !b.valid() {
            return;
        }
        for y in 1..12 {
            for x in 1..39 {
                let (u, v) = (x as f64 / 40., y as f64 / 13.);
                for (dx, dy) in [(1. / 40., 0.), (0., 1. / 13.)] {
                    let c = Self::contrast(src, b, u, v, dx, dy);
                    if c.abs() >= 85 {
                        self.edges.push((u, v, dx, dy, c.signum()));
                    }
                }
            }
        }
        if self.edges.len() < 24 {
            self.edges.clear();
        }
    }
    pub fn active(&self) -> bool {
        !self.edges.is_empty()
    }
    pub fn cleared(&mut self, src: Image<'_>, at: i64) -> bool {
        if at <= self.last || !self.active() {
            return false;
        }
        self.last = at;
        let present = self
            .edges
            .iter()
            .filter(|&&(u, v, dx, dy, sign)| {
                sign * Self::contrast(src, self.region, u, v, dx, dy) >= 35
            })
            .count();
        let agreement = present as f64 / self.edges.len() as f64;
        if agreement >= 0.5 {
            self.seen = true;
        }
        if agreement >= 0.18 {
            self.missing = 0;
        } else if self.seen {
            self.missing += 1;
            if self.missing >= 2 {
                self.seen = false;
                return true;
            }
        }
        false
    }
}
#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn cannot_connect_across_row_edges() {
        let mut map = vec![0.; 128 * 128];
        for y in 36..40 {
            map[128 * y..128 * y + 4].fill(0.9);
            map[128 * y + 124..128 * y + 128].fill(0.9);
        }
        let mut cc = Components::default();
        cc.find(&map, 128, 128).unwrap();
        assert!(cc.boxes.is_empty());
        for y in 40..45 {
            map[128 * y + 45..128 * y + 75].fill(0.9);
        }
        cc.find(&map, 128, 128).unwrap();
        assert_eq!(cc.boxes.len(), 1);
    }
}
