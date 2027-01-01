//! Allocation-free per-source stream assessment, measured independently of UI sampling.
use crate::{
    clock::FrameTiming,
    control::{elapsed_ms, scheduler::Delay},
};
use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex,
        atomic::{
            AtomicU64,
            Ordering::{Acquire, Release},
        },
    },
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
    latest: Option<Reading>,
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
            || r.overlay && (r.epoch == 0
                || !matches!(r.rtt, Some((3, _)))
                || r.jitter.is_none()
                || r.decode.is_none()
                || r.fps.is_none_or(|fps| fps < 1.))
            || self.history.back().is_some_and(|s| s.at >= r.at)
            || !ok(Some(r.recovery), 17.)
        {
            return false;
        }
        if r.epoch != self.epoch {
            self.reset();
            self.epoch = r.epoch;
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
        let Some(last) = self.history.iter().rev().find(|r| fresh(r.at)) else {
            result.can_adapt = !enabled;
            return result;
        };
        result.latest = Some(*last);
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
            if let Some((_, usual)) = usual.filter(|_| fresh(p.last)) {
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
                variation += if adaptive && id == self.ping.source && fresh(self.ping.last) {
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

    fn window_reading(epoch: u64, at: i64) -> Reading {
        Reading {
            epoch,
            overlay: true,
            rtt: Some((3, 12.)),
            ..good(at)
        }
    }

    #[test]
    fn replacement_window_rejects_old_workers_and_direct_sample_before_retirement() {
        let overlay = Overlay::default();
        let direct: Feed = Arc::new(Mutex::new(Some(good(100))));
        let prior = overlay.version();
        let owner = overlay.begin(150);
        assert!(overlay.snapshot(prior, 1, Some(&direct), 200, 1000).is_none());
        assert!(!overlay.publish(owner, 1, 1, 150, Ok(window_reading(1, 150)), || false));
        assert!(overlay.publish(owner, 1, 1, 200, Ok(window_reading(1, 200)), || false));
        let first = overlay.version();
        let other = overlay.begin(250);
        assert!(!overlay.publish(owner, 1, 1, 300, Ok(window_reading(1, 300)), || false));
        overlay.unavailable(owner);
        overlay.end(owner, 350);
        assert!(!overlay.current(first, 1));
        let active = overlay.version();
        assert_eq!(active & 1, 1);
        let (reading, failure) = overlay.snapshot(active, 1, Some(&direct), 400, 1000).unwrap();
        assert!(reading.is_none());
        assert_eq!(failure, 0);
        overlay.end(other, 400);
        let restored = overlay.version();
        assert_eq!(restored & 1, 0);
        let snapshot = |now| overlay.snapshot(restored, 1, Some(&direct), now, 1000).unwrap().0;
        assert!(snapshot(500).is_none());
        *direct.lock().unwrap() = Some(good(400));
        assert!(snapshot(500).is_none());
        *direct.lock().unwrap() = Some(good(501));
        assert!(snapshot(500).is_none());
        assert_eq!(snapshot(501).unwrap().at, 501);
        assert!(snapshot(3502).is_none());
        *direct.lock().unwrap() = None;
        assert!(overlay.snapshot(restored, 1, Some(&direct), 502, 1000).is_none());
    }

    #[test]
    fn revoke_incomplete_frame_and_late_results_invalidate_cached_measurements() {
        let overlay = Overlay::default();
        let owner = overlay.begin(1);
        let emit = |ctrl, epoch, at| {
            overlay.publish(owner, ctrl, epoch, at, Ok(window_reading(epoch, at)), || false)
        };
        assert!(emit(1, 1, 200));
        let initial = overlay.version();
        assert!(!emit(1, 1, 200));
        assert!(!emit(1, 1, 150));
        assert!(!overlay.publish(owner, 1, 1, 300, Ok(window_reading(1, 300)), || true));
        assert!(overlay.snapshot(initial, 2, None, 400, 1000).is_none());
        assert!(emit(2, 2, 400));
        let changed = overlay.version();
        assert_ne!(initial, changed);
        assert!(!emit(1, 2, 410));
        assert!(!emit(2, 1, 410));
        assert!(!overlay.current(initial, 2));
        assert!(overlay.publish(owner, 2, 2, 450, Err(2), || false));
        assert!(!overlay.current(changed, 2));
        let version = overlay.version();
        let (reading, failure) = overlay.snapshot(version, 2, None, 500, 1000).unwrap();
        assert!(reading.is_none());
        assert_eq!(failure, 2);
        assert!(!emit(2, 2, 420));
        assert!(emit(2, 2, 500));
        let (reading, failure) = overlay.snapshot(version, 2, None, 500, 1000).unwrap();
        assert_eq!(reading.unwrap().at, 500);
        assert_eq!(failure, 0);
        let _busy = overlay.state.lock().unwrap();
        assert!(overlay.snapshot(version, 2, None, 500, 1000).is_none());
    }

    #[test]
    fn direct_decoder_epoch_waits_for_its_own_measurement_interval() {
        let mut meter = Meter::default();
        let telemetry = crate::abi::ArMediaTelemetry::default();
        let direct: Feed = Arc::new(Mutex::new(None));
        let overlay = Overlay::default();
        let mut measure = |epoch, now| {
            let frame = FrameTiming {
                epoch,
                input_qpc: now - 2,
                output_qpc: now,
                ..Default::default()
            };
            *direct.lock().unwrap() = meter.sample(now, 1000, &[frame], &telemetry, 0, 0);
            overlay.snapshot(overlay.version(), 1, Some(&direct), now, 1000)
        };
        assert!(measure(1, 1000).is_none());
        assert_eq!(measure(1, 2000).unwrap().0.unwrap().epoch, 1);
        assert!(measure(2, 3000).is_none());
        let reading = measure(2, 4000).unwrap().0.unwrap();
        assert_eq!((reading.epoch, reading.at, reading.decode), (2, 4000, Some(2.)));
    }

    #[test]
    fn stale_or_future_metrics_never_surface_as_the_current_result() {
        let mut w = Window::new(1000);
        assert!(w.observe(Reading { recovery: 7., ..good(1000) }));
        assert!(!w.observe(Reading { epoch: 2, ..good(800) }));
        assert!(!w.observe(Reading { jitter: None, ..window_reading(2, 1200) }));
        assert!(w.observe(good(5000)));
        let earlier = w.assess(2000, 2000, 5., true, true, None);
        assert_eq!(w.describe(earlier, false, 0).at, 1000);
        for now in [999, 4001, 8001] {
            let a = w.assess(now, now, 5., true, true, None);
            assert!(!a.can_adapt);
            assert_eq!((a.fps, a.delay.recovery_ms, a.delay.adjustment_ms), (0., 0., 0.));
            let s = w.describe(a, false, 0);
            assert_eq!((s.at, s.flags, s.samples), (0, 0, 0));
        }
        w.restart();
        assert!(w.observe(window_reading(1, 6000)));
        assert!(!w.assess(6000, 6000, 5., true, true, None).can_adapt);
        assert!(w.observe(window_reading(1, 7000)));
        assert!(w.assess(7000, 7000, 5., true, true, None).can_adapt);
        assert!(w.observe(Reading { loss: Some(0.001), ..window_reading(1, 8000) }));
        let loss = w.assess(8000, 8000, 5., true, true, None);
        assert!(!loss.can_adapt && !loss.delay.blocked);
        assert!(w.observe(Reading { decode: Some(13.), ..window_reading(1, 9000) }));
        assert!(w.assess(9000, 9000, 5., true, true, None).delay.blocked);
    }
}

/// A window observer owns its source until it is replaced or retired. Version
/// bit zero selects window vs direct. The remaining bits invalidate the delay
/// history, including when an OCR result becomes incomplete within one window.
#[derive(Default)]
pub(crate) struct Overlay {
    version: AtomicU64,
    controller: AtomicU64,
    state: Mutex<OverlayState>,
}

#[derive(Default)]
struct OverlayState {
    owner: u64,
    capture: u64,
    since: i64,
    last: i64,
    reading: Option<Reading>,
    failure: u32,
}

impl Overlay {
    pub fn version(&self) -> u64 {
        self.version.load(Acquire)
    }

    pub fn current(&self, version: u64, controller: u64) -> bool {
        let bound = self.controller.load(Acquire);
        self.version() == version && (version & 1 == 0 || bound == 0 || bound == controller)
    }

    // Called only with the state lock held. Publish a new version before
    // accepting a new controller, so cached readings cannot cross a revoke.
    fn advance(&self, window: bool, controller: u64) -> u64 {
        let next = (self.version() & !1).wrapping_add(2) | u64::from(window);
        self.version.store(next, Release);
        self.controller.store(controller, Release);
        next
    }

    pub fn begin(&self, at: i64) -> u64 {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        let owner = self.advance(true, 0);
        *state = OverlayState {
            owner,
            since: at,
            ..Default::default()
        };
        owner
    }

    pub fn end(&self, owner: u64, at: i64) {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if owner != 0 && owner == state.owner {
            self.advance(false, 0);
            *state = OverlayState {
                since: at,
                ..Default::default()
            };
        }
    }

    pub fn unavailable(&self, owner: u64) {
        if let Ok(mut state) = self.state.lock()
            && owner != 0
            && owner == state.owner
        {
            state.failure = 1;
        }
    }

    pub fn publish(
        &self,
        owner: u64,
        controller: u64,
        capture: u64,
        at: i64,
        result: Result<Reading, u32>,
        cancelled: impl FnOnce() -> bool,
    ) -> bool {
        let Ok(mut state) = self.state.lock() else {
            return false;
        };
        let bound = self.controller.load(Acquire);
        if owner == 0
            || state.owner != owner
            || controller == 0
            || controller < bound
            || capture == 0
            || capture < state.capture
            || at <= state.since
            || at <= state.last
            || result.as_ref().is_ok_and(|r| !r.overlay || r.epoch != capture || r.at != at)
            || cancelled()
        {
            return false;
        }
        if state.capture != capture
            || bound != controller
            || result.is_err() && state.reading.is_some()
        {
            self.advance(true, controller);
        }
        state.capture = capture;
        state.last = at;
        state.reading = result.ok();
        state.failure = result.err().unwrap_or_default();
        true
    }

    /// Take a nonblocking, version-checked snapshot on the controller thread.
    /// A direct feed may have kept publishing throughout window capture. Require
    /// a new direct measurement strictly after that capture was retired.
    pub fn snapshot(
        &self,
        version: u64,
        controller: u64,
        direct: Option<&Feed>,
        now: i64,
        hz: i64,
    ) -> Option<(Option<Reading>, u32)> {
        let state = self.state.try_lock().ok()?;
        if !self.current(version, controller) {
            return None;
        }
        let window = version & 1 != 0;
        let reading = if window {
            state.reading
        } else if let Some(feed) = direct {
            match feed.try_lock() {
                // An explicitly empty feed invalidates cached direct history.
                // Contention alone leaves its normal freshness deadline intact.
                Ok(slot) => Some((*slot)?),
                Err(_) => None,
            }
        } else {
            None
        };
        let reading = reading.filter(|r| {
            r.overlay == window && r.at > state.since && r.at <= now && now - r.at <= 3 * hz
        });
        Some((reading, state.failure))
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
        let latest = assessment.latest.unwrap_or_default();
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
