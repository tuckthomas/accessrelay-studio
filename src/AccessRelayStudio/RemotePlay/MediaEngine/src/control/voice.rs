//! Local voice observations cross one short, bounded queue. Only Control can
//! grant a lease or turn an observation into controller output.
use super::{
    CONTROLS, PADDLES, Pad,
    bus::{Command, Port},
    elapsed_ms, ms_ticks,
};
use crate::{d3d12::qpc_now, platform::Handle, speech::acoustic::Template};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    collections::{HashSet, VecDeque},
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicI64, AtomicU32, AtomicU64, AtomicUsize, Ordering::*},
    },
};
const REQUEST: u32 = 0;
const ACTIVE: u32 = 1;
const STOPPED: u32 = 2;
const LIMIT: usize = 8;
const MAX_COMMANDS: usize = 24;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Settings {
    schema_version: u32,
    pub recognizer_id: String,
    pub minimum_rms: f64,
    pub bindings: Vec<Binding>,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(crate) struct Binding {
    id: String,
    name: String,
    pub phrase: String,
    control: u32,
    action: u32,
    duration_ms: u32,
    pub minimum_confidence: f64,
    refractory_ms: u32,
    pub templates: Vec<Template>,
}
impl Settings {
    pub fn valid(&self, learning: bool) -> bool {
        let mut seen = HashSet::new();
        let mut phrases = HashSet::new();
        self.schema_version == 1
            && (0.001..=0.2).contains(&self.minimum_rms)
            && self.recognizer_id.encode_utf16().count() <= 1024
            && !self.recognizer_id.contains('\0')
            && (1..=MAX_COMMANDS).contains(&self.bindings.len())
            && self.bindings.iter().all(|b| {
                b.id.len() == 36
                    && b.id.bytes().enumerate().all(|(i, x)| {
                        if matches!(i, 8 | 13 | 18 | 23) {
                            x == b'-'
                        } else {
                            x.is_ascii_hexdigit()
                        }
                    })
                    && b.id != "00000000-0000-0000-0000-000000000000"
                    && seen.insert(b.id.to_ascii_lowercase())
                    && !b.name.trim().is_empty()
                    && b.name.encode_utf16().count() <= 80
                    && b.phrase.encode_utf16().count() <= 80
                    && !b.phrase.chars().any(char::is_control)
                    && (b.phrase.is_empty()
                        || (b.phrase.trim() == b.phrase && phrases.insert(b.phrase.to_lowercase())))
                    && (learning || !b.phrase.is_empty() || !b.templates.is_empty())
                    && b.control.is_power_of_two()
                    && b.control & !CONTROLS == 0
                    && b.action <= 1
                    && (b.action == 1 || b.control & PADDLES == 0)
                    && (20..=500).contains(&b.duration_ms)
                    && (0.5..=1.).contains(&b.minimum_confidence)
                    && (200..=5000).contains(&b.refractory_ms)
                    && b.templates.len() <= 3
                    && b.templates.iter().all(Template::valid)
            })
    }
    pub fn best(&self, candidate: &Template) -> Option<(usize, f64)> {
        let mut winner = None;
        let mut first = -1.;
        let mut second = -1.;
        for (index, binding) in self.bindings.iter().enumerate() {
            if binding.templates.is_empty() {
                continue;
            }
            let score = binding
                .templates
                .iter()
                .map(|x| candidate.similarity(x))
                .fold(0., f64::max);
            if score > first {
                second = first;
                first = score;
                winner = Some(index);
            } else if score > second {
                second = score;
            }
        }
        let index = winner?;
        (first >= self.bindings[index].minimum_confidence && first - second >= 0.05)
            .then_some((index, first))
    }
}
#[derive(Clone, Copy)]
pub(crate) struct Observation {
    pub index: usize,
    pub confidence: f64,
    pub onset: i64,
    pub end: i64,
    pub recognized: i64,
}
impl Observation {
    fn fresh(&self, now: i64, hz: i64) -> bool {
        self.onset >= 0
            && self.end >= self.onset
            && self.recognized >= self.end
            && now >= self.recognized
            && now - self.end <= hz
            && now - self.recognized <= hz / 4
    }
}
struct Inbox {
    queue: VecDeque<Observation>,
    last: [Option<i64>; MAX_COMMANDS],
}
pub(crate) struct Slot {
    pub key: u64,
    pub sequences: u32,
    port: Weak<Port>,
    epoch: u64,
    generation: i64,
    state: AtomicU32,
    ready: Handle,
    settings: Arc<Settings>,
    inbox: Mutex<Inbox>,
    delivered: AtomicU64,
    rejected: AtomicU64,
    index: AtomicUsize,
    onset: AtomicI64,
    end: AtomicI64,
}
impl Slot {
    fn reserve(
        port: &Arc<Port>,
        epoch: u64,
        key: u64,
        generation: i64,
        settings: Arc<Settings>,
    ) -> Result<Arc<Self>, String> {
        let sequences = settings
            .bindings
            .iter()
            .filter(|b| b.action == 1)
            .fold(0, |bits, b| bits | b.control);
        let slot = Arc::new(Self {
            key,
            sequences,
            port: Arc::downgrade(port),
            epoch,
            generation,
            settings,
            state: AtomicU32::new(REQUEST),
            ready: Handle::event(false).ok_or("Voice control unavailable.")?,
            inbox: Mutex::new(Inbox {
                queue: VecDeque::with_capacity(LIMIT),
                last: [None; MAX_COMMANDS],
            }),
            delivered: AtomicU64::new(0),
            rejected: AtomicU64::new(0),
            index: AtomicUsize::new(usize::MAX),
            onset: AtomicI64::new(0),
            end: AtomicI64::new(0),
        });
        {
            let mut current = port
                .voice
                .lock()
                .map_err(|_| "Voice controls unavailable.")?;
            if current
                .upgrade()
                .is_some_and(|s| s.state.load(Acquire) != STOPPED)
            {
                return Err("Stop voice commands before restarting.".into());
            }
            *current = Arc::downgrade(&slot);
        }
        Ok(slot)
    }
    pub fn claim(
        port: &Arc<Port>,
        epoch: u64,
        key: u64,
        generation: i64,
        settings: Arc<Settings>,
        stopped: impl Fn() -> bool,
    ) -> Result<Arc<Self>, String> {
        let slot = Self::reserve(port, epoch, key, generation, settings)?;
        // Enabling commands revokes any previous automation first. The controller
        // publishes neutral only after it samples the newly selected epoch.
        let started = std::time::Instant::now();
        while !stopped()
            && port.alive()
            && !port.muted.load(Acquire)
            && port.epoch.load(Acquire) == epoch
            && started.elapsed() < std::time::Duration::from_millis(500)
        {
            if port
                .latest
                .lock()
                .is_ok_and(|s| s.epoch == epoch && s.status & (1 << 3) != 0)
            {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        if stopped()
            || port.muted.load(Acquire)
            || !port.send(slot.epoch, qpc_now(), Command::Voice(key))
            || !slot.ready.wait(500)
            || !slot.active()
        {
            slot.cancel();
            return Err("Connect physical input and output, release controls, finish training or navigation, and enable all mapped sequences before listening.".into());
        }
        Ok(slot)
    }
    pub fn cancel(&self) {
        if self.state.swap(STOPPED, AcqRel) != STOPPED {
            self.ready.signal();
            if let Some(port) = self.port.upgrade() {
                port.wake.signal();
            }
        }
    }
    pub fn active(&self) -> bool {
        self.state.load(Acquire) == ACTIVE
            && self.port.upgrade().is_some_and(|p| {
                p.alive() && !p.muted.load(Acquire) && p.epoch.load(Acquire) == self.epoch
            })
    }
    pub fn enqueue(&self, generation: i64, item: Observation, now: i64, hz: i64) -> bool {
        let accepted = (|| {
            let binding = self.settings.bindings.get(item.index)?;
            if generation != self.generation
                || !item.fresh(now, hz)
                || !(binding.minimum_confidence..=1.).contains(&item.confidence)
            {
                return None;
            }
            let mut q = self.inbox.lock().ok()?;
            if !self.active()
                || q.queue.len() >= LIMIT
                || q.last[item.index]
                    .is_some_and(|last| now - last < ms_ticks(binding.refractory_ms as f64, hz))
            {
                return None;
            }
            q.last[item.index] = Some(now);
            q.queue.push_back(item);
            Some(())
        })()
        .is_some();
        if !accepted {
            self.rejected.fetch_add(1, Relaxed);
        }
        accepted
    }
    pub fn status(&self, hz: i64) -> Value {
        let enabled = self.active();
        let index = self.index.load(Acquire);
        let last = self.settings.bindings.get(index);
        json!({"enabled":enabled,"generation":self.generation,"delivered":self.delivered.load(Relaxed),
            "rejected":self.rejected.load(Relaxed),"lastCommand":last.map(|b|&b.name),
            "onsetToHostMs":last.map(|_|elapsed_ms(self.onset.load(Relaxed),0,hz)),
            "endToHostMs":last.map(|_|elapsed_ms(self.end.load(Relaxed),0,hz)),
            "message":if !enabled{"Voice commands stopped."}else if last.is_some(){"Intent composed by host. Timestamps do not measure console receipt."}else{"Listening explicitly enabled."}})
    }
}

pub(crate) struct Voice {
    slot: Arc<Slot>,
    hz: i64,
    pulse: u32,
    until: i64,
    pub external: bool,
}
impl Voice {
    pub fn grant(slot: Arc<Slot>, hz: i64) -> Option<Self> {
        let granted = slot
            .state
            .compare_exchange(REQUEST, ACTIVE, AcqRel, Acquire)
            .is_ok();
        slot.ready.signal();
        granted.then_some(Self {
            slot,
            hz,
            pulse: 0,
            until: 0,
            external: false,
        })
    }
    pub fn active(&self) -> bool {
        self.slot.active()
    }
    pub fn cancel(self) {
        self.slot.cancel();
    }
    pub fn sample(&mut self, now: i64) -> u32 {
        if !self.active() {
            return 0;
        }
        let Some(item) = self
            .slot
            .inbox
            .try_lock()
            .ok()
            .and_then(|mut q| q.queue.pop_front())
        else {
            return 0;
        };
        if !item.fresh(now, self.hz) || !self.active() {
            self.slot.rejected.fetch_add(1, Relaxed);
            return 0;
        }
        let binding = &self.slot.settings.bindings[item.index];
        self.slot.onset.store(now - item.onset, Relaxed);
        self.slot.end.store(now - item.end, Relaxed);
        self.slot.index.store(item.index, Release);
        self.slot.delivered.fetch_add(1, Relaxed);
        if binding.action == 1 {
            self.external = true;
            return binding.control;
        }
        self.pulse = binding.control;
        self.until = now.saturating_add(ms_ticks(binding.duration_ms as f64, self.hz));
        0
    }
    pub fn press(&self, pad: &mut Pad, now: i64) {
        if self.pulse != 0 && now < self.until && self.active() {
            pad.press(self.pulse);
        }
    }
}

#[cfg(test)]
mod checks {
    use super::*;
    use crate::control::LT;
    fn commands() -> Settings {
        Settings {
            schema_version: 1,
            recognizer_id: "local".into(),
            minimum_rms: 0.015,
            bindings: vec![Binding {
                id: "7c54a023-149b-4ea3-a9e6-b60591a9780a".into(),
                name: "Pulse".into(),
                phrase: "left trigger".into(),
                control: LT,
                action: 0,
                duration_ms: 100,
                minimum_confidence: 0.85,
                refractory_ms: 750,
                templates: Vec::new(),
            }],
        }
    }
    fn observation(at: i64) -> Observation {
        Observation {
            index: 0,
            confidence: 0.9,
            onset: at - 500,
            end: at - 125,
            recognized: at,
        }
    }
    #[test]
    fn only_valid_distinct_bindings_and_unambiguous_templates() {
        let mut settings = commands();
        assert!(settings.valid(false));
        let mut analyzer = crate::speech::acoustic::Analyzer::new();
        let value = analyzer.extract(&[4200; 320 * 5]).clone();
        assert!(value.valid());
        settings.bindings[0].templates.push(value.clone());
        assert_eq!(settings.best(&value).unwrap().0, 0);
        let mut second = Binding {
            id: "4e409ce1-3917-4bcf-a4b1-9df4d73112df".into(),
            name: "Other".into(),
            phrase: "LEFT TRIGGER".into(),
            control: 0x1000,
            action: 1,
            duration_ms: 50,
            minimum_confidence: 0.8,
            refractory_ms: 200,
            templates: vec![value.clone()],
        };
        settings.bindings.push(second);
        assert!(!settings.valid(false));
        assert!(settings.best(&value).is_none());
        second = settings.bindings.pop().unwrap();
        second.phrase = "other command".into();
        settings.bindings.push(second);
        assert!(settings.valid(false));
        settings.bindings[1].control = 0x3000;
        assert!(!settings.valid(false));
    }
    #[test]
    fn stale_results_never_replay_and_physical_axes_are_preserved() {
        let (port, _) = Port::create(17).unwrap();
        let slot = Slot::reserve(&port, 1, 123, 29, Arc::new(commands())).unwrap();
        let mut voice = Voice::grant(slot.clone(), 1000).unwrap();
        let good = observation(1200);
        assert!(!slot.enqueue(28, good, 1200, 1000));
        for bad in [
            Observation { index: 1, ..good },
            Observation {
                confidence: f64::NAN,
                ..good
            },
            Observation {
                confidence: 0.84,
                ..good
            },
            Observation {
                recognized: 1201,
                ..good
            },
            Observation { end: 1201, ..good },
            Observation {
                onset: 1076,
                ..good
            },
            Observation {
                onset: 50,
                end: 100,
                ..good
            },
        ] {
            assert!(!slot.enqueue(29, bad, 1200, 1000));
        }
        assert!(slot.enqueue(29, good, 1200, 1000));
        assert!(!slot.enqueue(29, observation(1300), 1300, 1000));
        voice.sample(1451);
        let manual = Pad {
            buttons: 0x1000,
            lt: 10,
            rt: 191,
            lx: -2000,
            ry: 11000,
            ..Default::default()
        };
        let mut pad = manual;
        voice.press(&mut pad, 1451);
        assert_eq!(pad, manual);
        assert!(slot.enqueue(29, observation(1950), 1950, 1000));
        assert_eq!(voice.sample(1951), 0);
        voice.press(&mut pad, 1951);
        assert_eq!(pad, Pad { lt: 255, ..manual });
        pad = manual;
        voice.press(&mut pad, 2051);
        assert_eq!(pad, manual);
        port.revoke();
        assert!(!slot.enqueue(29, observation(3050), 3050, 1000));
        assert!(!voice.active());
    }
    #[test]
    fn queue_caps_at_eight_and_samples_one_action_per_poll() {
        let (port, _) = Port::create(17).unwrap();
        let mut cfg = commands();
        cfg.bindings[0].action = 1;
        let slot = Slot::reserve(&port, 1, 1, 2, Arc::new(cfg)).unwrap();
        let mut voice = Voice::grant(slot.clone(), 1000).unwrap();
        for i in 1..=8 {
            assert!(slot.enqueue(2, observation(i * 1000), i * 1000, 1000));
        }
        assert!(!slot.enqueue(2, observation(9000), 9000, 1000));
        for _ in 0..8 {
            assert_eq!(voice.sample(9010), 0);
        }
        assert!(slot.enqueue(2, observation(9020), 9020, 1000));
        assert_eq!(voice.sample(9021), LT);
        assert_eq!(voice.sample(9022), 0);
        slot.cancel();
        assert!(!slot.enqueue(2, observation(10000), 10000, 1000));
    }
}
