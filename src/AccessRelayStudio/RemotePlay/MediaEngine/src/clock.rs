//! One source epoch per uninterrupted stream. Clock correlation never uses wall time.
use crate::d3d12::{qpc_frequency, qpc_now};
use access_relay_transport::rtp::AccessUnit;
use std::{collections::VecDeque, time::Instant};

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct FrameTiming {
    pub sequence: u64,
    pub epoch: u64,
    pub pts_ns: i64,
    pub first_qpc: i64,
    pub marker_qpc: i64,
    pub exit_qpc: i64,
    pub input_qpc: i64,
    pub output_qpc: i64,
    pub submitted_qpc: i64,
    pub submission: u32,
    pub shown_count: u32,
    // Acknowledgement carried on this row may describe an earlier picture.
    pub shown_decode_qpc: i64,
    pub shown_qpc: i64,
}

#[derive(Default)]
pub struct Presentations {
    source: (u64, u32, u32),
    slots: [(u32, i64); 32],
    last: i64,
    count: Option<u32>,
}
impl Presentations {
    pub fn observe(
        &mut self,
        row: &mut FrameTiming,
        size: (u32, u32),
        submitted: Option<u32>,
        displayed: Option<(u32, i64)>,
        hz: i64,
    ) {
        let source = (row.epoch, size.0, size.1);
        if self.source != source {
            *self = Self {
                source,
                ..Default::default()
            };
        }
        if let Some(id) = submitted {
            row.submission = id;
            self.slots[id as usize % 32] = (id, row.output_qpc);
        }
        let Some((count, at)) = displayed else { return };
        if at <= self.last
            || self
                .count
                .is_some_and(|prev| count.wrapping_sub(prev) as i32 <= 0)
        {
            return;
        }
        let (key, decoded) = self.slots[count as usize % 32];
        if key != count || decoded <= 0 || at < decoded || at - decoded >= hz / 2 {
            return;
        }
        self.last = at;
        self.count = Some(count);
        self.slots[count as usize % 32] = (0, 0);
        row.shown_count = count;
        row.shown_decode_qpc = decoded;
        row.shown_qpc = at;
    }
}

pub struct SourceClock {
    frequency: i64,
    last: Option<(u32, i64)>,
    extended: i64,
    epoch: u64,
}

impl SourceClock {
    pub fn new() -> Self {
        Self {
            frequency: qpc_frequency(),
            last: None,
            extended: 0,
            epoch: 0,
        }
    }

    fn extend(&mut self, stamp: u32, at: i64, reset: bool) -> i64 {
        let delta = self.last.map(|(last, _)| stamp.wrapping_sub(last) as i32);
        // Reordered pictures can have older timestamps. Only a large jump resets the clock.
        if reset
            || self
                .last
                .is_none_or(|(_, last)| at < last || at - last > self.frequency)
            || delta.is_some_and(|d| d.unsigned_abs() > 180_000)
        {
            self.epoch = self.epoch.saturating_add(1);
            self.extended = i64::from(stamp);
        } else if let Some(d) = delta {
            self.extended = self.extended.saturating_add(i64::from(d));
        }
        self.last = Some((stamp, at));
        ((self.extended as i128 * 100_000) / 9) as i64
    }

    pub fn sample(&mut self, au: &AccessUnit) -> FrameTiming {
        let now = Instant::now();
        let ticks = qpc_now();
        let stamp = |t| {
            ticks.saturating_sub(
                (now.saturating_duration_since(t).as_nanos() * self.frequency as u128
                    / 1_000_000_000)
                    .min(i64::MAX as u128) as i64,
            )
        };
        let exit = stamp(au.completed);
        let marker = stamp(au.marker_received);
        let first = stamp(au.first_packet);
        let pts_ns = self.extend(au.timestamp, exit, au.discontinuity);
        FrameTiming {
            epoch: self.epoch,
            pts_ns,
            first_qpc: first.min(marker),
            marker_qpc: marker,
            exit_qpc: exit,
            ..Default::default()
        }
    }
}

/// Keep the input timestamps until the decoder returns the matching frame. MFT uses 100 ns.
pub struct Correlation {
    pending: VecDeque<FrameTiming>,
    epoch: u64,
}

impl Correlation {
    pub fn new() -> Self {
        Self {
            pending: VecDeque::with_capacity(32),
            epoch: 0,
        }
    }

    pub fn submit(&mut self, mut timing: FrameTiming, reset: bool) {
        if timing.epoch != self.epoch || reset {
            self.pending.clear();
            self.epoch = timing.epoch;
        }
        if self.pending.len() == 32 {
            self.pending.pop_front();
        }
        timing.input_qpc = qpc_now();
        self.pending.push_back(timing);
    }

    pub fn complete(&mut self, pts_ns: i64, output: i64) -> FrameTiming {
        let mut matches = self
            .pending
            .iter()
            .enumerate()
            .filter(|(_, f)| f.pts_ns / 100 == pts_ns / 100);
        let index = matches.next().map(|(i, _)| i);
        let ambiguous = matches.next().is_some();
        let mut result = if ambiguous {
            self.pending.retain(|f| f.pts_ns / 100 != pts_ns / 100);
            None
        } else {
            index.and_then(|i| self.pending.remove(i))
        }
        .unwrap_or(FrameTiming {
            epoch: self.epoch,
            ..Default::default()
        });
        result.pts_ns = pts_ns;
        result.output_qpc = output;
        result
    }
}

/// Single producer, bounded history. Readers use sequence cursors and can detect overwritten rows.
pub struct History {
    ring: [FrameTiming; 240],
    next: u64,
}

impl Default for History {
    fn default() -> Self {
        Self {
            ring: [FrameTiming::default(); 240],
            next: 1,
        }
    }
}

impl History {
    pub fn push(&mut self, mut sample: FrameTiming) {
        sample.sequence = self.next;
        self.ring[(self.next - 1) as usize % 240] = sample;
        self.next += 1;
    }

    pub fn read(&self, after: u64, output: &mut [FrameTiming]) -> usize {
        let first = after.saturating_add(1).max(self.next.saturating_sub(240));
        let count = (self.next.saturating_sub(first) as usize).min(output.len());
        for (i, target) in output[..count].iter_mut().enumerate() {
            *target = self.ring[(first as usize - 1 + i) % 240];
        }
        count
    }

    pub fn find(&self, ticks: i64) -> Option<FrameTiming> {
        self.ring
            .iter()
            .find(|t| ticks > 0 && t.output_qpc == ticks)
            .copied()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn submissions_are_not_display_times_and_cannot_cross_a_resize() {
        let mut p = Presentations::default();
        let mut row = FrameTiming {
            epoch: 1,
            output_qpc: 1000,
            ..Default::default()
        };
        p.observe(&mut row, (1280, 720), Some(7), None, 1000);
        assert_eq!(row.shown_qpc, 0);
        let mut next = FrameTiming {
            epoch: 1,
            output_qpc: 1030,
            ..Default::default()
        };
        p.observe(&mut next, (1280, 720), Some(8), Some((7, 1020)), 1000);
        assert_eq!((next.shown_decode_qpc, next.shown_qpc), (1000, 1020));
        let mut resized = FrameTiming {
            epoch: 1,
            output_qpc: 1060,
            ..Default::default()
        };
        p.observe(&mut resized, (1920, 1080), Some(9), Some((8, 1050)), 1000);
        assert_eq!(resized.shown_qpc, 0);
    }

    #[test]
    fn wrap_changes_pts_without_changing_epoch() {
        let mut clock = SourceClock::new();
        let a = clock.extend(u32::MAX - 89, 10, false);
        assert_eq!(clock.extend(0, 11, false) - a, 1_000_000);
        assert_eq!(clock.epoch, 1);
        clock.extend(0, 12, true);
        assert_eq!(clock.epoch, 2);
    }

    #[test]
    fn partial_reads_preserve_order_and_expose_overwrite() {
        let mut history = History::default();
        for _ in 0..250 {
            history.push(FrameTiming::default());
        }
        let mut items = [FrameTiming::default(); 3];
        assert_eq!(history.read(0, &mut items), 3);
        assert_eq!(items.map(|x| x.sequence), [11, 12, 13]);
        assert_eq!(history.read(249, &mut items), 1);
        assert_eq!(items[0].sequence, 250);
        assert_eq!(history.read(u64::MAX, &mut items), 0);
    }
}
