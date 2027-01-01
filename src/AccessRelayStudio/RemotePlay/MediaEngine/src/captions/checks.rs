//! Offline fixtures derived from WindowsVerification/Caption*Checks.cs.
//! No microphone, loopback, user profile, native inference or external service.
use super::*;
use crate::vision::frame::{Frame, Metadata};

pub(super) fn options(local: SelfMode) -> Options {
    Options {
        local,
        loopback: false,
        recognition: true,
        require_indicator: false,
        lead: 250,
        lag: 250,
        hold: 650,
        threshold: 68,
        margin: 10,
    }
}
pub(super) fn fixture(local: SelfMode) -> Arc<Run> {
    let launch = Launch {
        path: Default::default(),
        cwd: Default::default(),
        args: vec![],
        env: Default::default(),
    };
    Run::new(
        Setup {
            options: options(local),
            speech: launch,
            speaker: None,
            vad: None,
            visual: None,
        },
        Arc::default(),
    )
}
pub(super) fn line(id: i64, complete: bool) -> Line {
    Line {
        id,
        first: 100,
        end: 1100,
        updated: 2000,
        utc_ms: 1000,
        inference_ms: 12.0,
        text: "switch".into(),
        complete,
    }
}
pub(super) fn chunk(id: i64, complete: bool) -> Chunk {
    Chunk {
        id,
        epoch: 1,
        first: 100,
        end: 1100,
        pcm: Arc::from([1i16; 32]),
        finalized: Arc::new(AtomicBool::new(complete)),
        complete,
        local: false,
        voiced_ms: 900,
        snr: 20.0,
    }
}
fn last(doc: &Transcript) -> String {
    let value = serde_json::to_value(doc.delta(0)).unwrap();
    value["lines"]
        .as_array()
        .and_then(|rows| rows.last())
        .and_then(|r| r["speaker"].as_str())
        .unwrap_or("")
        .into()
}

#[test]
fn native_identity_and_account_boundary() {
    let mut doc = Transcript::default();
    let mut s = options(SelfMode::Suppress);
    let a = [1.0, 0.0, 0.0];
    let b = [0.0, 1.0, 0.0];
    let c = [0.0, 0.0, 1.0];
    let lit = vec!["North".to_string(), "South".to_string()];
    doc.accept(line(1, true), &s, &[], &a, 900, 20.0, false);
    assert_eq!(last(&doc), "Speaker 1");
    doc.accept(line(2, true), &s, &lit[..1], &a, 900, 20.0, false);
    let updated = serde_json::to_value(doc.delta(0)).unwrap();
    assert_eq!(updated["lines"][0]["speaker"], "North");
    doc.accept(line(3, true), &s, &lit[1..], &b, 900, 20.0, false);
    doc.accept(line(4, true), &s, &lit, &b, 900, 20.0, false);
    assert_eq!(last(&doc), "South");
    doc.accept(line(5, true), &s, &["East".into()], &c, 900, 20.0, false);
    doc.accept(line(6, true), &s, &lit, &c, 900, 20.0, false);
    assert_eq!(last(&doc), "North / South");
    doc.accept(
        line(7, true),
        &s,
        &lit,
        &[0.7071, 0.7071, 0.0],
        900,
        20.0,
        false,
    );
    assert_eq!(last(&doc), "North / South");
    doc.accept(line(8, true), &s, &lit[..1], &b, 900, 20.0, false);
    doc.accept(line(9, true), &s, &[], &b, 900, 20.0, false);
    assert_eq!(last(&doc), "South");
    doc.accept(line(10, true), &s, &["West".into()], &a, 900, 1.0, false);
    let value = serde_json::to_value(doc.delta(0)).unwrap();
    let voices = value["speakers"].as_array().unwrap();
    let id = |name: &str| {
        voices.iter().find(|v| v["name"] == name).unwrap()["id"]
            .as_u64()
            .unwrap() as u32
    };
    assert!(doc.manage("pin", id("West"), "", 0).is_err());
    assert!(doc.manage("rename", id("East"), "[invalid]", 0).is_err());
    doc.manage("rename", id("East"), "Friend", 0).unwrap();
    assert!(doc.manage("pin", id("East"), "", 0).unwrap());
    doc.manage("hide", id("East"), "", 0).unwrap();
    doc.manage("merge", id("West"), "", id("East")).unwrap();
    let prior = last(&doc);
    doc.accept(line(11, true), &s, &["West".into()], &[], 900, 20.0, false);
    assert_eq!(last(&doc), prior);
    let visible = serde_json::to_string(&doc.delta(0)).unwrap();
    assert!(
        !visible.contains("vector") && !visible.contains("pcm") && !visible.contains("embedding")
    );
    let friends = doc.friends();
    assert_eq!(friends.len(), 1);
    assert_eq!(friends[0].name, "Friend");
    doc.reset(friends).unwrap();
    assert_eq!(last(&doc), "");
    doc.accept(line(12, true), &s, &[], &c, 900, 20.0, false);
    assert_eq!(last(&doc), "Friend");
    s.require_indicator = true;
    doc.accept(line(13, true), &s, &[], &a, 900, 20.0, false);
    doc.accept(line(14, true), &s, &lit, &a, 900, 20.0, true);
    assert_eq!(last(&doc), "Friend");
    s.local = SelfMode::You;
    doc.accept(line(15, true), &s, &[], &a, 900, 20.0, true);
    assert_eq!(last(&doc), "You");
    // Changing speaker models discards vectors and aliases.
    doc.reset(vec![]).unwrap();
    assert!(doc.friends().is_empty());
    s.recognition = false;
    s.require_indicator = false;
    doc.accept(line(16, true), &s, &[], &c, 900, 20.0, false);
    assert_eq!(last(&doc), "Speaker");
}

#[test]
fn bounded_history_partial_replacement_and_stale_results() {
    let run = fixture(SelfMode::Suppress);
    for i in 0..32 {
        run.offer(chunk(i, true));
    }
    assert_eq!(lock(&run.pending).len(), 8);
    run.offer(chunk(32, false));
    assert_eq!(run.next().unwrap().id, 24);
    run.offer(chunk(40, false));
    run.offer(chunk(40, true));
    assert_eq!(lock(&run.pending).iter().filter(|x| x.id == 40).count(), 1);
    let mut part = chunk(99, false);
    run.accept(&part, line(99, false), &[]);
    assert_eq!(last(&lock(&run.transcript)), "Speaker");
    run.reset_stream(1);
    assert!(lock(&run.pending).is_empty());
    run.accept(&part, line(99, true), &[]);
    assert_eq!(last(&lock(&run.transcript)), "");
    part.epoch = 2;
    part.finalized.store(true, Release);
    run.accept(&part, line(99, false), &[]);
    assert_eq!(last(&lock(&run.transcript)), "");
    let mut doc = lock(&run.transcript);
    let s = options(SelfMode::Ignore);
    doc.accept(line(100, false), &s, &[], &[], 100, 1.0, false);
    let since = doc.delta(0).unwrap().revision;
    let mut first_turn = line(100, true);
    first_turn.end = 450;
    doc.accept(first_turn, &s, &[], &[], 100, 1.0, false);
    doc.accept(line(100, false), &s, &[], &[], 100, 1.0, false);
    let delta = serde_json::to_value(doc.delta(since)).unwrap();
    assert_eq!(delta["retained"].as_array().unwrap().len(), 1);
    assert_eq!(delta["lines"][0]["final"], true);
    assert_eq!(delta["lines"][0]["end"], 450);
    for id in 101..701 {
        doc.accept(line(id, true), &s, &[], &[], 100, 1.0, false);
    }
    let all = serde_json::to_value(doc.delta(0)).unwrap();
    assert_eq!(all["lines"].as_array().unwrap().len(), 500);
    drop(doc);
    run.stop();
    assert!(run.next().is_none());
}

#[test]
fn capture_time_onset_overlap_lag_hold_and_expiry() {
    let mut t = Timeline::default();
    let mut s = options(SelfMode::Suppress);
    s.lead = 0;
    s.lag = 0;
    s.hold = 0;
    let roster = vec!["North Star".to_string()];
    t.observe(ticks(100), &["North 5tar".into()], &roster);
    assert!(t.names(ticks(60), ticks(110), s).is_empty());
    t.observe(
        ticks(350),
        &["North Stdr".into(), "RiverRun".into()],
        &roster,
    );
    assert_eq!(t.names(ticks(60), ticks(110), s), roster);
    s.lag = 180;
    assert_eq!(t.names(ticks(120), ticks(200), s), roster);
    s.lag = 0;
    t.observe(
        ticks(600),
        &["N0rth Star".into(), "RiverRum".into()],
        &roster,
    );
    t.observe(ticks(590), &[], &roster);
    assert_eq!(
        t.names(ticks(590), ticks(610), s),
        ["North Star", "RiverRun"]
    );
    t.observe(ticks(850), &[], &roster);
    t.observe(ticks(1100), &[], &roster);
    assert!(t.names(ticks(1090), ticks(1110), s).is_empty());
    s.hold = 650;
    assert_eq!(t.names(ticks(1280), ticks(1500), s).len(), 2);
    assert!(t.names(ticks(1501), ticks(1600), s).is_empty());
    t.observe(ticks(12000), &[], &roster);
    assert!(t.names(ticks(350), ticks(650), s).is_empty());
}

fn sample(scale: usize, background: u8, states: &[&str]) -> Frame {
    let width = 280 * scale;
    let height = 40 * states.len() * scale;
    let mut frame = Frame {
        meta: Metadata {
            width,
            height,
            capture: 100,
            epoch: 1,
            sequence: 1,
            ..Default::default()
        },
        pixels: vec![background; width * height * 4],
        ..Default::default()
    };
    for (row, &state) in states.iter().enumerate() {
        let mut set = |x: usize, y: usize, level: u8, red: bool| {
            let i = ((row * 40 * scale + y) * width + x) * 4;
            frame.pixels[i..i + 4].copy_from_slice(&[
                level,
                level,
                if red { 255 } else { level },
                255,
            ]);
        };
        for y in 2 * scale..38 * scale {
            for x in 4 * scale..width - 8 {
                set(x, y, 35, false);
            }
        }
        if state == "empty" {
            continue;
        }
        let h = 20 * scale;
        let right = 24 * scale;
        for y in 0..h {
            let d = (y as f64 / (h - 1) as f64 - 0.5).abs();
            let spread =
                (h as f64 * if d < 0.22 { 0.54 } else { 0.5 - d }).round_ties_even() as usize;
            for x in right - spread..=right {
                set(
                    x,
                    y + 10 * scale,
                    if state == "idle" { 120 } else { 240 },
                    false,
                );
            }
            if d > 0.34 {
                continue;
            }
            let wave = (h as f64 * (0.38 - 1.5 * d * d)).round_ties_even() as usize;
            for i in 0..2 * scale {
                if matches!(state, "active" | "slash") {
                    set(right + wave + i, y + 10 * scale, 240, false);
                }
                if state == "muted" {
                    let offset = (h as f64 * d).round_ties_even() as usize;
                    set(right + h / 3 + i + offset, y + 10 * scale, 240, false);
                    set(right + h / 3 + i - offset, y + 10 * scale, 240, false);
                }
            }
        }
        if state == "slash" {
            for y in 0..h {
                set(right + h / 2 - y, y + 10 * scale, 0, true);
            }
        }
    }
    frame
}

#[test]
fn stacked_icons_muted_rows_and_yield() {
    for background in [8, 240] {
        for scale in [1, 2] {
            let frames = sample(
                scale,
                background,
                &["active", "idle", "active", "muted", "static", "empty"],
            );
            let rows = indicator::rows(&frames, || false);
            assert_eq!(rows.len(), 2);
            assert!(rows[0].top < 10 * scale && rows[1].top > 80 * scale);
            assert!(indicator::rows(&frames, || true).is_empty());
            assert!(
                indicator::rows(
                    &sample(scale, background, &["idle", "muted", "static", "slash"]),
                    || false
                )
                .is_empty()
            );
            let mut reader = crate::vision::pixels::Reader::default();
            assert!(reader.frame(&frames, [0.0, 0.0, 1.0, 0.16]).unwrap());
            assert_eq!(indicator::rows(&reader.crop, || false).len(), 1);
        }
    }
}
