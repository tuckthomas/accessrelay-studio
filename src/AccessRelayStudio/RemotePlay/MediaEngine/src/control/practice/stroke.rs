use super::*;
use crate::control::{elapsed_ms, ms_ticks};
#[derive(Clone, Copy, PartialEq, Serialize)]
enum Phase {
    Countdown,
    Listening,
    HoldingDown,
    SweepingUp,
    HoldingUp,
    AwaitingFeedback,
    Completed,
    Idle,
}
#[derive(Serialize)]
struct Point {
    t: f64,
    x: f64,
    y: f64,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Template {
    id: String,
    duration_ms: f64,
    end_hold_ms: f64,
    samples: [Point; 24],
}
pub(super) struct Capture {
    ticket: u64,
    phase: Phase,
    profile: String,
    verified: bool,
    target: u32,
    existing: u32,
    discarded: u32,
    unlock: i64,
    down: Sample,
    up: i64,
    rose: bool,
    points: Vec<Sample>,
    pending: Option<(i64, Template)>,
    grade: String,
    outcome: &'static str,
    kept: Vec<Template>,
    sequence: u64,
}
fn round(n: f64, s: f64) -> f64 {
    (n * s).round_ties_even() / s
}
impl Capture {
    pub fn new(cfg: &Config) -> Self {
        Self {
            ticket: cfg.ticket,
            phase: if cfg.countdown > 0 {
                Phase::Countdown
            } else {
                Phase::Listening
            },
            profile: cfg.profile.clone(),
            verified: cfg.verified,
            target: cfg.target.max(cfg.existing + 1).min(32),
            existing: cfg.existing,
            discarded: 0,
            unlock: qpc_now() + i64::from(cfg.countdown) * crate::d3d12::qpc_frequency(),
            down: Sample::default(),
            up: 0,
            rose: false,
            points: Vec::with_capacity(512),
            pending: None,
            grade: String::new(),
            outcome: "",
            kept: Vec::with_capacity(32),
            sequence: 0,
        }
    }
    fn finish(&mut self, at: i64, hz: i64) -> Option<Template> {
        let duration = elapsed_ms(self.up, self.down.at, hz);
        if self.points.len() < 4 || !(15.0..=350.0).contains(&duration) {
            return None;
        }
        let span = (self.up - self.down.at) as f64;
        let time = |s: Sample| (s.at - self.down.at) as f64 / span;
        let mut index = 0;
        let samples: [Point; 24] = std::array::from_fn(|i| {
            let t = i as f64 / 23.;
            while index + 2 < self.points.len() && time(self.points[index + 1]) < t {
                index += 1;
            }
            let a = self.points[index];
            let b = self.points[index + 1];
            let dt = time(b) - time(a);
            let k = if dt > 1e-9 {
                ((t - time(a)) / dt).clamp(0., 1.)
            } else {
                0.
            };
            let mix = |a: i16, b: i16| f64::from(a) * (1. - k) + f64::from(b) * k;
            let x = (mix(a.pad.rx, b.pad.rx) / 32767.).clamp(-1., 1.);
            let y = ((mix(a.pad.ry, b.pad.ry) + 32768.) / 65535.).clamp(0., 1.);
            Point {
                t: round(t, 1e4),
                x: round(x, 1e4),
                y: round(y, 1e4),
            }
        });
        if samples[0].y > 0.25 || samples[23].y < 0.85 {
            return None;
        }
        self.sequence += 1;
        Some(Template {
            id: format!(
                "{:012x}",
                self.ticket.wrapping_add(self.sequence) & 0xffffffffffff
            ),
            duration_ms: round(duration, 10.),
            end_hold_ms: round(elapsed_ms(at, self.up, hz).clamp(0., 300.), 10.),
            samples,
        })
    }
    fn resolve(&mut self, s: &Slot, keep: bool, label: String) {
        let Some((_, template)) = self.pending.take() else {
            return;
        };
        s.pending.store(0, Release);
        self.grade = label;
        self.phase = Phase::Listening;
        if keep {
            self.kept.push(template);
            self.outcome = "kept";
            let limit = if self.verified { self.target } else { 32 };
            if self.existing + self.kept.len() as u32 >= limit {
                self.phase = Phase::Completed;
                self.outcome = "completed";
            }
        } else {
            self.discarded += 1;
            self.outcome = "discarded";
        }
    }
    pub fn sample(&mut self, s: &Slot, raw: Sample, hz: i64) -> bool {
        use Phase::*;
        if raw.at < self.unlock {
            return false;
        }
        if self.phase == Countdown {
            self.phase = Listening;
        }
        let y = raw.pad.ry;
        if let Some((at, _)) = self.pending {
            let verdict = s
                .verdict
                .try_lock()
                .ok()
                .and_then(|mut v| v.take())
                .filter(|v| v.0 == at);
            if let Some((_, keep, label)) = verdict {
                self.resolve(s, keep, label);
            } else if y <= -22000 {
                self.resolve(s, false, "Next attempt started".into());
            } else if raw.at - at >= ms_ticks(3500., hz) {
                self.resolve(s, false, "No fresh feedback".into());
            }
        }
        match self.phase {
            Listening if y <= -22000 => {
                self.down = raw;
                self.phase = HoldingDown;
            }
            HoldingDown if y <= -22000 => self.down = raw,
            HoldingDown | SweepingUp => {
                if self.phase == HoldingDown {
                    self.points.clear();
                    self.rose = false;
                    self.phase = SweepingUp;
                    self.points.push(self.down);
                }
                self.rose |= y > -10000;
                if self.rose && y <= -26000
                    || elapsed_ms(raw.at, self.down.at, hz) > 400.
                    || self.points.len() >= 512
                {
                    self.phase = Listening;
                } else {
                    self.points.push(raw);
                    if y >= 26000 {
                        self.phase = HoldingUp;
                        self.up = raw.at;
                    }
                }
            }
            HoldingUp if y < 20000 || elapsed_ms(raw.at, self.up, hz) >= 300. => {
                self.phase = Listening;
                if let Some(template) = self.finish(raw.at, hz) {
                    self.pending = Some((raw.at, template));
                    if self.verified {
                        self.phase = AwaitingFeedback;
                        s.pending.store(raw.at, Release);
                    } else {
                        self.resolve(s, true, String::new());
                    }
                }
            }
            _ => {}
        }
        self.phase == Completed
    }
    pub fn report(&self, done: bool, now: i64, hz: i64) -> Value {
        let completed = self.phase == Phase::Completed;
        let phase = if done && !completed {
            Phase::Idle
        } else {
            self.phase
        };
        let seconds = if done {
            0
        } else {
            (self.unlock - now + hz - 1).max(0) / hz
        };
        let text = match phase {
            Phase::Completed => "Capture complete. Review the recorded strokes.",
            Phase::AwaitingFeedback => "Reading feedback for this attempt.",
            Phase::Countdown => "Get ready to record a stroke.",
            Phase::Idle => "Stroke capture stopped.",
            _ => "Pull the right stick down and flick smoothly up.",
        };
        json!({"active":!done,"finished":done,"completed":completed,"phase":phase,"countdownSeconds":seconds,
            "profileId":self.profile,"count":self.kept.len(),"totalKept":self.existing+self.kept.len() as u32,"targetCount":self.target,
            "discardedCount":self.discarded,"lastOutcome":self.outcome,"lastGrade":self.grade,"maxCount":32,
            "lastDurationMs":self.kept.last().map_or(0.,|t|t.duration_ms),"lastHoldMs":self.kept.last().map_or(0.,|t|t.end_hold_ms),
            "message":text,"templates":self.kept})
    }
}
