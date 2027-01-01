//! The same checked-in examples run through the isolated Windows verifier.
//! No engine session, device ownership, signal provider or soundboard is opened.
use super::*;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Corpus {
    duration_ms: i64,
    events: Vec<Event>,
    cases: Vec<Case>,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Event {
    time_ms: i64,
    input: State,
    connected: Option<bool>,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Case {
    name: String,
    source: String,
    probes: Vec<Probe>,
}
#[derive(Default, Deserialize)]
#[serde(default, rename_all = "camelCase", deny_unknown_fields)]
struct Probe {
    time_ms: i64,
    output: State,
    active: bool,
    completed: bool,
    failed: bool,
    review: bool,
    hold: bool,
    sounds: Vec<String>,
}
#[derive(Default, Deserialize)]
#[serde(default, rename_all = "camelCase", deny_unknown_fields)]
struct State {
    buttons: u16,
    left_trigger: u8,
    right_trigger: u8,
    left_x: i16,
    left_y: i16,
    right_x: i16,
    right_y: i16,
}
impl State {
    fn pad(&self) -> Pad {
        Pad {
            buttons: self.buttons,
            lt: self.left_trigger,
            rt: self.right_trigger,
            lx: self.left_x,
            ly: self.left_y,
            rx: self.right_x,
            ry: self.right_y,
        }
    }
}
const A: u32 = 0x1000;

fn profile(source: &str) -> Scripts {
    let doc = serde_json::json!({
        "enabled": true,
        "bindings": [{"control":A,"consume":false,"kind":6,"index":0}],
        "scripts": [{"source":source,"tuning":{},"signals":[],"constants":[]}],
        "plans": [], "recordings": [], "signals": [], "action": ["fixture","pulse"]
    });
    Scripts::decode(&serde_json::to_vec(&doc).unwrap()).unwrap()
}
fn input(ms: i64, pad: Pad, connected: bool) -> Tick {
    Tick {
        ms,
        input: Sample {
            at: ms * 10_000,
            connected: u8::from(connected),
            pad,
            ..Default::default()
        },
        manual: pad,
        ..Default::default()
    }
}
#[test]
#[ignore = "opt-in shared Lua rehearsal corpus"]
fn shared_lua_rehearsal() {
    let corpus: Corpus = serde_json::from_str(include_str!(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/../../WindowsVerification/Fixtures/lua-parity.json"
    )))
    .unwrap();
    assert_eq!(corpus.events.first().unwrap().time_ms, 0);
    assert!(corpus.events.windows(2).all(|w| w[0].time_ms < w[1].time_ms));
    assert!(!corpus.cases.is_empty());
    for case in corpus.cases {
        let mut scripts = profile(&case.source);
        let mut probes = case.probes.iter().peekable();
        assert!(!case.probes.is_empty());
        for ms in (0..=corpus.duration_ms).step_by(4) {
            let i = corpus.events.partition_point(|e| e.time_ms <= ms) - 1;
            let event = &corpus.events[i];
            let row = scripts.tick(input(ms, event.input.pad(), event.connected.unwrap_or(true)));
            let tag = format!("{} at {ms} ms", case.name);
            let Some(p) = probes.next_if(|probe| probe.time_ms == ms) else {
                assert_eq!(row.failed, 0, "{tag}");
                continue;
            };
            assert_eq!(row.pad, p.output.pad(), "{tag}");
            assert_eq!(row.control, u32::from(p.active) * A, "{tag}");
            assert_eq!(row.completed, u32::from(p.completed) * A, "{tag}");
            assert_eq!(row.failed, u32::from(p.failed) * A, "{tag}");
            assert_eq!(row.review, p.review, "{tag}");
            assert_eq!(row.virtual_hold, p.hold, "{tag}");
            let expected: Vec<_> = p.sounds.iter().map(|id| {
                u128::from_str_radix(&id.replace('-', ""), 16).unwrap().to_be_bytes()
            }).collect();
            assert_eq!(row.sounds.ids(), expected.as_slice(), "{tag}");
            assert_eq!(row.sounds.dropped, 0, "{tag}");
            if p.failed {
                break;
            }
        }
        assert!(probes.next().is_none(), "unreached probe in {}", case.name);
        let manual = Pad { buttons: 0x2000, lx: 1234, ly: -2345, ..Default::default() };
        let mut stopped = input(corpus.duration_ms + 4, manual, true);
        stopped.flags = DISABLED;
        assert_eq!(scripts.tick(stopped).pad, manual);
        assert_eq!(scripts.tick(input(stopped.ms + 4, manual, false)).pad, Pad::default());
    }
}

#[test]
fn multiple_cues_keep_order_and_count_overflow_without_replaying() {
    let mut scripts = profile(
        "action.sound('00112233-4455-6677-8899-aabbccddeeff') \
         for i=1,65 do action.sound('fedcba98-7654-3210-ffee-ddccbbaa9988') end wait(8)",
    );
    scripts.tick(input(0, Pad::default(), true));
    let down = Pad { buttons: A as u16, ..Default::default() };
    let row = scripts.tick(input(4, down, true));
    let ids = row.sounds.ids();
    assert_eq!(ids.len(), CUE_LIMIT);
    assert_eq!(ids[0], 0x00112233445566778899aabbccddeeff_u128.to_be_bytes());
    let second = 0xfedcba9876543210ffeeddccbbaa9988_u128.to_be_bytes();
    assert!(ids[1..].iter().all(|id| *id == second));
    assert_eq!(row.sounds.dropped, 2);
    assert_eq!(OutcomeStatus::from(row).sound, second);
    let next = scripts.tick(input(8, down, true));
    assert!(next.sounds.ids().is_empty());
    assert_eq!(next.sounds.dropped, 0);
}

#[test]
fn old_completion_and_new_trigger_share_one_ordered_cue_batch() {
    let mut scripts = profile(
        "action.sound('11111111-1111-1111-1111-111111111111') wait(8) \
         action.sound('22222222-2222-2222-2222-222222222222')",
    );
    let down = Pad { buttons: A as u16, ..Default::default() };
    scripts.tick(input(0, Pad::default(), true));
    scripts.tick(input(4, down, true));
    scripts.tick(input(8, Pad::default(), true));
    let row = scripts.tick(input(12, down, true));
    assert_eq!(row.sounds.ids(), &[[0x22; 16], [0x11; 16]]);
    assert_eq!(row.control, A);
}
