//! Opt in from an isolated test process. Keep the reports and MP4s on M:
//! for independent demux, frame counts and software decode after the test.
use super::*;
use crate::{
    clock::FrameTiming,
    control::{Pad, bus::Evidence, input::Sample, scheduler::Receipt},
    live_v3::{CONNECTED, Poll, Reply},
    platform::{Apartment, Library},
    video::Picture,
    vision::{
        frame::{Frame, Metadata},
        model::{Display, Models},
    },
};
use access_relay_transport::rtp::AccessUnit;
use std::{
    ffi::{CString, c_char, c_void},
    ptr::null_mut,
};

const BARS: &[u8] = include_bytes!("../../../../WindowsVerification/Fixtures/bars-320x180.h264");

fn setting(name: &str) -> PathBuf {
    let path = PathBuf::from(std::env::var_os(name).unwrap_or_else(|| panic!("Set {name}")));
    assert!(
        path.is_absolute()
            && matches!(path.components().next(), Some(Component::Prefix(p))
        if matches!(p.kind(), Prefix::Disk(b'M' | b'm'))),
        "{name} must be on M:"
    );
    path
}

fn initialize(bin: &Path, root: &Path) -> Library {
    // Studio normally initializes GStreamer. In isolation, disable discovery
    // of device plugins and explicitly load only the four file/mux plugins.
    // All environment settings belong to the launcher, never the test.
    let empty = setting("GST_PLUGIN_SYSTEM_PATH_1_0");
    assert_eq!(setting("GST_PLUGIN_PATH_1_0"), empty);
    directory(&empty).unwrap();
    assert!(fs::read_dir(empty).unwrap().next().is_none());
    let registry = setting("GST_REGISTRY_1_0");
    assert_eq!(registry.parent(), Some(root));
    assert!(!registry.exists());
    for key in ["GST_REGISTRY_FORK", "GST_REGISTRY_UPDATE"] {
        assert_eq!(std::env::var(key).as_deref(), Ok("no"));
    }
    let gst = Library::bundled(&bin.join("gstreamer-1.0-0.dll")).expect("GStreamer core");
    type P = *mut c_void;
    type Init = unsafe extern "C" fn(*mut i32, *mut *mut *mut c_char, *mut P) -> i32;
    type Load = unsafe extern "C" fn(*const c_char, *mut P) -> P;
    type Unref = unsafe extern "C" fn(P);
    let init: Init = unsafe { gst.proc(c"gst_init_check") }.unwrap();
    let load: Load = unsafe { gst.proc(c"gst_plugin_load_file") }.unwrap();
    let unref: Unref = unsafe { gst.proc(c"gst_object_unref") }.unwrap();
    assert_ne!(unsafe { init(null_mut(), null_mut(), null_mut()) }, 0);
    let plugins = bin.parent().unwrap().join("lib/gstreamer-1.0");
    for name in [
        "gstcoreelements.dll",
        "gstapp.dll",
        "gstvideoparsersbad.dll",
        "gstisomp4.dll",
    ] {
        let path = CString::new(plugins.join(name).to_str().unwrap()).unwrap();
        let plugin = unsafe { load(path.as_ptr(), null_mut()) };
        assert!(!plugin.is_null(), "Cannot load {name}");
        unsafe { unref(plugin) };
    }
    gst
}

fn start(root: &Path, bin: &Path, name: &str, mode: u32) -> (Arc<Job>, tap::Guard, tap::Inlet) {
    let (port, _) = Port::create(7).unwrap();
    let window = name == "missing-encoder";
    let job = Arc::new(Job {
        cfg: Config {
            ticket: 9,
            mode,
            id: name.into(),
            root: root.into(),
            created: "2020-01-01T00:00:00Z".into(),
            gst: bin.into(),
            // This flag only selects the pixel tap. No window is opened.
            hwnd: if window { 1 } else { 0 },
            pid: 0,
            title: "Synthetic bars".into(),
            encoding: "copy".into(),
            plugin: None,
            context: serde_json::json!({"fixture":"bars-320x180"}),
            duration_ms: 0,
            bytes: 0,
        },
        manual: None,
        start: qpc_now() - 6 * qpc_frequency(),
        source: (!window).then(|| Arc::new(State::default())),
        capture: (mode == CLIPS).then(|| Capture::new(port.clone(), None, false, false).unwrap()),
        port,
        stop: AtomicBool::new(false),
        counts: Default::default(),
        status: Default::default(),
    });
    fs::create_dir(job.cfg.folder()).unwrap();
    let (sink, rx) = tap::open(&job);
    let slot = index(mode).unwrap();
    let mut guard = job.port.recordings.attach(slot, &sink).unwrap();
    if let Some(source) = &job.source {
        guard.link(&source.recordings, slot, &sink).unwrap();
    }
    (job, guard, rx)
}

fn finish(job: &Job, rx: tap::Inlet) -> (Status, String) {
    job.pause();
    let mut status = Status::default();
    let result = if job.cfg.mode == GAME {
        game::write(job, rx, &mut status)
    } else {
        diagnostic::write(job, rx, &mut status)
    };
    job.finish(status, result);
    assert_eq!(job.counts.queued.load(Relaxed), 0);
    assert_eq!(job.counts.memory.load(Relaxed), 0);
    job.status.lock().unwrap().clone()
}

fn report(job: &Job, file: &str) -> Value {
    serde_json::from_slice(&fs::read(job.cfg.folder().join(file)).unwrap()).unwrap()
}

fn movie(job: &Job, file: &str) -> u64 {
    let path = job.cfg.folder().join(file);
    assert!(!path.with_extension("mp4.tmp").exists());
    let data = fs::read(path).unwrap();
    assert_eq!(&data[4..8], b"ftyp");
    assert!(data.windows(4).any(|v| v == b"moov"));
    assert!(data.windows(4).any(|v| v == b"mdat"));
    data.len() as u64
}

fn timing(job: &Job, i: i64) -> FrameTiming {
    FrameTiming {
        epoch: 1,
        sequence: (i + 1) as u64,
        pts_ns: i * 1_000_000_000 / 60,
        exit_qpc: job.start + i * qpc_frequency() / 60,
        ..Default::default()
    }
}

fn packet(job: &Job, timing: FrameTiming) {
    let now = Instant::now();
    let picture = Arc::new(Picture {
        au: AccessUnit {
            timestamp: (timing.sequence * 1500) as u32,
            first_packet: now,
            marker_received: now,
            completed: now,
            annex_b: BARS.to_vec(),
            idr: true,
            discontinuity: false,
        },
        timing,
    });
    job.source
        .as_ref()
        .unwrap()
        .recordings
        .packet(&picture, timing.sequence);
}

fn frame(job: &Job, display: &Display, evidence: &Evidence, t: FrameTiming) {
    let frame = Arc::new(Frame {
        meta: Metadata {
            epoch: t.epoch,
            sequence: t.sequence as i64,
            capture: t.exit_qpc,
            pts: Some(t.pts_ns),
            width: 320,
            height: 180,
            timing: t,
            ..Default::default()
        },
        pixels: if job.cfg.hwnd != 0 {
            vec![0; 320 * 180 * 4]
        } else {
            vec![]
        },
        ..Default::default()
    });
    let reply = Reply {
        generation: job.port.generation as i64,
        token: evidence.context.token,
        sequence: t.sequence as i64,
        capture: t.exit_qpc,
        ..Default::default()
    };
    job.port.recordings.frame(
        job.capture.as_ref().unwrap(),
        display,
        &frame,
        evidence,
        &reply,
        None,
        &[],
        t.exit_qpc + 2,
        100,
        true,
        true,
        true,
    );
}

fn whole_game(root: &Path, bin: &Path) {
    let (job, _guard, rx) = start(root, bin, "game", GAME);
    for i in 0..24 {
        let t = timing(&job, i);
        packet(&job, t);
        if i == 5 {
            let sample = Sample {
                at: t.exit_qpc,
                connected: 1,
                pad: Pad {
                    buttons: 0x1000,
                    ..Default::default()
                },
                held: 1,
                ..Default::default()
            };
            let sent = Pad {
                buttons: 0x2000,
                ..Default::default()
            };
            job.port
                .recordings
                .input(sample, sent, true, false, sample.at, true);
        }
    }
    let (s, reason) = finish(&job, rx);
    assert_eq!(s.phase, 3, "{reason}");
    assert_eq!((s.saved, s.missed, s.inputs_lost), (24, 0, 0));
    let manifest = report(&job, "recording.json");
    assert_eq!(manifest["finished"], true);
    assert_eq!(manifest["failed"], false);
    assert_eq!(manifest["startTicks"], job.start);
    let segment = &manifest["segments"][0];
    assert_eq!(segment["complete"], true);
    assert_eq!(segment["frames"], 24);
    assert_eq!(segment["width"], 320);
    assert_eq!(segment["height"], 180);
    assert_eq!(segment["file"], "game.mp4");
    movie(&job, "game.mp4");
    let frames = fs::read_to_string(job.cfg.folder().join("frames.csv")).unwrap();
    assert_eq!(frames.lines().count(), 25);
    for (i, row) in frames.lines().skip(1).enumerate() {
        let t = timing(&job, i as i64);
        let fields: Vec<_> = row.split(',').collect();
        assert_eq!(fields[0], i.to_string());
        assert_eq!(fields[2], t.exit_qpc.to_string());
        assert_eq!(fields[3], t.pts_ns.to_string());
        assert_eq!(&fields[5..], &["1", "game.mp4"]);
    }
    let controls = fs::read_to_string(job.cfg.folder().join("controller.csv")).unwrap();
    assert_eq!(controls.lines().count(), 2);
    let fields: Vec<_> = controls.lines().nth(1).unwrap().split(',').collect();
    assert_eq!(fields[1], timing(&job, 5).exit_qpc.to_string());
    assert_eq!(&fields[3..6], &["1", "1", "4096"]);
    assert_eq!(&fields[12..14], &["1", "8192"]);
}

fn overlapping_clips(root: &Path, bin: &Path) {
    let (job, _guard, rx) = start(root, bin, "clips", CLIPS);
    let taps = &job.port.recordings;
    let display = Display::new(&mut Models::default(), false, true, false);
    let mut evidence = Evidence {
        epoch: 2,
        ..Default::default()
    };
    evidence.context.flags = CONNECTED;
    for i in 0..340 {
        let t = timing(&job, i);
        if i == 18 || i == 99 {
            let at = t.exit_qpc;
            evidence.context.trigger_at = at;
            evidence.context.token = i;
            evidence.context.trigger_raw_lx = -123;
            evidence.context.trigger_lx = 456;
            evidence.history = vec![
                Poll {
                    at: job.start - 1,
                    ..Default::default()
                },
                Poll {
                    at: at - 4,
                    x: 72,
                    ..Default::default()
                },
            ];
            taps.trigger(&evidence);
            taps.receipt(
                evidence.epoch,
                Receipt {
                    generation: job.port.generation,
                    token: i as u64,
                    press: at,
                    start: at,
                    completed: at + 5,
                    accepted: true,
                    ..Default::default()
                },
            );
        }
        packet(&job, t);
        frame(&job, &display, &evidence, t);
        taps.decision(t.exit_qpc, i % 2 == 0);
    }
    // The writer has not drained anything. All 340 packet/frame/decision
    // triples and both trigger/receipt pairs fit, the next packet does not.
    assert_eq!(job.counts.queued.load(Relaxed), 1024);
    packet(&job, timing(&job, 340));
    assert_eq!(job.counts.packets.load(Relaxed), 1);
    let (s, reason) = finish(&job, rx);
    assert_eq!(s.phase, 3, "{reason}");
    assert_eq!((s.clips, s.observed, s.saved, s.missed), (2, 340, 340, 0));
    let doc = report(&job, "diagnostic.json");
    assert_eq!(doc["finalized"], true);
    assert_eq!(doc["failed"], false);
    assert_eq!(doc["lostPackets"], 1);
    assert_eq!(doc["lostMetadata"], 0);
    assert_eq!(doc["storedFrames"], 340);
    assert_eq!(doc["droppedFrames"], 0);
    assert_eq!(doc["clips"].as_array().unwrap().len(), 2);
    let mut bytes = 0;
    for (slot, press) in [18, 99].into_iter().enumerate() {
        let at = timing(&job, press).exit_qpc;
        let name = format!("shot-{:05}", slot + 1);
        let shot = report(&job, &format!("{name}.json"));
        assert_eq!(doc["clips"][slot], shot["shot"]);
        assert_eq!(shot["shot"]["pressTicks"], at);
        assert_eq!(shot["shot"]["number"], slot + 1);
        assert_eq!(shot["shot"]["skippedFrames"], 0);
        assert_eq!(shot["shot"]["videoFrames"], 259);
        assert_eq!(shot["shot"]["video"], format!("{name}.mp4"));
        assert_eq!(shot["videoStartTicks"], timing(&job, press - 18).exit_qpc);
        assert_eq!(shot["trigger"]["timestamp"], at);
        assert_eq!(shot["trigger"]["leftX"], -123);
        assert_eq!(shot["trigger"]["composedLeftX"], 456);
        let history = shot["trigger"]["movementHistory"].as_array().unwrap();
        assert_eq!(history.len(), 1);
        assert_eq!(history[0]["timestamp"], at - 4);
        assert_eq!(history[0]["composedLeftX"], 72);
        assert_eq!(shot["attempt"]["shotToken"], press);
        assert_eq!(shot["attempt"]["acceptedForLocalHandoff"], true);
        let frames = shot["frames"].as_array().unwrap();
        assert_eq!(frames.len(), 259);
        for (offset, row) in frames.iter().enumerate() {
            let i = press - 18 + offset as i64;
            let expected = timing(&job, i);
            assert_eq!(row["sequence"], expected.sequence);
            assert_eq!(row["captureTicks"], expected.exit_qpc);
            assert_eq!(row["sourcePtsNs"], expected.pts_ns);
            assert_eq!(row["completedTicks"], expected.exit_qpc + 2);
            assert_eq!(row["capturePipeline"]["exit"], expected.exit_qpc);
            assert_eq!(row["predictionAcknowledged"], true);
            assert_eq!(row["predictionAccepted"], i % 2 == 0);
            assert_eq!(row["imageStatus"], "encoded");
        }
        bytes += movie(&job, &format!("{name}.mp4"));
    }
    assert_eq!(doc["compressedBytes"], bytes);
}

fn encoder_failure(root: &Path) {
    // A valid CPU frame reaches the window encoder, but both startup attempts
    // fail before touching any hardware because this runtime is absent.
    let (job, _guard, rx) = start(root, &root.join("absent"), "missing-encoder", CLIPS);
    let display = Display::new(&mut Models::default(), false, true, false);
    frame(&job, &display, &Evidence::default(), timing(&job, 1));
    let (s, error) = finish(&job, rx);
    assert_eq!((s.phase, s.observed, s.saved), (4, 1, 0));
    assert!(error.contains("Missing recording component"), "{error}");
    let report = report(&job, "diagnostic.json");
    assert_eq!(report["finalized"], true);
    assert_eq!(report["failed"], true);
    assert_eq!(report["message"], error);
    assert!(report["clips"].as_array().unwrap().is_empty());
}

#[test]
#[ignore = "standalone only, requires a private M: recording root and isolated GStreamer environment"]
fn synthetic_h264_round_trip() {
    let base = setting("ACCESSRELAY_RECORDING_TEST_ROOT");
    directory(&base).unwrap();
    assert!(available(&base).unwrap() > RESERVE + (64 << 20));
    let bin = setting("ACCESSRELAY_RECORDING_GST_BIN");
    let _apartment = Apartment::mta().unwrap();
    let _gst = initialize(&bin, &base);
    let root = base.join(format!("roundtrip-{}-{}", std::process::id(), qpc_now()));
    fs::create_dir(&root).unwrap();
    println!("Recording evidence retained at {}", root.display());
    whole_game(&root, &bin);
    overlapping_clips(&root, &bin);
    encoder_failure(&root);
}
