use super::*;
use crate::control::{Pad, scripts::recording::Overlay};
pub(super) struct Input {
    channels: u32,
    start: i64,
    elapsed: i64,
    idle: Option<i64>,
    frames: Vec<(i64, Pad)>,
}
impl Input {
    pub fn new(channels: u32) -> Self {
        Self {
            channels,
            start: 0,
            elapsed: 0,
            idle: None,
            frames: Vec::with_capacity(4096),
        }
    }
    fn time(&self, now: i64, hz: i64) -> i64 {
        if self.start == 0 {
            0
        } else {
            ((now - self.start).max(0) * 1000 / hz).min(15000)
        }
    }
    pub fn record(&mut self, s: Sample, hz: i64) -> bool {
        let p = Overlay {
            channels: self.channels,
            pad: s.pad,
        }
        .apply(Pad::default());
        let active = p.buttons != 0
            || p.lt >= 3
            || p.rt >= 3
            || [p.lx, p.ly, p.rx, p.ry]
                .into_iter()
                .any(|v| v.unsigned_abs() >= 1600);
        if self.start == 0 {
            if !active {
                return false;
            }
            self.start = s.at;
        }
        self.elapsed = self.time(s.at, hz).max(self.elapsed);
        if self.elapsed >= 15000 {
            return true;
        }
        if active {
            self.idle = None
        } else {
            self.idle.get_or_insert(self.elapsed);
        }
        if let Some(last) = self.frames.last_mut() {
            if last.1 == p {
                return false;
            }
            if last.0 == self.elapsed {
                last.1 = p;
                return false;
            }
        }
        if self.frames.len() == 4096 {
            return true;
        }
        self.frames.push((self.elapsed, p));
        false
    }
    pub fn report(&self, done: bool, now: i64, hz: i64) -> Value {
        let mut duration = self
            .time(now, hz)
            .max(self.elapsed)
            .max(self.frames.last().map_or(0, |p| p.0 + 1))
            .min(15000);
        if let Some(idle) = self.idle {
            duration = duration.min(idle + 120);
        }
        let frames=done.then(||self.frames.iter().filter(|(t,_)|*t<duration).map(|(t,p)|json!({
            "timeMs":t,"state":{"buttons":p.buttons,"leftTrigger":p.lt,"rightTrigger":p.rt,"leftX":p.lx,"leftY":p.ly,"rightX":p.rx,"rightY":p.ry}
        })).collect::<Vec<_>>());
        json!({"active":!done,"finished":done,"channels":self.channels,"durationMs":duration,"elapsedMs":self.elapsed,
            "hasInput":self.start!=0,"frames":frames,"message":if !done{"Recording physical input."}else if self.start!=0{"Review the captured input before saving."}else{"No input recorded."}})
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn sample(at: i64, x: i16) -> Sample {
        Sample {
            at,
            connected: 1,
            pad: Pad {
                lx: x,
                buttons: 0x1000,
                ..Default::default()
            },
            ..Default::default()
        }
    }
    #[test]
    fn selected_physical_channels_and_idle_tail() {
        let mut take = Input::new(0x40000);
        assert!(!take.record(sample(1, 1599), 1000));
        assert_eq!(take.start, 0);
        assert!(!take.record(sample(10, 1600), 1000));
        assert!(!take.record(sample(20, 0), 1000));
        let body = take.report(true, 2000, 1000);
        assert_eq!(body["durationMs"], 130);
        assert_eq!(body["frames"][0]["state"]["buttons"], 0);
        assert_eq!(body["frames"][1]["timeMs"], 10);
    }
    #[test]
    fn repeated_sample_time_replaces_in_place_and_stops_at_limit() {
        let mut take = Input::new(0x40000);
        take.record(sample(2000, 8000), 10000);
        take.record(sample(2004, -9000), 10000);
        assert_eq!(take.frames.len(), 1);
        assert_eq!(take.frames[0].1.lx, -9000);
        assert!(take.record(sample(152000, 0), 10000));
    }
}
