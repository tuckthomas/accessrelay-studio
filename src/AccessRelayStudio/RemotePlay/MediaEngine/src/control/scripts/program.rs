//! The VM never owns device handles or an output route. A worker may only propose
//! a bounded overlay for the sample it received. Lua values never cross a thread.
use super::{
    Code, Inputs, Outcome, Pad, Sample, Sounds, control, control_name, identifier,
    recording::{Overlay, Recording, axis},
};
use mlua::{
    AppDataRefMut, BorrowedStr, ChunkMode, Error, Function, HookTriggers, Lua, LuaOptions, Result,
    StdLib, Table, Thread, ThreadStatus, Value,
};
use std::{collections::HashMap, sync::Arc, time::Instant};

#[cfg(test)]
mod checks;

fn fail(msg: &str) -> Error {
    Error::RuntimeError(msg.into())
}
fn text(v: &Value) -> Result<BorrowedStr<'_>> {
    v.as_string().ok_or_else(|| fail("Expected text"))?.to_str()
}
fn number(v: Value) -> Result<f64> {
    match v {
        Value::Number(n) if n.is_finite() => Ok(n),
        Value::Integer(n) => Ok(n as f64),
        _ => Err(fail("Expected a finite number")),
    }
}
fn key(v: &Value) -> Result<BorrowedStr<'_>> {
    let s = text(v)?;
    if s.is_empty() || s.encode_utf16().take(65).count() > 64 {
        return Err(fail("Invalid state key"));
    }
    Ok(s)
}
fn id(v: &Value) -> Result<u32> {
    control(&text(v)?).ok_or_else(|| fail("Unknown controller input"))
}
fn axis_id(v: &Value) -> Result<usize> {
    axis(&text(v)?).ok_or_else(|| fail("Unknown controller axis"))
}
fn axis_value(p: Pad, i: usize) -> f64 {
    if i >= 4 {
        f64::from([p.lt, p.rt][i - 4]) * 100. / 255.
    } else {
        (f64::from([p.lx, p.ly, p.rx, p.ry][i]) * 100. / 32767.).max(-100.)
    }
}
fn sound(s: &str) -> Option<[u8; 16]> {
    if s.len() != 36 || !s.is_ascii() {
        return None;
    }
    let mut out = [0; 16];
    let mut start = 0;
    for (i, byte) in out.iter_mut().enumerate() {
        if matches!(i, 4 | 6 | 8 | 10) {
            if s.as_bytes()[start] != b'-' {
                return None;
            }
            start += 1;
        }
        let part = &s[start..start + 2];
        if !part.bytes().all(|b| b.is_ascii_hexdigit()) {
            return None;
        }
        *byte = u8::from_str_radix(part, 16).ok()?;
        start += 2;
    }
    (out != [0; 16]).then_some(out)
}

struct Cached {
    duration: i64,
    header: String,
    data: String,
    recording: Arc<Recording>,
}
struct Vm {
    state: HashMap<String, f64>,
    tuning: HashMap<String, f64>,
    signals: Vec<usize>,
    signal_keys: Vec<String>,
    input: Sample,
    readings: Inputs,
    trigger: u32,
    started: i64,
    now: i64,
    wake: i64,
    output: Overlay,
    review: bool,
    sounds: Sounds,
    expected: Option<(String, String)>,
    plugin: bool,
    matched: bool,
    cache: Vec<Cached>,
    replay: Option<(i64, Arc<Recording>)>,
}
impl Vm {
    fn clear(&mut self) {
        self.output = Overlay::default();
        self.matched = false;
        self.plugin = false;
        self.replay = None;
    }
    fn replay(&mut self, duration: i64, head: &str, data: &str) -> Result<Arc<Recording>> {
        if let Some(entry) = self
            .cache
            .iter()
            .find(|r| r.duration == duration && r.header == head && r.data == data)
        {
            return Ok(entry.recording.clone());
        }
        let track = Arc::new(
            Recording::parse(duration, head, data).ok_or_else(|| fail("Invalid replay data"))?,
        );
        if self.cache.len() < 8 {
            self.cache.push(Cached {
                duration,
                header: head.into(),
                data: data.into(),
                recording: track.clone(),
            });
        }
        Ok(track)
    }
}
fn vm(lua: &Lua) -> AppDataRefMut<'_, Vm> {
    lua.app_data_mut::<Vm>().expect("owned script context")
}
fn install(lua: &Lua) -> Result<Table> {
    let api = lua.create_table()?;
    let tuning = lua.create_table()?;
    tuning.set(
        "get",
        lua.create_function(|l, k: Value| {
            vm(l)
                .tuning
                .get(&*text(&k)?)
                .copied()
                .ok_or_else(|| fail("Unknown tuning control"))
        })?,
    )?;
    api.set("tuning", tuning)?;
    let input = lua.create_table()?;
    input.set(
        "down",
        lua.create_function(|l, k: Value| {
            let s = vm(l).input;
            Ok(s.pad.mask(s.held) & id(&k)? != 0)
        })?,
    )?;
    input.set(
        "axis",
        lua.create_function(|l, k: Value| Ok(axis_value(vm(l).input.pad, axis_id(&k)?)))?,
    )?;
    input.set(
        "signal",
        lua.create_function(|l, k: Value| {
            let s = vm(l);
            let key = text(&k)?;
            Ok(s.signal_keys
                .iter()
                .position(|x| x == &*key)
                .and_then(|i| s.signals.get(i))
                .and_then(|&index| s.readings.values.get(index))
                .copied()
                .unwrap_or_default())
        })?,
    )?;
    input.set(
        "trigger",
        lua.create_function(|l, ()| Ok(control_name(vm(l).trigger)))?,
    )?;
    api.set("input", input)?;
    let output = lua.create_table()?;
    output.set(
        "button",
        lua.create_function(|l, (k, v): (Value, Value)| {
            let bit = id(&k)?;
            if bit >= 0x10000 {
                return Err(fail("Expected a controller button"));
            }
            let down = v
                .as_boolean()
                .ok_or_else(|| fail("Expected a boolean button state"))?;
            let mut s = vm(l);
            s.output.channels |= bit;
            if down {
                s.output.pad.press(bit);
            } else {
                s.output.pad.consume(bit);
            }
            Ok(())
        })?,
    )?;
    for (name, raw) in [("axis", false), ("axis_raw", true)] {
        output.set(
            name,
            lua.create_function(move |l, (k, v): (Value, Value)| {
                let i = axis_id(&k)?;
                let n = number(v)?;
                let value = if raw {
                    if n.fract() != 0. || !(-32768.0..=32767.).contains(&n) {
                        return Err(fail("Expected an integer axis value"));
                    }
                    n
                } else {
                    if n < if i >= 4 { 0. } else { -100. } || n > 100. {
                        return Err(fail("Invalid axis percentage"));
                    }
                    (n * (if i >= 4 { 255. } else { 32767. }) / 100.).round_ties_even()
                };
                vm(l)
                    .output
                    .set(i, value as i32)
                    .ok_or_else(|| fail("Invalid raw axis value"))
            })?,
        )?;
    }
    output.set(
        "release",
        lua.create_function(|l, k: Value| {
            let mut s = vm(l);
            if let Some(bit) = control(&text(&k)?).filter(|&x| x < 65536) {
                s.output.channels &= !bit;
            } else {
                s.output.release(axis_id(&k)?);
            }
            Ok(())
        })?,
    )?;
    output.set(
        "clear",
        lua.create_function(|l, ()| {
            vm(l).clear();
            Ok(())
        })?,
    )?;
    output.set(
        "replay",
        lua.create_function(|l, (ms, h, d): (Value, Value, Value)| {
            let n = number(ms)?;
            if !(1.0..=Recording::MAX_DURATION_MS as f64).contains(&n) || n.fract() != 0. {
                return Err(fail("Invalid replay duration"));
            }
            let mut s = vm(l);
            let track = s.replay(n as i64, &text(&h)?, &text(&d)?)?;
            s.replay = Some((s.now, track));
            s.wake = s.now + n as i64;
            Ok(())
        })?,
    )?;
    api.set("output", output)?;
    let action = lua.create_table()?;
    action.set(
        "sound",
        lua.create_function(|l, k: Value| {
            let id = sound(&text(&k)?).ok_or_else(|| fail("Expected a sound ID"))?;
            vm(l).sounds.push(id);
            Ok(())
        })?,
    )?;
    action.set(
        "trigger",
        lua.create_function(|l, (p, k, flag): (Value, Value, Value)| {
            let plugin = text(&p)?;
            let key = text(&k)?;
            if !identifier(&plugin, 60) || !identifier(&key, 60) {
                return Err(fail("Invalid action"));
            }
            let on = match flag {
                Value::Nil => true,
                Value::Boolean(v) => v,
                _ => return Err(fail("Expected true or false")),
            };
            let mut s = vm(l);
            s.plugin = on;
            s.matched = on
                && s.expected
                    .as_ref()
                    .is_some_and(|(p, k)| p == &*plugin && k == &*key);
            Ok(())
        })?,
    )?;
    action.set(
        "unavailable",
        lua.create_function(|_, ()| -> Result<()> {
            Err(fail("Install the missing add-on action"))
        })?,
    )?;
    api.set("action", action)?;
    api.set(
        "wait",
        lua.create_function(|l, v: Value| {
            let n = number(v)?;
            if !(0.0..=10000.).contains(&n) {
                return Err(fail("Invalid wait interval"));
            }
            let mut s = vm(l);
            s.wake = s.now + (n.ceil() as i64).max(1);
            Ok(())
        })?,
    )?;
    api.set(
        "wait_until",
        lua.create_function(|l, v: Value| {
            let n = number(v)?;
            if !(0.0..=60000.).contains(&n) {
                return Err(fail("Invalid wait deadline"));
            }
            let mut s = vm(l);
            s.wake = s.started + n.ceil() as i64;
            Ok(s.wake > s.now)
        })?,
    )?;
    api.set(
        "elapsed",
        lua.create_function(|l, ()| {
            let s = vm(l);
            Ok(s.now - s.started)
        })?,
    )?;
    let shot = lua.create_table()?;
    shot.set(
        "review_last",
        lua.create_function(|l, ()| {
            vm(l).review = true;
            Ok(())
        })?,
    )?;
    api.set("shot", shot)?;
    let state = lua.create_table()?;
    state.set(
        "get",
        lua.create_function(|l, k: Value| {
            Ok(vm(l).state.get(&*key(&k)?).copied().unwrap_or_default())
        })?,
    )?;
    state.set(
        "set",
        lua.create_function(|l, (k, v): (Value, Value)| {
            let k = key(&k)?;
            let value = number(v)?;
            let mut s = vm(l);
            if let Some(slot) = s.state.get_mut(&*k) {
                *slot = value;
            } else {
                if s.state.len() >= 64 {
                    return Err(fail("Too many state values"));
                }
                s.state.insert(k.to_string(), value);
            }
            Ok(())
        })?,
    )?;
    api.set("state", state)?;
    super::environment::install(lua, api)
}
pub struct Program {
    lua: Lua,
    entry: Function,
    thread: Thread,
    running: bool,
    // Preserve sub-microsecond samples from the existing timers for offline
    // measurements. No extra clock reads or ABI fields in the live engine.
    #[cfg(test)]
    last_resume: Option<(std::time::Duration, std::time::Duration, bool)>,
}
impl Program {
    pub fn compile(
        code: Code,
        expected: Option<(String, String)>,
        names: &[String],
    ) -> Result<Self> {
        if code.source.trim().is_empty()
            || code.source.encode_utf16().count() > 524288
            || code.tuning.len() > 32
            || code
                .tuning
                .iter()
                .any(|(k, x)| !identifier(k, 40) || !x.is_finite() || x.abs() > 10000.)
            || code.signals.len() > 32
            || code.constants.len() > 8
        {
            return Err(fail("Invalid controller script"));
        }
        let lua = Lua::new_with(
            StdLib::MATH | StdLib::TABLE | StdLib::COROUTINE,
            LuaOptions::default(),
        )?;
        lua.set_memory_limit(8 << 20)?;
        lua.gc_inc(120, 200, 12);
        let mut state = Vm {
            state: HashMap::with_capacity(64),
            tuning: code.tuning,
            signals: code
                .signals
                .iter()
                .map(|s| names.iter().position(|k| k == s).unwrap_or(usize::MAX))
                .collect(),
            signal_keys: code.signals,
            readings: Inputs::default(),
            input: Sample::default(),
            trigger: 0,
            started: 0,
            now: 0,
            wake: 0,
            output: Overlay::default(),
            review: false,
            sounds: Sounds::default(),
            expected,
            plugin: false,
            matched: false,
            cache: Vec::with_capacity(8),
            replay: None,
        };
        for (duration, header, data) in code.constants {
            let _ = state.replay(duration, &header, &data);
        }
        lua.set_app_data(state);
        let env = install(&lua)?;
        let entry = lua
            .load(&code.source)
            .set_name("controller")
            .set_mode(ChunkMode::Text)
            .set_environment(env)
            .into_function()?;
        let thread = lua.create_thread(entry.clone())?;
        Ok(Self {
            lua,
            entry,
            thread,
            running: false,
            #[cfg(test)]
            last_resume: None,
        })
    }
    pub fn cancel(&mut self, reset: bool) {
        self.running = false;
        let mut s = vm(&self.lua);
        s.clear();
        if reset {
            s.state.clear();
        }
    }
    pub fn plugin(&self) -> bool {
        self.running && vm(&self.lua).plugin
    }
    pub fn start(&mut self, control: u32, ms: i64) -> Result<()> {
        self.cancel(false);
        if self.thread.status() == ThreadStatus::Error {
            self.thread = self.lua.create_thread(self.entry.clone())?;
        } else {
            self.thread.reset(self.entry.clone())?;
        }
        let mut s = vm(&self.lua);
        s.trigger = control;
        s.started = ms;
        s.wake = ms;
        s.review = false;
        s.sounds.count = 0;
        s.sounds.dropped = 0;
        self.running = true;
        Ok(())
    }
    pub fn tick(
        &mut self,
        input: Sample,
        manual: Pad,
        ms: i64,
        signals: Inputs,
        out: &mut Outcome,
    ) -> Result<bool> {
        let resume = {
            let mut s = vm(&self.lua);
            if ms < s.started || ms - s.started >= 60_000 {
                return Err(fail("Script reached 60 seconds"));
            }
            s.now = ms;
            s.readings = signals;
            s.input = input;
            if s.replay
                .as_ref()
                .is_some_and(|(start, r)| ms - *start >= r.duration)
            {
                s.replay = None;
            }
            ms >= s.wake
        };
        if resume {
            let started = Instant::now();
            self.thread
                .set_hook(HookTriggers::new().every_nth_instruction(4000), |_, _| {
                    Err(fail("Script exceeded 4000 instructions without a wait"))
                })?;
            let result = self.thread.resume::<()>(());
            let elapsed = started.elapsed();
            out.lua_us = out
                .lua_us
                .saturating_add(elapsed.as_micros().min(u32::MAX as u128) as u32);
            let gc = Instant::now();
            let _cycle_finished = self.lua.gc_step_kbytes(2)?;
            let step = gc.elapsed();
            out.gc_us = out
                .gc_us
                .saturating_add(step.as_micros().min(u32::MAX as u128) as u32);
            #[cfg(test)]
            {
                self.last_resume = Some((elapsed, step, _cycle_finished));
            }
            let mut s = vm(&self.lua);
            out.review |= std::mem::take(&mut s.review);
            s.sounds.drain_to(&mut out.sounds);
            result?;
            if self.thread.status() == ThreadStatus::Finished {
                s.clear();
                self.running = false;
                out.pad = manual;
                out.virtual_hold = false;
                return Ok(false);
            }
            if self.thread.status() != ThreadStatus::Resumable || s.wake <= ms {
                return Err(fail("Unexpected Lua suspension"));
            }
        }
        let s = vm(&self.lua);
        let base = s.output.apply(manual);
        out.pad = s
            .replay
            .as_ref()
            .map_or(base, |(at, r)| r.at(ms - *at).1.apply(base));
        out.virtual_hold = s.matched;
        Ok(true)
    }
}
