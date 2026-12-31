//! Voice identity stays on the native side. Only the explicit, account-protected
//! friends command can export a vector. A UI poll reads resolved display names.
use super::{Options, SelfMode};
use serde::{Deserialize, Serialize};
use std::{
    collections::VecDeque,
    time::{SystemTime, UNIX_EPOCH},
};

const VOICES: usize = 128;
const HISTORY: usize = 500;
const MAX_DIM: usize = 4096;

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Friend {
    pub key: String,
    pub name: String,
    pub vector: Vec<f32>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Speaker<'a> {
    id: u32,
    name: &'a str,
    hidden: bool,
    pinned: bool,
    can_pin: bool,
}

struct Voice {
    id: u32,
    name: String,
    keys: Vec<String>,
    anonymous: bool,
    hidden: bool,
    pinned: bool,
    vector: Vec<f32>,
}

impl Voice {
    fn learn(&mut self, sample: &[f32], threshold: f64) {
        if self.pinned {
            return;
        }
        if self.vector.is_empty() {
            self.vector.extend_from_slice(sample);
            return;
        }
        if self.vector.len() != sample.len() || dot(&self.vector, sample) < threshold.max(0.60) {
            return;
        }
        for (v, x) in self.vector.iter_mut().zip(sample) {
            *v = 0.85 * *v + 0.15 * x;
        }
        let norm = dot(&self.vector, &self.vector).sqrt() as f32;
        for v in &mut self.vector {
            *v /= norm;
        }
    }
}

fn dot(a: &[f32], b: &[f32]) -> f64 {
    a.iter()
        .zip(b)
        .map(|(x, y)| f64::from(*x) * f64::from(*y))
        .sum()
}

fn name_valid(name: &str) -> bool {
    !name.trim().is_empty()
        && name.encode_utf16().count() <= 48
        && !name
            .chars()
            .any(|c| c.is_control() || matches!(c, '[' | ']'))
}

fn valid_vector(sample: &[f32]) -> bool {
    if !(1..=MAX_DIM).contains(&sample.len()) {
        return false;
    }
    let length = dot(sample, sample);
    length > 0.95 && length < 1.05
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Line {
    pub id: i64,
    pub first: i64,
    pub end: i64,
    pub updated: i64,
    pub utc_ms: i64,
    pub inference_ms: f64,
    pub text: String,
    #[serde(rename = "final")]
    pub complete: bool,
}

struct Record {
    line: Line,
    voices: Vec<u32>,
    you: bool,
    revision: u64,
}

#[derive(Serialize)]
struct Resolved<'a> {
    #[serde(flatten)]
    line: &'a Line,
    speaker: String,
}

#[derive(Serialize)]
pub(super) struct Delta<'a> {
    pub revision: u64,
    retained: Vec<i64>,
    lines: Vec<Resolved<'a>>,
    speakers: Vec<Speaker<'a>>,
}

#[derive(Default)]
pub(super) struct Transcript {
    voices: Vec<Voice>,
    history: VecDeque<Record>,
    next: u32,
    anonymous: u32,
    revision: u64,
}

impl Transcript {
    pub fn reset(&mut self, friends: Vec<Friend>) -> Result<(), &'static str> {
        if friends.len() > VOICES
            || friends.iter().any(|f| {
                f.key.trim().is_empty()
                    || f.key.len() > 256
                    || !name_valid(&f.name)
                    || !valid_vector(&f.vector)
            })
        {
            return Err("Saved voice profiles could not be loaded.");
        }
        self.history.clear();
        self.voices.clear();
        self.anonymous = 0;
        self.revision += 1;
        for f in friends {
            let id = self.new_voice(f.key, f.name, false);
            let voice = self.voice_mut(id);
            voice.vector = f.vector;
            voice.pinned = true;
        }
        Ok(())
    }

    pub fn friends(&self) -> Vec<Friend> {
        self.voices
            .iter()
            .filter(|v| v.pinned)
            .map(|v| Friend {
                key: v.keys[0].clone(),
                name: v.name.clone(),
                vector: v.vector.clone(),
            })
            .collect()
    }

    fn new_voice(&mut self, key: String, name: String, anonymous: bool) -> u32 {
        self.next += 1;
        self.voices.push(Voice {
            id: self.next,
            keys: vec![key],
            name,
            anonymous,
            hidden: false,
            pinned: false,
            vector: Vec::new(),
        });
        self.next
    }

    // Internal IDs in records are updated before a speaker is removed.
    fn voice_mut(&mut self, id: u32) -> &mut Voice {
        self.voices
            .iter_mut()
            .find(|v| v.id == id)
            .expect("live voice")
    }
    fn voice(&self, id: u32) -> &Voice {
        self.voices.iter().find(|v| v.id == id).expect("live voice")
    }

    fn replace(&mut self, from: u32, to: u32, manual: bool) {
        let source = self.voices.remove(
            self.voices
                .iter()
                .position(|v| v.id == from)
                .expect("live source"),
        );
        let target = self.voice_mut(to);
        if target.vector.is_empty() {
            target.vector = source.vector;
        }
        target.pinned |= source.pinned;
        if manual && !source.anonymous {
            for key in source.keys {
                if target.keys.len() < VOICES && !target.keys.contains(&key) {
                    target.keys.push(key);
                }
            }
            target.anonymous = false;
        }
        for row in &mut self.history {
            if row.voices.contains(&from) {
                if row.voices.contains(&to) {
                    row.voices.retain(|id| *id != from);
                } else {
                    for id in &mut row.voices {
                        if *id == from {
                            *id = to;
                        }
                    }
                }
                row.revision = self.revision;
            }
        }
    }

    pub fn manage(
        &mut self,
        action: &str,
        id: u32,
        name: &str,
        target: u32,
    ) -> Result<bool, &'static str> {
        if !self.voices.iter().any(|v| v.id == id) {
            return Err("Select a session speaker.");
        }
        self.revision += 1;
        let pinned = self.voice(id).pinned;
        let dirty = match action {
            "rename" => {
                let name = name.trim();
                if !name_valid(name) {
                    return Err("Enter a display name of up to 48 characters.");
                }
                self.voice_mut(id).name = name.into();
                pinned
            }
            "hide" => {
                let v = self.voice_mut(id);
                v.hidden = !v.hidden;
                false
            }
            "pin" => {
                let v = self.voice_mut(id);
                if v.vector.is_empty() {
                    return Err("Wait for a clear voice sample.");
                }
                v.pinned = !v.pinned;
                true
            }
            "merge" => {
                if target == id || !self.voices.iter().any(|v| v.id == target) {
                    return Err("Choose another speaker.");
                }
                self.replace(id, target, true);
                pinned || self.voice(target).pinned
            }
            _ => return Err("Unknown speaker action."),
        };
        for row in &mut self.history {
            if row.voices.contains(&id) {
                row.revision = self.revision;
            }
        }
        Ok(dirty)
    }

    pub fn discard(&mut self, id: Option<i64>) {
        let before = self.history.len();
        self.history
            .retain(|row| row.line.complete || id.is_some_and(|n| n != row.line.id));
        if before != self.history.len() {
            self.revision += 1;
        }
    }

    fn identify(&mut self, ids: &mut Vec<u32>, sample: &[f32], settings: &Options) {
        let mut top = None;
        let mut best = f64::NEG_INFINITY;
        let mut second = f64::NEG_INFINITY;
        for voice in &self.voices {
            if voice.vector.len() != sample.len() || (ids.len() > 1 && !ids.contains(&voice.id)) {
                continue;
            }
            let score = dot(sample, &voice.vector);
            if score > best {
                second = best;
                best = score;
                top = Some(voice.id);
            } else if score > second {
                second = score;
            }
        }
        let threshold = f64::from(settings.threshold) / 100.0;
        let matched = top
            .filter(|_| best >= threshold && best - second >= f64::from(settings.margin) / 100.0);
        if ids.len() == 1 {
            let target = ids[0];
            if let Some(source) = matched.filter(|v| *v != target) {
                // A named profile must never train on a conflicting person's sample.
                if !self.voice(source).anonymous {
                    return;
                }
                if self.voice(target).vector.is_empty() {
                    self.replace(source, target, false);
                }
            }
            self.voice_mut(target).learn(sample, threshold);
        } else if let Some(id) = matched {
            if ids.is_empty() && self.voice(id).anonymous {
                self.voice_mut(id).learn(sample, threshold);
            }
            ids.clear();
            ids.push(id);
        } else if ids.is_empty() && self.voices.len() < VOICES && best < threshold {
            let name = loop {
                self.anonymous += 1;
                let candidate = format!("Speaker {}", self.anonymous);
                if !self.voices.iter().any(|v| v.name == candidate) {
                    break candidate;
                }
            };
            // Local opaque key, stable if the user elects to pin this identity.
            let stamp = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos();
            let id = self.new_voice(format!("{stamp:x}-{:x}", self.next + 1), name, true);
            self.voice_mut(id).vector = sample.to_vec();
            ids.push(id);
        }
    }

    pub fn accept(
        &mut self,
        line: Line,
        settings: &Options,
        lit: &[String],
        sample: &[f32],
        voiced_ms: usize,
        snr: f64,
        local: bool,
    ) {
        if self.history.iter().any(|r| {
            r.line.id == line.id && (r.line.complete || (!line.complete && r.line.end > line.end))
        }) {
            return;
        }
        self.discard(Some(line.id));
        let you = local && settings.local == SelfMode::You;
        if line.text.is_empty()
            || (local && settings.local == SelfMode::Suppress)
            || (!you && settings.require_indicator && lit.is_empty())
        {
            return;
        }
        self.revision += 1;
        let mut ids = Vec::new();
        if !you {
            for name in lit.iter().filter(|s| name_valid(s)).take(8) {
                let key = name.to_lowercase();
                if let Some(v) = self
                    .voices
                    .iter()
                    .find(|v| !v.anonymous && v.keys.iter().any(|k| k.to_lowercase() == key))
                {
                    if !ids.contains(&v.id) {
                        ids.push(v.id);
                    }
                } else if self.voices.len() < VOICES {
                    ids.push(self.new_voice(name.clone(), name.clone(), false));
                }
            }
            if settings.recognition
                && line.complete
                && voiced_ms >= 650
                && snr >= 8.0
                && valid_vector(sample)
            {
                self.identify(&mut ids, sample, settings);
            }
        }
        if ids.iter().any(|id| self.voice(*id).hidden) {
            return;
        }
        if self.history.len() >= HISTORY {
            self.history.pop_front();
        }
        self.history.push_back(Record {
            line,
            voices: ids,
            you,
            revision: self.revision,
        });
    }

    pub fn delta(&self, since: u64) -> Option<Delta<'_>> {
        if since == self.revision {
            return None;
        }
        let mut retained = Vec::with_capacity(self.history.len());
        let mut lines = Vec::new();
        for r in &self.history {
            if r.voices.iter().any(|id| self.voice(*id).hidden) {
                continue;
            }
            retained.push(r.line.id);
            if since >= r.revision {
                continue;
            }
            let speaker = if r.you {
                "You".to_string()
            } else if r.voices.is_empty() {
                "Speaker".to_string()
            } else {
                r.voices
                    .iter()
                    .map(|id| self.voice(*id).name.as_str())
                    .collect::<Vec<_>>()
                    .join(" / ")
            };
            lines.push(Resolved {
                line: &r.line,
                speaker,
            });
        }
        let speakers = self
            .voices
            .iter()
            .map(|v| Speaker {
                id: v.id,
                name: &v.name,
                hidden: v.hidden,
                pinned: v.pinned,
                can_pin: !v.vector.is_empty(),
            })
            .collect();
        Some(Delta {
            revision: self.revision,
            retained,
            lines,
            speakers,
        })
    }
}
