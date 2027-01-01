//! Allocation-free per-source stream assessment, measured independently of UI sampling.
use crate::{
    clock::FrameTiming,
    control::{elapsed_ms, scheduler::Delay},
};
use std::{
    collections::VecDeque,
    sync::{Arc, Mutex},
};

#[derive(Clone, Copy, Default, Debug)]
pub struct Reading {
    pub epoch: u64,
    pub at: i64,
    pub rtt: Option<(u32, f64)>,
    pub jitter: Option<f64>,
    pub decode: Option<f64>,
    pub fps: Option<f64>,
    pub loss: Option<f64>,
    pub lost: u64,
    pub repaired: u64,
    pub recoveries: u64,
    pub max_gap: Option<f64>,
    pub gap: Option<(i64, Option<i64>)>,
    pub marker_to_decode: Option<f64>,
    pub frames: u32,
    pub queue_samples: u64,
    pub drain: Option<f64>,
    pub recovery: f64,
    pub overlay: bool,
}
pub type Feed = Arc<Mutex<Option<Reading>>>;

#[derive(Default)]
pub struct Meter {
    at: i64,
    prev_au: i64,
    epoch: u64,
    packets: u64,
    lost: u64,
    plis: u64,
    handed: u64,
    elapsed: u64,
}
impl Meter {
    pub fn due(&self, now: i64, hz: i64) -> bool {
        self.at == 0 || now - self.at >= hz
    }
    pub fn sample(
        &mut self,
        now: i64,
        hz: i64,
        frames: &[FrameTiming],
        t: &crate::abi::ArMediaTelemetry,
        handed: u64,
        elapsed: u64,
    ) -> Option<Reading> {
        let prior = self.at;
        let epoch = frames.last().map_or(self.epoch, |r| r.epoch);
        let elapsed_ticks = now - prior;
        let packets = t.video_packets.saturating_sub(self.packets);
        let lost = t.packets_lost.saturating_sub(self.lost);
        let samples = handed.saturating_sub(self.handed);
        let drain = elapsed.saturating_sub(self.elapsed);
        let recoveries = t.plis.saturating_sub(self.plis);
        self.at = now;
        self.packets = t.video_packets;
        self.lost = t.packets_lost;
        self.plis = t.plis;
        self.handed = handed;
        self.elapsed = elapsed;
        if prior <= 0 || epoch != self.epoch || elapsed_ticks <= 0 {
            self.prev_au = frames.last().map_or(0, |r| r.output_qpc);
            self.epoch = epoch;
            return None;
        }
        let mut m = Reading {
            epoch,
            at: now,
            lost,
            recoveries,
            queue_samples: samples,
            drain: (samples > 0).then(|| drain as f64 / 1000. / samples as f64),
            rtt: (t.timing_flags & 3 != 0).then_some((t.timing_flags & 3, t.rtt_us as f64 / 1000.)),
            jitter: (t.timing_flags & 4 != 0).then_some(t.jitter_us as f64 / 1000.),
            loss: (packets + lost > 0).then(|| 100. * lost as f64 / (packets + lost) as f64),
            ..Default::default()
        };
        let (mut decode, mut marker) = ([0.; 240], [0.; 240]);
        let (mut nd, mut nm) = (0, 0);
        for f in frames
            .iter()
            .filter(|r| r.output_qpc > prior && r.output_qpc <= now && r.epoch == epoch)
            .take(240)
        {
            m.frames += 1;
            if self.prev_au > 0 {
                let gap = elapsed_ms(f.output_qpc, self.prev_au, hz);
                m.max_gap = Some(m.max_gap.unwrap_or_default().max(gap));
                if gap >= 100. {
                    m.gap = Some((self.prev_au, Some(f.output_qpc)));
                }
            }
            self.prev_au = f.output_qpc;
            if f.input_qpc > 0 && f.input_qpc <= f.output_qpc {
                decode[nd] = elapsed_ms(f.output_qpc, f.input_qpc, hz);
                nd += 1;
            }
            if f.marker_qpc > 0 && f.marker_qpc <= f.output_qpc {
                marker[nm] = elapsed_ms(f.output_qpc, f.marker_qpc, hz);
                nm += 1;
            }
        }
        if self.prev_au > 0 && elapsed_ms(now, self.prev_au, hz) >= 100. {
            m.gap = Some((self.prev_au, None));
        }
        m.fps = Some(m.frames as f64 * hz as f64 / elapsed_ticks as f64);
        m.decode = median(&mut decode[..nd]);
        m.marker_to_decode = median(&mut marker[..nm]);
        Some(m)
    }
}

fn median(v: &mut [f64]) -> Option<f64> {
    if v.is_empty() {
        return None;
    }
    v.sort_unstable_by(f64::total_cmp);
    Some(v[v.len() / 2])
}
#[derive(Default)]
struct Stage {
    v: [f64; 3],
    n: usize,
    reference: Option<f64>,
    offset: f64,
    changing: bool,
    last: i64,
}
impl Stage {
    fn observe(&mut self, now: i64, ms: Option<f64>) {
        let Some(ms) = ms else {
            self.n = 0;
            self.changing = false;
            return;
        };
        self.last = now;
        self.v[self.n % 3] = ms;
        self.n += 1;
        if self.n < 3 {
            return;
        }
        let mut v = self.v;
        v.sort_unstable_by(f64::total_cmp);
        let Some(base) = self.reference else {
            if v[2] - v[0] <= 2. {
                self.reference = Some(v[1]);
            }
            return;
        };
        let delta = base + self.offset;
        let before = self.offset;
        if v[0] - delta >= 1. || v[2] - delta <= -1. {
            self.offset = (self.offset + (v[1] - delta).clamp(-1., 1.)).clamp(-8., 8.);
        }
        self.changing = before != self.offset;
    }
}
#[derive(Default)]
struct Ping {
    source: u32,
    last: i64,
    level: Option<f64>,
    margin: f64,
    values: [f64; 20],
    next: usize,
}
impl Ping {
    fn observe(&mut self, hz: i64, r: Reading) {
        let Some((source, ms)) = r.rtt else {
            return;
        };
        if self.last > 0 && r.at - self.last < hz / 2 {
            return;
        }
        if self.source != source || r.at - self.last > hz * 10 {
            *self = Self {
                source,
                ..Default::default()
            };
        }
        self.last = r.at;
        if self.next == 20 {
            self.values.copy_within(1..20, 0);
            self.next = 19;
        }
        self.values[self.next] = ms;
        self.next += 1;
        let mut values = self.values;
        let v = &mut values[self.next.saturating_sub(6)..self.next];
        v.sort_unstable_by(f64::total_cmp);
        let spread = |w: &[f64]| w[4] - w[0];
        let best = v.windows(5).min_by(|a, b| spread(a).total_cmp(&spread(b)));
        let (level, range) = if let Some(w) = best.filter(|w| spread(w) <= 4f64.max(0.15 * w[2])) {
            (w[2], spread(w))
        } else if self.next == 20 {
            values.sort_unstable_by(f64::total_cmp);
            (values[10], values[15] - values[5])
        } else {
            return;
        };
        self.margin = range.max(3.);
        if self
            .level
            .is_some_and(|old| (old - level).abs() < self.margin)
        {
            return;
        }
        self.level = Some(level);
        self.values.copy_within(self.next - 5..self.next, 0);
        self.next = 5;
    }
}

#[derive(Clone, Copy, Default)]
pub struct Assessment {
    pub delay: Delay,
    pub can_adapt: bool,
    pub changing: bool,
    pub samples: u32,
    pub fps: f64,
}

pub struct Window {
    hz: i64,
    epoch: u64,
    history: VecDeque<Reading>,
    video: Stage,
    decoder: Stage,
    input: Stage,
    ping: Ping,
    usual: Option<(u32, f64)>,
    interval: i64,
}
impl Window {
    pub fn new(hz: i64) -> Self {
        Self {
            hz,
            epoch: 0,
            history: VecDeque::with_capacity(64),
            video: Stage::default(),
            decoder: Stage::default(),
            input: Stage::default(),
            ping: Ping::default(),
            usual: None,
            interval: 0,
        }
    }
    pub fn reset(&mut self) {
        self.history.clear();
        self.video = Stage::default();
        self.decoder = Stage::default();
        self.input = Stage::default();
        self.ping = Ping::default();
        self.usual = None;
        self.interval = 0;
    }
    pub fn observe(&mut self, r: Reading) -> bool {
        let ok = |v: Option<f64>, limit: f64| v.is_none_or(|x| (0.0..=limit).contains(&x));
        if r.at <= 0
            || r.epoch < self.epoch
            || !ok(r.decode, 1000.)
            || !ok(r.fps, 240.)
            || !ok(r.loss, 100.)
            || !ok(r.jitter, 1000.)
            || !ok(r.rtt.map(|v| v.1), 2000.)
            || r.overlay && r.fps.is_some_and(|fps| fps < 1.)
            || !ok(Some(r.recovery), 17.)
        {
            return false;
        }
        if r.epoch != self.epoch {
            self.reset();
            self.epoch = r.epoch;
        }
        if self.history.back().is_some_and(|s| s.at >= r.at) {
            return false;
        }
        if self.history.len() == 64 {
            self.history.pop_front();
        }
        self.history.push_back(r);
        if r.overlay || self.interval > 0 && r.at - self.interval < self.hz / 2 {
            return true;
        }
        if self.interval > 0 && r.at - self.interval > 3 * self.hz {
            for s in [&mut self.video, &mut self.decoder, &mut self.input] {
                s.observe(r.at, None);
            }
        }
        self.interval = r.at;
        self.ping.observe(self.hz, r);
        if let Some(level) = self.ping.level
            && self.usual.is_none_or(|u| u.0 != self.ping.source)
        {
            self.usual = Some((self.ping.source, level));
        }
        let stable = r.max_gap.is_none_or(|d| d < 100.)
            && r.recoveries == 0
            && r.lost <= r.repaired
            && r.fps.is_some_and(|x| (50.0..=70.).contains(&x))
            && r.loss == Some(0.)
            && r.jitter.is_some_and(|x| (0.0..=4.).contains(&x));
        let dec = r
            .decode
            .filter(|v| stable && r.frames >= 30 && (0.0..=40.).contains(v));
        self.decoder.observe(r.at, dec.map(|d| d + r.recovery));
        self.video.observe(
            r.at,
            r.marker_to_decode
                .filter(|v| dec.is_some() && (0.0..=100.).contains(v))
                .map(|d| d + r.recovery),
        );
        self.input.observe(
            r.at,
            r.drain
                .filter(|v| stable && r.queue_samples >= 12 && (0.0..=20.).contains(v)),
        );
        true
    }

    pub fn assess(
        &self,
        from: i64,
        now: i64,
        budget: f64,
        enabled: bool,
        adaptive: bool,
        saved: Option<(u32, f64)>,
    ) -> Assessment {
        let fresh = |t: i64| t > 0 && t <= now && now - t <= self.hz * 3;
        let mut result = Assessment::default();
        let Some(last) = self.history.iter().rev().find(|r| r.at <= now) else {
            result.can_adapt = !enabled;
            return result;
        };
        result.fps = last.fps.unwrap_or_default();
        result.delay.recovery_ms = last.recovery;
        if !enabled {
            result.can_adapt = true;
            return result;
        }
        if adaptive {
            let primary = if self.video.reference.is_some() && fresh(self.video.last) {
                &self.video
            } else {
                &self.decoder
            };
            let mut offset = 0.;
            for stage in [primary, &self.input] {
                if fresh(stage.last) {
                    offset += stage.offset;
                    result.changing |= stage.changing;
                }
            }
            result.delay.adjustment_ms = offset.clamp(-8., 8.);
            let p = &self.ping;
            let usual = saved.filter(|v| v.0 == p.source).or(self.usual);
            if let Some((_, usual)) = usual {
                if let Some(level) = p.level
                    && (level - usual).abs() >= 3.
                {
                    result.delay.adjustment_ms += (level - usual).clamp(-100., 100.);
                }
                let limit = if p.level.is_some() {
                    p.margin
                } else {
                    4f64.max(0.15 * usual)
                };
                result.changing |=
                    p.next > 0 && (p.values[p.next - 1] - p.level.unwrap_or(usual)).abs() > limit;
            }
        }
        if !fresh(last.at) {
            return result;
        }
        let from = if from > 0 { from } else { now };
        let threshold = from.saturating_sub(2 * self.hz);
        let start = if last.at < threshold {
            now - 3 * self.hz
        } else {
            threshold
        };
        let mut dec = [0.; 20];
        let mut fps = [0.; 20];
        let mut rtt = [[0.; 20]; 4];
        let (mut nd, mut nf, mut nr, mut total, mut recent) = (0, 0, [0; 4], 0, 0);
        for r in self.history.iter().rev().filter(|r| r.at <= now) {
            if fresh(r.at) {
                recent += 1;
            }
            if total < 20 {
                if let Some(v) = r.decode {
                    dec[nd] = v;
                    nd += 1;
                }
                if let Some(v) = r.fps {
                    fps[nf] = v;
                    nf += 1;
                }
            }
            if let Some((src, ms)) = r.rtt
                && src > 0
                && src <= 3
                && nr[src as usize] < 20
            {
                let src = src as usize;
                rtt[src][nr[src]] = ms;
                nr[src] += 1;
            }
            total += 1;
        }
        let decode = median(&mut dec[..nd]);
        let nominal = median(&mut fps[..nf]);
        let baselines: [Option<f64>; 4] = std::array::from_fn(|i| median(&mut rtt[i][..nr[i]]));
        let (mut unstable, mut incomplete, mut degraded, mut previous, mut losses) =
            (false, false, false, 0, 0);
        let mut gap = None;
        for r in self.history.iter().filter(|r| r.at >= start && r.at <= now) {
            result.samples += 1;
            if let Some(g) = r.gap {
                gap = Some(g);
            }
            let current = r.at >= from || r.at == last.at;
            let mut variation = r.jitter.unwrap_or_default()
                + r.decode.zip(decode).map_or(0., |(x, y)| (x - y).abs());
            if let Some((id, ms)) = r.rtt
                && let Some(Some(base)) = baselines.get(id as usize)
            {
                let v = (ms - base).abs();
                variation += if adaptive && id == self.ping.source {
                    self.ping.level.map_or(v, |p| v.min((ms - p).abs()))
                } else {
                    v
                };
            }
            let limit = if !r.overlay && nominal.is_some_and(|v| v > 0.) {
                budget.max(2000. / nominal.unwrap())
            } else {
                budget.max(12.)
            };
            let bad = variation > budget
                || r.loss.is_some_and(|v| v >= 1.)
                || r.decode.is_some_and(|v| v > limit)
                || r.fps
                    .is_some_and(|v| v < 25f64.max(nominal.unwrap_or_default() * 0.8))
                || previous > 0 && r.at - previous > 3 * self.hz
                || r.max_gap.is_some_and(|ms| ms >= 100.) && r.gap.is_none();
            previous = r.at;
            unstable |= bad;
            incomplete |= r.decode.is_none() || r.fps.is_none() || r.jitter.is_none();
            if !current {
                continue;
            }
            result.delay.extra_uncertainty_ms =
                result.delay.extra_uncertainty_ms.max(variation.min(1000.));
            result.delay.blocked |= bad;
            degraded |= r.recoveries > 0;
            if r.lost > r.repaired || r.loss.is_some_and(|v| v > 0.) {
                losses += 1;
                let isolated = losses == 1
                    && !r.overlay
                    && r.lost == 1
                    && r.loss.is_some_and(|v| v > 0. && v < 0.1)
                    && r.fps
                        .zip(r.max_gap)
                        .is_some_and(|(fps, gap)| fps >= 50. && gap > 0. && gap <= 3000. / fps);
                degraded |= !isolated;
            }
        }
        if unstable && (last.decode.is_none() || last.fps.is_none() || last.jitter.is_none()) {
            result.delay.blocked = true;
        }
        if let Some((_, end)) = gap
            && end.is_none_or(|at| at >= threshold)
        {
            result.delay.blocked |= end.is_none_or(|at| at > from);
            degraded = true;
        }
        result.can_adapt =
            !(unstable || incomplete || degraded || result.changing || result.delay.blocked)
                && recent >= 2;
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn good(at: i64) -> Reading {
        Reading {
            at,
            epoch: 1,
            frames: 60,
            fps: Some(60.),
            jitter: Some(0.),
            decode: Some(4.),
            loss: Some(0.),
            ..Default::default()
        }
    }
    #[test]
    fn measured_zero_is_not_missing_and_reset_clears_baseline() {
        let mut w = Window::new(1000);
        for i in 1..=3 {
            w.observe(good(i * 1000));
        }
        assert!(w.assess(3000, 3000, 5., true, true, None).can_adapt);
        w.observe(Reading {
            at: 4000,
            jitter: None,
            ..good(4000)
        });
        assert!(!w.assess(4000, 4000, 5., true, true, None).can_adapt);
        w.observe(Reading {
            epoch: 2,
            ..good(5000)
        });
        assert_eq!(w.history.len(), 1);
        assert!(!w.observe(good(6000)));
    }
    #[test]
    fn late_recovery_blocks_even_if_the_last_sample_is_clean() {
        let mut w = Window::new(1000);
        w.observe(Reading {
            gap: Some((1900, Some(2100))),
            ..good(2200)
        });
        w.observe(good(3000));
        assert!(w.assess(2000, 3000, 5., true, true, None).delay.blocked);
        assert!(!w.assess(2350, 3000, 5., true, true, None).delay.blocked);
    }
}

#[derive(Default)]
pub(crate) struct Overlay {
    pub feed: Feed,
    pub version: std::sync::atomic::AtomicU64,
    pub failure: std::sync::atomic::AtomicU32,
}
impl Overlay {
    fn switch(&self, window: bool) {
        use std::sync::atomic::Ordering::*;
        if let Ok(mut lock) = self.feed.lock() {
            *lock = None;
        }
        self.failure.store(0, Release);
        let base = self.version.load(Relaxed) & !1;
        self.version
            .store(base.wrapping_add(2) | u64::from(window), Release);
    }
    pub fn begin(&self) {
        self.switch(true);
    }
    pub fn end(&self) {
        self.switch(false);
    }
}

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub(crate) struct Summary {
    pub at: i64,
    pub flags: u32,
    pub samples: u32,
    pub uncertainty: f64,
    pub adjustment: f64,
    pub rtt: f64,
    pub jitter: f64,
    pub decode: f64,
    pub fps: f64,
    pub loss: f64,
    pub failure: u32,
    pub reserved: u32,
}
impl Window {
    pub fn restart(&mut self) {
        self.reset();
        self.epoch = 0;
    }
    pub(crate) fn describe(&self, assessment: Assessment, window: bool, failure: u32) -> Summary {
        let latest = self.history.back().copied().unwrap_or_default();
        Summary {
            at: latest.at,
            flags: u32::from(assessment.can_adapt)
                | u32::from(assessment.delay.blocked) << 1
                | u32::from(assessment.changing) << 2
                | u32::from(window) << 3
                | u32::from(latest.overlay) << 4
                | u32::from(latest.loss.is_some()) << 5,
            samples: assessment.samples,
            uncertainty: assessment.delay.extra_uncertainty_ms,
            adjustment: assessment.delay.adjustment_ms,
            rtt: latest.rtt.map_or(0., |v| v.1),
            jitter: latest.jitter.unwrap_or_default(),
            decode: latest.decode.unwrap_or_default(),
            fps: latest.fps.unwrap_or_default(),
            loss: latest.loss.unwrap_or_default(),
            failure,
            reserved: 0,
        }
    }
}
