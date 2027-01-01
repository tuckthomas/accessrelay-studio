//! Opt-in offline contract replay. Run the media-engine lib test
//! paired::packaged_replay with --ignored --nocapture --test-threads=1.
//! STUDIO_REPLAY_{PACK,PROFILE,CLIPS,SCRATCH} select a trusted pack.json,
//! synthetic bridge-input.json, diagnostic directory and private work root.
//! Pin the manifest, synthetic input and native DLL with STUDIO_REPLAY_PACK_SHA256,
//! STUDIO_REPLAY_PROFILE_SHA256 and STUDIO_REPLAY_SHA256, respectively.
//! STUDIO_REPLAY_SETTINGS and STUDIO_REPLAY_SETTINGS_SHA256 optionally supply
//! a synthetic {"synthetic":true,"settings":{...}} control preset.
//! Requires ffmpeg and ffprobe. Only aggregates may leave the isolated directory.
use crate::{
    live_v3::*,
    vision::provider::{Observation, Provider},
};
use serde::Serialize;
use serde_json::{Value, json};
use std::{
    env, fs,
    path::{Path, PathBuf},
    time::{SystemTime, UNIX_EPOCH},
};

mod bridge;
mod clips;
mod models;
mod predict;

fn var(key: &str) -> String {
    env::var(format!("STUDIO_REPLAY_{key}"))
        .unwrap_or_else(|_| panic!("missing STUDIO_REPLAY_{key}"))
}
fn path(key: &str) -> PathBuf {
    let p = PathBuf::from(var(key));
    assert!(p.is_absolute());
    p
}

// Restrict comparison to shared fields. For example, v2 has optional
// diagnostics unavailable in v3. Presence and null are distinct. Only
// floating-point values get a tolerance for the legacy decimal round trip.
fn compare(reference: &Value, typed: &Value, field: &str) {
    match (reference, typed) {
        (Value::Object(a), Value::Object(b)) => {
            for (k, new) in b {
                let old = a
                    .get(k)
                    .unwrap_or_else(|| panic!("missing reference field {k}"));
                compare(old, new, k);
            }
        }
        (Value::Array(a), Value::Array(b)) => {
            assert!(a.len() == b.len(), "array length mismatch in {field}");
            for (old, new) in a.iter().zip(b) {
                compare(old, new, field);
            }
        }
        (Value::Number(a), Value::Number(b)) if a.is_f64() && b.is_f64() => {
            assert!(
                (a.as_f64().unwrap() - b.as_f64().unwrap()).abs() <= 1e-9,
                "floating-point mismatch in {field}"
            );
        }
        _ => assert!(reference == typed, "value mismatch in {field}"),
    }
}
fn rect(b: Region) -> Value {
    json!({"left":b.left,"top":b.top,"width":b.width,"height":b.height})
}
fn point(p: Point) -> Value {
    json!({"x":p.x,"y":p.y})
}

struct Pair<'a> {
    old: bridge::Session<'a>,
    live: Provider,
}
impl Pair<'_> {
    fn reset(&mut self, r: Request) {
        assert!(self.old.json(c"reset", &json!({}), None).is_null());
        let reset = Observation::new(Request { op: RESET, ..r });
        assert_eq!(
            self.live
                .observe(&reset)
                .expect("reset rejected")
                .reply
                .flags,
            0
        );
    }
}

struct Replay<'a> {
    predictor: Pair<'a>,
    scene: Pair<'a>,
    tracker: Pair<'a>,
    _roots: [bridge::Session<'a>; 2],
    generation: i64,
    hz: i64,
    label: &'a str,
    coverage: Coverage,
    timing: Timing,
}
#[derive(Default, Serialize)]
struct Coverage {
    frames: usize,
    active: usize,
    acquired: usize,
    clips: usize,
    stale_input: usize,
    gaps: usize,
    stale_generation: usize,
    duplicates: usize,
    resets: usize,
    scene_frames: usize,
    recorded_boxes: usize,
    scene_tracks: usize,
    prior_poses: usize,
    tracking_plans: usize,
    synthetic_text_reads: usize,
    search_regions: usize,
    tracked: usize,
    polygons: usize,
}

#[derive(Default, Serialize)]
struct Timing {
    // These calls use the packaged clock. No elapsed time is replaced.
    reference_processing_ms: f64,
    reference_json_roundtrip_ms: f64,
    studio_observe_ms: f64,
    message_ms_differences: usize,
    limit_ms_differences: usize,
    reference_forecasts: usize,
    studio_forecasts: usize,
    matching_deadlines: usize,
    missing_deadlines: usize,
    differing_deadlines: usize,
    // Archival capture used a different profile and uncompressed pixels.
    archived_acquired: usize,
    archived_acquired_overlap: usize,
    archived_progress_within_001: usize,
    archived_forecasts: usize,
    archived_forecast_overlap: usize,
    archived_deadlines_within_ms: usize,
}

impl<'a> Replay<'a> {
    fn open(
        package: &'a bridge::Package,
        input: &'a Value,
        frame: &clips::Frame<'_>,
        base: &Path,
    ) -> Self {
        let generation = frame.request.generation;
        let hz = frame.hz;
        let settings = &input["settings"];
        let (mut old, a, ta) =
            package.setup(&base.join("reference"), &input["profile"], settings, hz);
        let (mut live, b, tb) =
            package.setup(&base.join("candidate"), &input["profile"], settings, hz);
        assert!(
            a["settings"] == b["settings"] && ta["settings"] == tb["settings"],
            "session settings must match"
        );
        Self {
            predictor: Pair {
                old: old.open(c"$predictor", &a),
                live: live.provider(&b, generation, PREDICT),
            },
            scene: Pair {
                old: old.open(c"$scene", &a),
                live: live.provider(&b, generation, SCENE),
            },
            tracker: Pair {
                old: old.open(c"$tracker", &ta),
                live: live.provider(&tb, generation, TRACK),
            },
            _roots: [old, live],
            generation,
            hz,
            label: input["label"].as_str().unwrap(),
            coverage: Coverage::default(),
            timing: Timing::default(),
        }
    }
    fn observe(&mut self, f: clips::Frame<'_>) {
        assert!(
            f.hz == self.hz && f.request.generation == self.generation,
            "replay needs a single session clock and generation"
        );
        self.predict(&f);
        if !f.people.is_empty() {
            self.models(&f);
        }
        if f.last {
            for service in [&mut self.predictor, &mut self.scene, &mut self.tracker] {
                service.reset(f.request);
                self.coverage.resets += 1;
            }
            self.coverage.clips += 1;
        }
    }
    fn report(&self) {
        let c = &self.coverage;
        let t = &self.timing;
        println!("PROVIDER_REPLAY {}", serde_json::to_string(c).unwrap());
        println!("PROVIDER_TIMING {}", serde_json::to_string(t).unwrap());
        assert!(c.clips > 0 && c.active > 0 && c.acquired > 0 && c.resets == 3 * c.clips);
        assert!(
            c.stale_input == c.clips
                && c.duplicates == c.clips
                && c.gaps == c.clips
                && c.stale_generation == c.clips
        );
        assert!(c.scene_frames > 0 && c.scene_tracks > 0 && c.scene_frames == c.tracking_plans);
        assert!(c.synthetic_text_reads > 0 && c.search_regions > 0 && c.tracked > 0);
        assert!(
            t.matching_deadlines > 0,
            "replay did not exercise paired forecasts"
        );
        assert_eq!(t.differing_deadlines, 0, "deadline value mismatch");
        assert_eq!(
            t.missing_deadlines, 0,
            "forecast availability mismatch under measured clocks"
        );
    }
}

#[test]
#[ignore = "requires pinned native package, private clips, synthetic profile and ffmpeg"]
fn packaged_replay() {
    let input = bridge::inputs();
    let package = bridge::Package::load();
    let nonce = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    let scratch = path("SCRATCH")
        .canonicalize()
        .unwrap()
        .join(format!("provider-{}-{nonce}", std::process::id()));
    fs::create_dir(&scratch).unwrap();
    let mut replay = None;
    clips::replay(|frame| {
        replay
            .get_or_insert_with(|| Replay::open(&package, &input, &frame, &scratch))
            .observe(frame);
    });
    replay.expect("no selected frames").report();
}
