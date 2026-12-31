//! Locate lit, unmuted loudspeaker glyphs first. Each candidate name receives
//! an independent OCR request and two of three votes before it can label audio.
use super::{Options, ticks};
use crate::vision::frame::Frame;
use std::collections::VecDeque;

pub(super) struct Row {
    pub left: usize,
    pub top: usize,
    pub width: usize,
    pub height: usize,
}

fn lit(crop: &Frame, x: usize, y: usize) -> bool {
    let i = (y * crop.meta.width + x) * 4;
    let b = i16::from(crop.pixels[i]);
    let g = i16::from(crop.pixels[i + 1]);
    let r = i16::from(crop.pixels[i + 2]);
    (r.min(g).min(b) >= 196 && r.max(g).max(b) >= 210) || (g >= 172 && g - r >= 42 && g >= b - 45)
}

fn slash(crop: &Frame, x: usize, top: usize, h: usize) -> bool {
    let mut count = 0;
    for y in 0..h {
        let mid = x + h / 2 - y;
        for col in mid.saturating_sub(h / 6)..=(mid + h / 6).min(crop.meta.width - 1) {
            let i = ((top + y) * crop.meta.width + col) * 4;
            let p = &crop.pixels[i..i + 3];
            if p[2] > 160 && p[2].saturating_sub(p[0].max(p[1])) > 80 {
                count += 1;
                break;
            }
        }
    }
    count * 5 >= h * 3
}

pub(super) fn rows(crop: &Frame, busy: impl Fn() -> bool) -> Vec<Row> {
    let mut rows = Vec::<Row>::new();
    let w = crop.meta.width;
    let height = crop.meta.height;
    if busy() || w < 16 || height < 8 || crop.pixels.len() != w * height * 4 {
        return rows;
    }
    for x in 4..(w * 62).div_ceil(100) {
        if rows.len() >= 6 {
            break;
        }
        if x % 32 == 0 && busy() {
            return Vec::new();
        }
        let mut y = 0;
        while y < height && rows.len() < 6 {
            if !lit(crop, x, y) {
                y += 1;
                continue;
            }
            let start = y;
            while y < height && lit(crop, x, y) {
                y += 1;
            }
            let h = y - start;
            if !(8..=88).contains(&h) || x * 2 < h || x + 2 * h >= w {
                continue;
            }
            let center = start + h / 2;
            if rows
                .iter()
                .any(|r| center >= r.top && center < r.top + r.height)
            {
                continue;
            }
            let at = |dx: f64, dy: f64| {
                let col = x as isize + (dx * h as f64).round_ties_even() as isize;
                let line = start + (dy * (h - 1) as f64).round_ties_even() as usize;
                col >= 0 && (col as usize) < w && line < height && lit(crop, col as usize, line)
            };
            if at(0.08, 0.5)
                || !at(-0.20, 0.5)
                || !at(-0.36, 0.5)
                || at(-0.36, 0.1)
                || at(-0.36, 0.9)
                || !at(-0.12, 0.5)
                || !at(-0.09, 0.25)
                || !at(-0.09, 0.75)
            {
                continue;
            }
            let mut wave = 0;
            for dx in 2.max(h * 12 / 100)..=h * 70 / 100 {
                let d = dx as f64 / h as f64;
                if !at(d, 0.5) || at(d, 0.12) || at(d, 0.88) {
                    continue;
                }
                let (mut upper, mut lower) = (false, false);
                for r in 1..=1.max(h * 16 / 100) {
                    let offset = (dx as f64 - r as f64) / h as f64;
                    upper |= at(offset, 0.30);
                    lower |= at(offset, 0.70);
                }
                if !upper || !lower {
                    continue;
                }
                // A mute X has a second pair of illuminated corners.
                let crossed = (1.max(h / 10)..=h * 30 / 100).any(|r| {
                    let d = (dx + r) as f64 / h as f64;
                    at(d, 0.30) && at(d, 0.70)
                });
                if !crossed {
                    wave = dx;
                }
            }
            if wave == 0 || slash(crop, x, start, h) {
                continue;
            }
            let left = x + wave + 2.max(h / 8);
            let top = start.saturating_sub(h / 4);
            let bottom = height.min(y + h / 4);
            rows.push(Row {
                left,
                top,
                width: (w - left).min(h * 17),
                height: bottom - top,
            });
        }
    }
    rows.sort_by_key(|r| r.top);
    rows
}

pub(super) fn label(crop: &Frame, row: &Row, output: &mut Vec<u8>) -> (i32, i32) {
    let scale = if row.height < 32 { 2 } else { 1 };
    let width = scale * row.width;
    let height = scale * row.height;
    output.resize(width * height * 4, 0);
    for (y, line) in output.chunks_exact_mut(width * 4).enumerate() {
        let from = ((row.top + y / scale) * crop.meta.width + row.left) * 4;
        for (x, pixel) in line.chunks_exact_mut(4).enumerate() {
            let i = from + x / scale * 4;
            let p = &crop.pixels[i..i + 3];
            let luminance = (i16::from(p[0]) + 2 * i16::from(p[1]) + i16::from(p[2])) / 4;
            let ink = ((205 - luminance) * 3).clamp(0, 255) as u8;
            pixel.copy_from_slice(&[ink, ink, ink, 255]);
        }
    }
    (width as i32, height as i32)
}

fn clean(raw: &str) -> Option<String> {
    if raw.encode_utf16().count() > 64 || raw.chars().any(char::is_control) {
        return None;
    }
    let clean = raw
        .split(' ')
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join(" ");
    (clean.encode_utf16().count() <= 32
        && clean.chars().any(char::is_alphanumeric)
        && clean
            .chars()
            .all(|c| c.is_alphanumeric() || matches!(c, ' ' | '_' | '-' | '#' | '.' | '\'')))
    .then_some(clean)
}

fn fold(name: &str) -> Vec<char> {
    name.chars()
        .filter(|&c| c != ' ')
        .flat_map(char::to_uppercase)
        .map(|c| match c {
            '0' => 'O',
            '1' | 'L' => 'I',
            '5' => 'S',
            x => x,
        })
        .collect()
}

// Only zero and one edit are eligible. Avoid a quadratic temporary matrix
// while preserving the ambiguity rule for equally close roster candidates.
fn distance(a: &[char], b: &[char]) -> usize {
    if a.len() == b.len() {
        return a.iter().zip(b).filter(|(x, y)| x != y).take(2).count();
    }
    if a.len().abs_diff(b.len()) > 1 {
        return 2;
    }
    let (small, big) = if a.len() < b.len() { (a, b) } else { (b, a) };
    let same = small.iter().zip(big).take_while(|(a, b)| a == b).count();
    if small[same..] == big[same + 1..] {
        1
    } else {
        2
    }
}

fn nearest<'a>(name: &str, candidates: impl Iterator<Item = &'a String>) -> Option<String> {
    let key = fold(name);
    let mut best = usize::from(key.len() >= 6);
    let mut selected: Option<&String> = None;
    let mut tie = false;
    for candidate in candidates {
        if candidate.eq_ignore_ascii_case(name) {
            return Some(candidate.clone());
        }
        if selected.is_some_and(|s| s.eq_ignore_ascii_case(candidate)) {
            continue;
        }
        let d = distance(&key, &fold(candidate));
        if d > best {
            continue;
        }
        if d == best && selected.is_some() {
            tie = true;
            continue;
        }
        best = d;
        selected = Some(candidate);
        tie = false;
    }
    if tie { None } else { selected.cloned() }
}

struct Observation {
    at: i64,
    names: Vec<String>,
}
#[derive(Default)]
pub(super) struct Timeline {
    observations: VecDeque<Observation>,
    votes: VecDeque<Vec<String>>,
    last: i64,
}

fn unique(names: &mut Vec<String>, candidate: &str) {
    if !names.iter().any(|n| n.eq_ignore_ascii_case(candidate)) {
        names.push(candidate.into());
    }
}

impl Timeline {
    pub fn observe(&mut self, at: i64, raw: &[String], roster: &[String]) {
        if at <= self.last {
            return;
        }
        if self.last != 0 && at - self.last > ticks(850) {
            self.votes.clear();
        }
        self.last = at;
        while self.observations.len() >= 48
            || self
                .observations
                .front()
                .is_some_and(|o| at - o.at > ticks(10_000))
        {
            self.observations.pop_front();
        }
        let known = roster
            .iter()
            .take(64)
            .filter_map(|n| clean(n))
            .collect::<Vec<_>>();
        let mut names = Vec::new();
        for name in raw.iter().take(6).filter_map(|n| clean(n)) {
            let prior = self
                .votes
                .iter()
                .flatten()
                .chain(self.observations.iter().flat_map(|o| o.names.iter()))
                .filter(|n| !names.contains(*n));
            let canonical = nearest(&name, known.iter())
                .or_else(|| nearest(&name, prior))
                .unwrap_or(name);
            unique(&mut names, &canonical);
        }
        if self.votes.len() >= 3 {
            self.votes.pop_front();
        }
        self.votes.push_back(names);
        let mut active = Vec::new();
        for candidate in self.votes.iter().flatten() {
            if self
                .votes
                .iter()
                .filter(|row| row.iter().any(|n| n.eq_ignore_ascii_case(candidate)))
                .count()
                >= 2
            {
                unique(&mut active, candidate);
            }
        }
        // Date a newly confirmed callout from its first vote.
        if let Some(previous) = self.votes.iter().rev().nth(1)
            && let Some(before) = self.observations.back_mut()
        {
            for name in &active {
                if previous.iter().any(|n| n.eq_ignore_ascii_case(name)) {
                    unique(&mut before.names, name);
                }
            }
        }
        self.observations
            .push_back(Observation { at, names: active });
    }

    pub fn names(&self, first: i64, end: i64, s: Options) -> Vec<String> {
        if end < first {
            return Vec::new();
        }
        let hits = |a: i64, b: i64| {
            let mut found = Vec::new();
            for o in self.observations.iter().filter(|o| o.at >= a && o.at <= b) {
                for n in &o.names {
                    unique(&mut found, n);
                }
            }
            found
        };
        let live = hits(first, end);
        if !live.is_empty() {
            return live;
        }
        let upper = end + ticks(s.lag as i64);
        let nearby = hits(first - ticks(s.lead as i64), upper);
        if !nearby.is_empty() {
            return nearby;
        }
        self.observations
            .iter()
            .rev()
            .find(|o| !o.names.is_empty() && o.at <= upper && o.at >= first - ticks(s.hold as i64))
            .map(|o| o.names.clone())
            .unwrap_or_default()
    }
}
