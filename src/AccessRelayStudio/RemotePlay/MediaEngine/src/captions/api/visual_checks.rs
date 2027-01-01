//! Inject timestamped OCR votes into the real document manager without
//! registering a supervisor, opening a capture source or loading a model.
use super::super::{
    SelfMode,
    checks::{chunk, fixture, line},
    ticks,
};
use super::*;
use serde_json::{Value, json};

fn source(generation: u64) -> visual::Source {
    serde_json::from_value(json!({
        "engine": 7, "generation": generation, "window": 0, "pid": 0, "direct": true,
        "provider": 3, "region": [0, 0, 0.25, 0.5], "fallback": [0, 0, 1, 1], "roster": []
    }))
    .unwrap()
}

#[test]
fn replaced_video_source_drops_old_votes_before_late_caption_completion() {
    let run = fixture(SelfMode::Suppress);
    lock(&run.visual).source = Some(source(1));
    let manager = Manager {
        id: 1,
        desired: Mutex::new(Desired {
            active: Some(run.clone()),
            closing: false,
        }),
        wake: Condvar::new(),
        transcript: run.transcript.clone(),
    };
    let votes = |at, names: &[String]| {
        let mut view = lock(&run.visual);
        view.timeline.observe(ticks(at), names, &[]);
        view.timeline.observe(ticks(at + 250), names, &[]);
    };
    let accept = |id, complete, at| {
        let mut c = chunk(id, complete);
        c.first = ticks(at);
        c.end = ticks(at + 400);
        let mut text = line(id, complete);
        text.first = c.first;
        text.end = c.end;
        text.updated = ticks(5000);
        run.accept(&c, text, &[]);
    };
    let doc = || serde_json::from_slice::<Value>(&snapshot(&manager, 0).unwrap()).unwrap();
    let mut options = run.setup.options;
    options.require_indicator = true;
    manager.command(Command::Options { options }).unwrap();
    votes(100, &["North Star".into()]);
    accept(1, true, 100);
    accept(2, false, 100);
    let old = doc();
    assert_eq!(old["transcript"]["lines"][1]["speaker"], "North Star");
    let revision = run.visual_revision.load(Acquire);
    assert!(manager.command(Command::Visual { source: source(0) }).is_err());
    manager.command(Command::Visual { source: source(1) }).unwrap();
    assert_eq!(run.visual_revision.load(Acquire), revision);

    manager.command(Command::Visual { source: source(2) }).unwrap();
    assert_eq!(run.visual_revision.load(Acquire), revision + 1);
    // The previous partial is removed on completion without fresh evidence.
    // Its earlier finalized neighbour must remain unchanged.
    accept(2, true, 100);
    assert_eq!(doc()["transcript"]["retained"], json!([1]));
    votes(3000, &["RiverRun".into(), "StoneFox".into()]);
    accept(3, true, 100);
    accept(4, true, 3000);
    let current = doc();
    assert_eq!(current["transcript"]["retained"], json!([1, 4]));
    assert_eq!(current["transcript"]["lines"][0]["speaker"], "North Star");
    assert_eq!(current["transcript"]["lines"][1]["speaker"], "RiverRun / StoneFox");
    options.require_indicator = false;
    manager.command(Command::Options { options }).unwrap();
    accept(5, true, 100);
    assert_eq!(doc()["transcript"]["lines"][2]["speaker"], "Speaker");
}
