//! Local, in-memory caption fixtures. No tap, audio files or live supervisor.
//! The opt-in test exercises the native speaker host with synthetic noise.
//! ASR text is supplied through the real matching partial-to-final cache.
use super::super::checks::{chunk, fixture, line};
use super::*;
use serde_json::Value;
use std::sync::atomic::Ordering::{Acquire, Relaxed};

fn clip(id: i64, ms: usize) -> Chunk {
    let mut c = chunk(id, true);
    let mut seed = 0x0123_4567_u32;
    c.pcm = (0..ms * 16)
        .map(|i| {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            let sample = ((seed >> 17) as i16) - 16384;
            sample >> ((i / 1200) % 3)
        })
        .collect::<Vec<_>>()
        .into();
    c.end = qpc_now();
    c.first = c.end - ticks(ms as i64);
    c.voiced_ms = ms;
    c
}

fn document(run: &Run) -> Value {
    serde_json::to_value(lock(&run.transcript).delta(0)).unwrap()
}

fn finish(pipeline: &mut Pipeline<'_>, run: &Run, c: &Chunk) {
    pipeline.partial = Some((
        c.id,
        c.end,
        Speech {
            text: "synthetic callout".into(),
            ms: 1.,
        },
    ));
    pipeline.process(run, c, true).unwrap();
}

#[test]
fn late_results_and_missing_indicators_remove_only_the_matching_partial() {
    let run = fixture(SelfMode::Suppress);
    let mut pipeline = Pipeline {
        speech: Resident::new(&run.setup.speech),
        speaker: None,
        partial: None,
    };
    let first = clip(1, 800);
    finish(&mut pipeline, &run, &first);
    for (id, complete, age) in [(2, false, 3001), (3, true, 15001)] {
        run.accept(&chunk(id, false), line(id, false), &[]);
        let mut c = chunk(id, complete);
        c.end = qpc_now() - ticks(age);
        c.first = c.end - ticks(800);
        pipeline.process(&run, &c, true).unwrap();
        assert_eq!(document(&run)["retained"], serde_json::json!([1]));
    }
    assert_eq!(run.dropped.load(Relaxed), 2);
    run.accept(&chunk(4, false), line(4, false), &[]);
    {
        let mut options = lock(&run.options);
        options.require_indicator = true;
        options.lag = 0;
    }
    finish(&mut pipeline, &run, &clip(4, 800));
    assert_eq!(document(&run)["retained"], serde_json::json!([1]));
    assert!(pipeline.speech.child.is_none());
}

#[test]
fn unavailable_speaker_keeps_overlapping_indicators_on_one_final_line() {
    let run = fixture(SelfMode::Suppress);
    let c = clip(8, 900);
    let names = ["North".to_string(), "South".to_string()];
    {
        let mut state = lock(&run.visual);
        state.timeline.observe(c.first, &names, &[]);
        state.timeline.observe(c.first + ticks(250), &names, &[]);
    }
    // The fixture's empty launch cannot open a process.
    let mut pipeline = Pipeline {
        speech: Resident::new(&run.setup.speech),
        speaker: Some(Resident::new(&run.setup.speech)),
        partial: None,
    };
    run.offer(c);
    finish(&mut pipeline, &run, &run.next().unwrap());
    let doc = document(&run);
    assert_eq!(doc["retained"], serde_json::json!([8]));
    assert_eq!(doc["lines"][0]["speaker"], "North / South");
    assert_eq!(doc["lines"][0]["final"], true);
    assert!(
        doc["speakers"]
            .as_array()
            .unwrap()
            .iter()
            .all(|s| s["canPin"] == false)
    );
    assert!(!lock(&run.status)[Lane::Speaker as usize].is_empty());
}

#[test]
fn malformed_or_overlapping_speaker_responses_cannot_create_extra_turns() {
    fn read(words: &[i32]) -> Result<Embedding, String> {
        let bytes = words
            .iter()
            .flat_map(|n| n.to_le_bytes())
            .collect::<Vec<_>>();
        read_embedding(&mut bytes.as_slice(), &[0; 16_000])
    }
    for bad in [
        &[-1][..],
        &[1, 0, 0],
        &[0, 129],
        &[0, 1, 0, 1001, 0],
        &[0, 1, -1, 200, 0],
        &[0, 1, 0, 800, -1],
        &[0, 1, 0, 400],
    ] {
        assert!(read(bad).is_err());
    }
    let overlap = read(&[0, 2, 400, 1000, 1, 0, 461, 0]).unwrap();
    assert_eq!(overlap.turns[0].first, 0);
    assert!(!sequential(&overlap.turns));
    let adjacent = read(&[0, 2, 400, 1000, 1, 0, 460, 0]).unwrap();
    assert!(sequential(&adjacent.turns));
}

fn installed() -> Launch {
    let exe = std::env::current_exe().unwrap();
    let app = exe.parent().unwrap();
    let assets = app.join("Assets/SpeakerDetection");
    let model = assets.join("embedding.onnx");
    let path = app.join("accessrelay_speech_host.exe");
    assert!(path.is_file() && model.is_file() && assets.join("segmentation.onnx").is_file());
    assert!(app.join("SpeakerHost/sherpa-onnx-c-api.dll").is_file());
    assert!(app.join("SpeakerHost/onnxruntime.dll").is_file());
    Launch {
        path,
        cwd: assets,
        args: vec![
            "--studio-speaker-embed-v1".into(),
            model.to_str().unwrap().into(),
        ],
        env: Default::default(),
    }
}

#[test]
#[ignore = "requires isolated native speech host, SpeakerHost runtime and both Assets/SpeakerDetection models"]
fn isolated_speaker_host_normalizes_restarts_and_fences_cancelled_results() {
    let launch = installed();
    let run = fixture(SelfMode::Suppress);
    let mut speaker = Resident::new(&launch);
    speaker.open(|| false).unwrap();
    let embed = |s: &mut Resident<'_>, c: &Chunk, split: bool| {
        s.request(&run, c, Some(split), read_embedding)
            .unwrap()
            .unwrap()
    };
    let short = embed(&mut speaker, &clip(1, 500), true);
    assert!(short.vector.is_empty() && short.turns.is_empty());
    let phrase = clip(2, 1600);
    let a = embed(&mut speaker, &phrase, true);
    let b = embed(&mut speaker, &phrase, false);
    assert!(!a.vector.is_empty() && a.vector.len() == b.vector.len());
    assert!(
        a.vector
            .iter()
            .zip(&b.vector)
            .map(|(x, y)| x * y)
            .sum::<f32>()
            > 0.99
    );
    // The real segmentation path runs, but noise has no expected voices.
    assert!(b.turns.is_empty());
    println!(
        "Synthetic worker response: {} normalized features, {} candidate turns.",
        a.vector.len(),
        a.turns.len()
    );
    speaker.used = Instant::now() - IDLE;
    speaker.unload();
    assert!(speaker.child.is_none());

    let mut pipeline = Pipeline {
        speech: Resident::new(&run.setup.speech),
        speaker: Some(speaker),
        partial: None,
    };
    run.offer(clip(3, 1600));
    finish(&mut pipeline, &run, &run.next().unwrap());
    assert_eq!(document(&run)["lines"][0]["speaker"], "Speaker 1");
    assert!(lock(&run.transcript).friends().is_empty());

    // A zero-length frame is invalid for the speaker protocol. Only this
    // private child exits; the next call uses audio-only attribution until
    // the resident handle has been retired, then reopens on the next phrase.
    let worker = pipeline.speaker.as_mut().unwrap().child.as_mut().unwrap();
    let failure = worker.request(
        REQUEST,
        || false,
        |input, output| {
            input
                .write_all(&0_u32.to_le_bytes())
                .and_then(|_| input.flush())
                .map_err(|_| "Cannot send test frame.")?;
            number(output)
        },
    );
    assert!(failure.is_err() && !worker.alive());
    for id in [4, 5] {
        run.offer(clip(id, 1600));
        finish(&mut pipeline, &run, &run.next().unwrap());
        let fallback = id == 4;
        assert_eq!(pipeline.speaker.as_ref().unwrap().child.is_none(), fallback);
        assert_eq!(
            lock(&run.status)[Lane::Speaker as usize].is_empty(),
            !fallback
        );
        assert_eq!(
            document(&run)["lines"][id as usize - 3]["speaker"],
            if fallback { "Speaker" } else { "Speaker 1" }
        );
    }
    let doc = document(&run);
    assert_eq!(doc["retained"], serde_json::json!([3, 4, 5]));
    assert_eq!(doc["speakers"].as_array().unwrap().len(), 1);

    // Move to a new stream between receiving a real response and returning
    // it to the caller. The worker's cancellation gate must win that race.
    let worker = pipeline.speaker.as_mut().unwrap().child.as_mut().unwrap();
    let old = clip(6, 1600);
    let epoch = old.epoch;
    let pcm = old.pcm.clone();
    let changed = run.clone();
    run.offer(clip(7, 800));
    let late = worker.request(
        REQUEST,
        || !run.current(epoch),
        move |input, output| {
            send(input, &pcm, Some(false)).map_err(|_| "Cannot send test audio.")?;
            let sample = read_embedding(output, &pcm)?;
            if sample.vector.is_empty() {
                return Err("Missing embedding.".into());
            }
            changed.reset_stream(1);
            Ok(sample.vector.len())
        },
    );
    assert!(late.is_err() && !worker.alive());
    assert_eq!(run.epoch.load(Acquire), epoch + 1);
    assert!(lock(&run.pending).is_empty());
    run.accept(&old, line(old.id, true), &a.vector);
    assert_eq!(document(&run)["revision"], doc["revision"]);
    assert!(lock(&run.transcript).friends().is_empty());
}
