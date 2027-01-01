//! Exercise the display payload and its sizing protocol without registering
//! a global caption service, opening an audio source or loading user profiles.
use super::super::{
    SelfMode,
    checks::{chunk, fixture, line},
};
use super::*;
use serde_json::Value;

fn fields(value: &Value, allowed: &[&str]) {
    let object = value.as_object().unwrap();
    assert_eq!(object.len(), allowed.len());
    assert!(allowed.iter().all(|key| object.contains_key(*key)));
}

fn view(manager: &Manager, since: u64) -> Value {
    let data = snapshot(manager, since).unwrap();
    let mut bytes = vec![0xa5; data.len() + 1];
    let mut count = 0;
    // A size query must never expose a partial payload to a small UI buffer.
    unsafe {
        write(&data, bytes.as_mut_ptr(), data.len() - 1, &mut count).unwrap();
        assert_eq!(count, data.len());
        assert!(bytes.iter().all(|b| *b == 0xa5));
        write(&data, bytes.as_mut_ptr(), data.len(), &mut count).unwrap();
    }
    assert_eq!(bytes[count], 0xa5);
    let result: Value = serde_json::from_slice(&bytes[..count]).unwrap();
    fields(
        &result,
        &["status", "stopped", "dropped", "queued", "transcript"],
    );
    let doc = &result["transcript"];
    if !doc.is_null() {
        fields(doc, &["revision", "retained", "lines", "speakers"]);
        assert!(
            doc["retained"]
                .as_array()
                .unwrap()
                .iter()
                .all(Value::is_i64)
        );
        for row in doc["lines"].as_array().unwrap() {
            fields(
                row,
                &[
                    "id",
                    "first",
                    "end",
                    "updated",
                    "utcMs",
                    "inferenceMs",
                    "text",
                    "final",
                    "speaker",
                ],
            );
            assert!(
                row.as_object()
                    .unwrap()
                    .values()
                    .all(|v| !v.is_array() && !v.is_object())
            );
        }
        for speaker in doc["speakers"].as_array().unwrap() {
            fields(speaker, &["id", "name", "hidden", "pinned", "canPin"]);
            assert!(
                speaker
                    .as_object()
                    .unwrap()
                    .values()
                    .all(|v| !v.is_array() && !v.is_object())
            );
        }
    }
    result
}

#[test]
fn queued_pcm_and_pinned_voiceprints_never_join_ui_deltas() {
    let run = fixture(SelfMode::Suppress);
    let manager = Manager {
        id: 1,
        desired: Mutex::new(Desired {
            active: Some(run.clone()),
            closing: false,
        }),
        wake: Condvar::new(),
        transcript: run.transcript.clone(),
    };
    let mut queued = chunk(7, false);
    queued.pcm = Arc::from(vec![0x4242; 16000]);
    let lease = Arc::downgrade(&queued.pcm);
    run.offer(queued);
    let mut vector = [0.; 192];
    vector[31] = 1.;
    run.accept(&chunk(5, true), line(5, true), &vector);
    let first = view(&manager, 0);
    assert_eq!(first["queued"], 1);
    assert!(lease.upgrade().is_some());
    let doc = &first["transcript"];
    let speaker = &doc["speakers"][0];
    assert_eq!(speaker["canPin"], true);
    assert_eq!(speaker["pinned"], false);
    assert!(lock(&manager.transcript).friends().is_empty());
    let id = speaker["id"].as_u64().unwrap() as u32;
    let manage = |action: &str| {
        manager
            .command(Command::Manage {
                action: action.into(),
                id,
                name: String::new(),
                target: 0,
            })
            .unwrap()
    };
    assert!(manage("pin"));
    let pinned = view(&manager, doc["revision"].as_u64().unwrap());
    assert_eq!(pinned["transcript"]["speakers"][0]["pinned"], true);
    let revision = pinned["transcript"]["revision"].as_u64().unwrap();
    assert!(view(&manager, revision)["transcript"].is_null());
    // Only the separate persistence adapter receives the opted-in record.
    let stored = lock(&manager.transcript).friends();
    assert_eq!(stored.len(), 1);
    assert!(stored[0].vector.as_slice() == vector);
    assert!(!pinned.to_string().contains(&stored[0].key));
    assert!(!manage("hide"));
    assert!(
        view(&manager, revision)["transcript"]["retained"]
            .as_array()
            .unwrap()
            .is_empty()
    );
    assert!(manage("pin")); // withdraw consent
    assert!(lock(&manager.transcript).friends().is_empty());
    manager.command(Command::Stop).unwrap();
    assert!(lease.upgrade().is_none());
    manager.command(Command::Reset { friends: vec![] }).unwrap();
    let reset = view(&manager, 0);
    assert_eq!(reset["queued"], 0);
    assert!(
        reset["transcript"]["speakers"]
            .as_array()
            .unwrap()
            .is_empty()
    );
}

#[test]
fn recognition_and_local_output_modes_require_a_new_run() {
    let run = fixture(SelfMode::Ignore);
    let manager = Manager {
        id: 1,
        desired: Mutex::new(Desired {
            active: Some(run.clone()),
            closing: false,
        }),
        wake: Condvar::new(),
        transcript: run.transcript.clone(),
    };
    let original = run.setup.options;
    for options in [
        Options {
            recognition: false,
            ..original
        },
        Options {
            local: SelfMode::You,
            ..original
        },
        Options {
            loopback: true,
            ..original
        },
        Options {
            require_indicator: true,
            ..original
        },
    ] {
        assert!(manager.command(Command::Options { options }).is_err());
    }
    let options = *lock(&run.options);
    assert!(options.recognition && matches!(options.local, SelfMode::Ignore));
    assert!(!options.loopback && !options.require_indicator);
    let mut pending = chunk(11, true);
    pending.local = true;
    run.offer(pending);
    manager.command(Command::Stop).unwrap();
    assert!(run.stopped() && lock(&run.pending).is_empty());
    run.accept(&chunk(11, true), line(11, true), &[1.0]);
    assert!(view(&manager, 0)["transcript"].is_null());
}
