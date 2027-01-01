//! Script programs are compiled when a profile is loaded, off the output thread.
//! The same state machine handles hardware samples and device-free rehearsal.
pub(crate) mod actions;
mod environment;
#[cfg(test)]
mod parity;
mod program;
pub(crate) mod recording;
mod worker;
use super::{CONTROLS, Pad, input::Sample};
use crate::engine::{Error, invalid};
use program::Program;
use recording::Recording;
use serde::Deserialize;
use std::collections::HashMap;
#[cfg(test)]
use worker::OutcomeStatus;
pub(crate) use worker::{Bridge, Telemetry};

const KEYS: [(&str, u32); 20] = [
    ("SmallLeft", 0x40000),
    ("SmallRight", 0x80000),
    ("LargeLeft", 0x100000),
    ("LargeRight", 0x200000),
    ("DPadUp", 1),
    ("DPadDown", 2),
    ("DPadLeft", 4),
    ("DPadRight", 8),
    ("Menu", 16),
    ("View", 32),
    ("LeftStick", 64),
    ("RightStick", 128),
    ("LeftBumper", 256),
    ("RightBumper", 512),
    ("A", 4096),
    ("B", 8192),
    ("X", 16384),
    ("Y", 32768),
    ("LeftTrigger", 65536),
    ("RightTrigger", 131072),
];
fn control(key: &str) -> Option<u32> {
    KEYS.iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(key))
        .map(|x| x.1)
}
fn control_name(key: u32) -> &'static str {
    KEYS.iter().find(|x| x.1 == key).map_or("", |x| x.0)
}
fn identifier(s: &str, max: usize) -> bool {
    !s.is_empty()
        && s.len() <= max
        && s.bytes().enumerate().all(|(i, b)| {
            b.is_ascii_lowercase() || b.is_ascii_digit() || i > 0 && matches!(b, b'.' | b'_' | b'-')
        })
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Code {
    source: String,
    tuning: HashMap<String, f64>,
    signals: Vec<String>,
    constants: Vec<(i64, String, String)>,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Binding {
    control: u32,
    kind: u32,
    consume: bool,
    index: usize,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Step {
    duration: i64,
    x: Option<i16>,
    y: i16,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Plan {
    primary: Vec<Step>,
    alternate: Vec<Step>,
}
impl Plan {
    fn steps(&self, late: bool) -> &[Step] {
        if late { &self.alternate } else { &self.primary }
    }
    fn valid(&self) -> bool {
        !self.primary.is_empty()
            && [&self.primary, &self.alternate]
                .into_iter()
                .all(|v| v.len() <= 64 && v.iter().all(|s| (1..=10000).contains(&s.duration)))
    }
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Profile {
    enabled: bool,
    bindings: Vec<Binding>,
    plans: Vec<Plan>,
    recordings: Vec<Recording>,
    scripts: Vec<Code>,
    signals: Vec<String>,
    action: Option<(String, String)>,
}
#[derive(Default, Clone, Copy)]
#[repr(C)]
pub struct Inputs {
    pub values: [f64; 32],
}
#[derive(Default, Clone, Copy)]
#[repr(C)]
pub struct Tick {
    pub ms: i64,
    pub input: Sample,
    pub manual: Pad,
    pub external: u32,
    pub flags: u32,
    pub signals: Inputs,
}
const CLAIM: u32 = 1;
const RESET: u32 = 2;
const DISABLED: u32 = 4;
const STOP_EXTERNAL: u32 = 8;
pub(crate) const CALIBRATING: u32 = 16;
// The VM can resume an old coroutine and start a second one in a single poll.
// Keep their cue order without allocating, blocking or changing the C layout.
const CUE_LIMIT: usize = crate::speech::board::MAX_QUEUE;
#[derive(Clone, Copy)]
pub(crate) struct Sounds {
    ids: [[u8; 16]; CUE_LIMIT],
    count: usize,
    pub dropped: u32,
}
impl Default for Sounds {
    fn default() -> Self {
        Self {
            ids: [[0; 16]; CUE_LIMIT],
            count: 0,
            dropped: 0,
        }
    }
}
impl Sounds {
    pub fn ids(&self) -> &[[u8; 16]] {
        &self.ids[..self.count]
    }
    fn push(&mut self, id: [u8; 16]) {
        if self.count == CUE_LIMIT {
            self.dropped = self.dropped.saturating_add(1);
        } else {
            self.ids[self.count] = id;
            self.count += 1;
        }
    }
    fn drain_to(&mut self, target: &mut Self) {
        for &id in self.ids() {
            target.push(id);
        }
        target.dropped = target.dropped.saturating_add(self.dropped);
        self.count = 0;
        self.dropped = 0;
    }
}
#[derive(Clone, Copy, Default)]
pub(crate) struct Outcome {
    pub pad: Pad,
    pub control: u32,
    pub kind: u32,
    pub phase: u32,
    pub elapsed: i64,
    pub duration: i64,
    pub alternate: bool,
    pub virtual_hold: bool,
    pub review: bool,
    pub completed: u32,
    pub failed: u32,
    pub sounds: Sounds,
    pub lua_us: u32,
    pub gc_us: u32,
    pub external: bool,
}
#[derive(Clone, Copy)]
struct Run {
    slot: usize,
    late: bool,
    started: i64,
    external: bool,
    total: i64,
}
pub(crate) struct Scripts {
    pub(super) enabled: bool,
    bindings: Vec<Binding>,
    plans: Vec<Plan>,
    recordings: Vec<Recording>,
    scripts: Vec<Program>,
    pub consume: u32,
    previous: Option<u32>,
    initial: bool,
    alternate: bool,
    active: Option<Run>,
}
impl Scripts {
    pub fn decode(data: &[u8]) -> Result<Self, Error> {
        if !(1..=64 << 20).contains(&data.len()) {
            return Err(invalid("script document length"));
        }
        let cfg: Profile = serde_json::from_slice(data).map_err(|_| invalid("script profile"))?;
        if cfg.bindings.len() > 20
            || cfg.recordings.len() > 8
            || cfg.plans.len() > 20
            || cfg.scripts.len() > 32
            || cfg.signals.len() > 32
            || cfg.signals.iter().any(|s| s.is_empty() || s.len() > 128)
            || cfg
                .action
                .as_ref()
                .is_some_and(|(p, k)| !identifier(p, 60) || !identifier(k, 60))
            || !cfg.recordings.iter().all(Recording::valid)
            || !cfg.plans.iter().all(Plan::valid)
        {
            return Err(invalid("script settings"));
        }
        let mut bindings = cfg.bindings;
        bindings.sort_by_key(|b| KEYS.iter().position(|x| x.1 == b.control));
        let mut mask = 0;
        let mut consume = 0;
        for b in &bindings {
            if b.control.count_ones() != 1
                || b.control & !CONTROLS != 0
                || b.control & mask != 0
                || b.index
                    >= match b.kind {
                        1..=4 => cfg.plans.len(),
                        5 => cfg.recordings.len(),
                        6 => cfg.scripts.len(),
                        _ => 0,
                    }
            {
                return Err(invalid("script binding"));
            }
            mask |= b.control;
            if b.consume {
                consume |= b.control;
            }
        }
        let mut scripts = Vec::with_capacity(cfg.scripts.len());
        for code in cfg.scripts {
            scripts.push(
                Program::compile(code, cfg.action.clone(), &cfg.signals)
                    .map_err(|_| invalid("Lua source or settings"))?,
            );
        }
        Ok(Self {
            enabled: cfg.enabled,
            plans: cfg.plans,
            bindings,
            recordings: cfg.recordings,
            scripts,
            previous: None,
            initial: true,
            consume,
            alternate: false,
            active: None,
        })
    }
    pub fn conflict(&self, button: u32) -> bool {
        self.bindings.iter().any(|b| b.control == button)
    }
    pub fn empty(&self) -> bool {
        self.bindings.is_empty()
    }
    fn cancel(&mut self) {
        if let Some(active) = self.active.take() {
            let binding = &self.bindings[active.slot];
            if binding.kind == 6 {
                self.scripts[binding.index].cancel(false);
            }
        }
    }
    fn reset(&mut self, initial: bool) {
        self.active = None;
        for p in &mut self.scripts {
            p.cancel(true);
        }
        self.previous = None;
        self.initial = initial;
        self.alternate = false;
    }
    fn start(&mut self, slot: usize, ms: i64, external: bool) -> bool {
        self.cancel();
        let b = &self.bindings[slot];
        let mut late = false;
        let total = match b.kind {
            6 => {
                if self.scripts[b.index].start(b.control, ms).is_err() {
                    return false;
                }
                0
            }
            5 => self.recordings[b.index].duration,
            _ => {
                let p = &self.plans[b.index];
                late = self.alternate && !p.alternate.is_empty();
                p.steps(late).iter().map(|s| s.duration).sum()
            }
        };
        self.active = Some(Run {
            slot,
            late,
            started: ms,
            external,
            total,
        });
        true
    }
    fn lua(&mut self, t: &Tick, manual: Pad, out: &mut Outcome) {
        let Some(active) = self.active else {
            return;
        };
        let b = &self.bindings[active.slot];
        if b.kind != 6 {
            return;
        }
        out.kind = 6;
        out.elapsed = t.ms - active.started;
        match self.scripts[b.index].tick(t.input, manual, t.ms, t.signals, out) {
            Ok(true) => {
                out.control = b.control;
                out.external = active.external;
            }
            Ok(false) => {
                out.completed = b.control;
                out.control = 0;
                self.active = None;
            }
            Err(_) => {
                out.failed = b.control;
                out.pad = manual;
                out.virtual_hold = false;
                out.control = 0;
                self.scripts[b.index].cancel(false);
                self.active = None;
            }
        }
    }
    pub fn tick(&mut self, t: Tick) -> Outcome {
        let mut out = Outcome::default();
        if t.input.connected == 0 {
            self.reset(false);
            return out;
        }
        let enabled = t.flags & DISABLED == 0;
        if self.enabled != enabled || t.flags & RESET != 0 {
            self.reset(enabled);
            self.enabled = enabled;
        }
        if t.flags & STOP_EXTERNAL != 0 && self.active.is_some_and(|a| a.external) {
            self.cancel();
        }
        let pressed = t.input.pad.mask(t.input.held);
        let mut rising = self.previous.map_or(0, |last| pressed & !last);
        if self.initial || self.previous.is_some() {
            rising |= Pad::default().mask(t.input.taps);
        }
        self.initial = false;
        self.previous = Some(pressed);
        let external = rising == 0 && t.external != 0;
        if external {
            rising = t.external;
        }
        let mut base = t.manual;
        out.pad = base;
        if !enabled {
            return out;
        }
        base.consume(self.consume);
        out.pad = base;
        let action = self.active.is_some_and(|run| {
            let b = &self.bindings[run.slot];
            b.kind == 6 && self.scripts[b.index].plugin()
        });
        if t.flags & CLAIM != 0 && !action && t.flags & CALIBRATING == 0 {
            self.cancel();
            return out;
        }
        if let Some(run) = self.active
            && run.total > 0
            && t.ms - run.started >= run.total
        {
            let b = &self.bindings[run.slot];
            if b.kind != 5 && !self.plans[b.index].alternate.is_empty() {
                self.alternate = !run.late;
            }
            self.active = None;
        }
        // Resume an old coroutine before evaluating a simultaneous new press.
        self.lua(&t, base, &mut out);
        if let Some(slot) = self.bindings.iter().enumerate().find_map(|(i, b)| {
            (b.control & rising != 0 && self.active.is_none_or(|a| a.slot != i)).then_some(i)
        }) {
            out.control = 0;
            out.virtual_hold = false;
            out.pad = base;
            out.completed = 0;
            out.failed = 0;
            out.external = false;
            if !self.start(slot, t.ms, external) {
                out.failed = self.bindings[slot].control;
                return out;
            }
            self.lua(&t, base, &mut out);
        }
        let Some(active) = self.active else {
            return out;
        };
        let b = &self.bindings[active.slot];
        out.kind = b.kind;
        out.control = b.control;
        out.external = active.external;
        out.alternate = active.late;
        out.elapsed = (t.ms - active.started).max(0);
        out.duration = active.total;
        if b.kind == 5 {
            let (i, o) = self.recordings[b.index].at(out.elapsed);
            out.phase = i as u32;
            out.pad = o.apply(base);
        } else if b.kind != 6 {
            let mut boundary = 0;
            for (i, step) in self.plans[b.index].steps(active.late).iter().enumerate() {
                boundary += step.duration;
                if out.elapsed < boundary {
                    out.phase = i as u32;
                    out.pad.ry = step.y;
                    out.pad.rx = step.x.unwrap_or(base.rx);
                    break;
                }
            }
        }
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn profile(source: &str) -> Scripts {
        let cfg = serde_json::json!({"enabled":true,"bindings":[{"control":4096,"kind":6,"consume":true,"index":0}],
            "scripts":[{"source":source,"tuning":{},"signals":[],"constants":[]}],"plans":[],
            "recordings":[],"signals":[],"action":["pack","press"]});
        Scripts::decode(&serde_json::to_vec(&cfg).unwrap()).unwrap()
    }
    fn input(ms: i64, button: bool) -> Tick {
        let pad = Pad {
            buttons: if button { 0x1000 } else { 0 },
            lx: 25,
            ..Default::default()
        };
        Tick {
            ms,
            input: Sample {
                connected: 1,
                pad,
                ..Default::default()
            },
            manual: pad,
            ..Default::default()
        }
    }
    #[test]
    fn inactive_recordings_use_the_full_capture_limit() {
        let decode = |duration: i64| {
            let cfg = serde_json::json!({
                "enabled": false, "bindings": [], "plans": [], "scripts": [], "signals": [],
                "recordings": [{"duration":duration,"channels":4096,"frames":[
                    {"ms":0,"buttons":4096,"lt":0,"rt":0,"lx":0,"ly":0,"rx":0,"ry":0}
                ]}]
            });
            Scripts::decode(&serde_json::to_vec(&cfg).unwrap())
        };
        assert!(decode(10_001).is_ok());
        assert!(decode(15_000).is_ok());
        assert!(decode(15_001).is_err());
    }
    #[test]
    fn replay_can_use_the_last_millisecond_without_extending_wait() {
        let mut scripts = profile("output.replay(15000,'RightY','0,12\\n14999,-42')");
        scripts.tick(input(0, false));
        assert_eq!(scripts.tick(input(4, true)).pad.ry, 12);
        assert_eq!(scripts.tick(input(15_003, false)).pad.ry, -42);
        assert_eq!(scripts.tick(input(15_004, false)).completed, 4096);
        for source in ["output.replay(15001,'RightY','0,1')", "wait(10001)"] {
            let mut scripts = profile(source);
            scripts.tick(input(0, false));
            assert_eq!(scripts.tick(input(4, true)).failed, 4096);
        }
    }
    #[test]
    fn sandbox_cannot_open_files_load_code_or_run_past_a_budget() {
        for source in [
            "os.execute('')",
            "load('')",
            "io.open('')",
            "require('io')",
            "debug.getinfo(1)",
            "while true do end",
            "output.axis('LeftX',0/0)",
            "output.button('A',1)",
        ] {
            let mut scripts = profile(source);
            scripts.tick(input(0, false));
            let row = scripts.tick(input(4, true));
            assert_ne!(row.failed, 0);
            assert_eq!(row.control, 0);
            assert_eq!(row.pad, input(4, false).manual);
        }
    }
    #[test]
    fn completion_before_trigger_and_disconnect_reset() {
        let mut scripts = profile(
            "local n=state.get('n')+1 state.set('n',n) output.axis_raw('RightY',n) wait(8)",
        );
        scripts.tick(input(0, false));
        assert_eq!(scripts.tick(input(4, true)).pad.ry, 1);
        scripts.tick(input(8, false));
        assert_eq!(scripts.tick(input(12, true)).pad.ry, 2);
        assert_eq!(scripts.tick(Tick::default()).pad, Pad::default());
        scripts.tick(input(16, false));
        assert_eq!(scripts.tick(input(20, true)).pad.ry, 1);
    }
    #[test]
    fn trigger_and_channels_clear_on_return() {
        let mut scripts = profile(
            "action.trigger('pack','press') shot.review_last() output.axis('RightY',-100) wait(4)",
        );
        scripts.tick(input(0, false));
        let a = scripts.tick(input(4, true));
        assert!(a.virtual_hold && a.review);
        assert_eq!(a.pad.ry, -32767);
        let b = scripts.tick(input(8, true));
        assert!(!b.virtual_hold && !b.review);
        assert_eq!(b.pad.ry, 0);
        assert_eq!(b.completed, 4096);
    }
}
