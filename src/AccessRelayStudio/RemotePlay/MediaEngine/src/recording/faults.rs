//! Offline writer checks. The opt-in cases need a private, existing M: folder
//! in ACCESSRELAY_RECORDING_TEST_ROOT. No camera, encoder, input or network.
use super::*;
use crate::{
    control::bus::Evidence,
    live_v3::Reply,
    vision::{
        frame::{Frame, Metadata},
        model::{Display, Models},
    },
};
use flate2::read::GzDecoder;
use std::{io::Read, sync::mpsc};

fn job(mode: u32, root: PathBuf, bytes: u64) -> Arc<Job> {
    let (port, _) = Port::create(7).unwrap();
    let start = qpc_now() - qpc_frequency() / 20;
    let prefix = if mode == GAME { "game" } else { "diagnostic" };
    Arc::new(Job {
        cfg: Config {
            ticket: 9,
            mode,
            id: format!("{prefix}-fixture-{}-{start}", std::process::id()),
            gst: root.join("missing-encoder"),
            root,
            created: "2020-01-01T00:00:00Z".into(),
            hwnd: 0,
            pid: 0,
            title: "Synthetic".into(),
            encoding: "copy".into(),
            plugin: None,
            context: Value::Null,
            duration_ms: 0,
            bytes,
        },
        manual: None,
        start,
        source: (mode == GAME).then(|| Arc::new(State::default())),
        capture: (mode == IMAGES).then(|| Capture::new(port.clone(), None, false, false).unwrap()),
        port,
        stop: AtomicBool::new(false),
        counts: Default::default(),
        status: Default::default(),
    })
}

fn offer(job: &Job, sequence: i64) -> Arc<Frame> {
    let at = job.start + sequence * 10;
    let frame = Arc::new(Frame {
        meta: Metadata {
            width: 2,
            height: 2,
            epoch: 5,
            sequence,
            capture: at,
            compositor: Some(at - 1),
            pts: Some(1_000 * sequence),
            ..Default::default()
        },
        pixels: vec![sequence as u8; 16],
        ..Default::default()
    });
    let capture = job.capture.as_ref().unwrap();
    let display = Display::new(&mut Models::default(), false, true, false);
    job.port.recordings.frame(
        capture,
        &display,
        &frame,
        &Evidence::default(),
        &Reply::default(),
        None,
        &[],
        at + 2,
        125,
        true,
        true,
        true,
    );
    job.port.recordings.decision(at, sequence % 2 != 0);
    frame
}

#[test]
fn disabled_and_paused_taps_do_not_retain_frames_or_count_evidence() {
    let job = job(IMAGES, PathBuf::new(), 0);
    let (sink, rx) = tap::open(&job);
    let taps = &job.port.recordings;
    let capture = job.capture.as_ref().unwrap();
    let inactive = || {
        assert!(!taps.pixels());
        assert!(!taps.training());
        assert_eq!(taps.diagnostic_ticket(capture, job.start), 0);
        assert_eq!(Arc::strong_count(&offer(&job, 1)), 1);
        assert_eq!(job.counts.frames.load(Relaxed), 0);
        assert_eq!(job.counts.events.load(Relaxed), 0);
        assert_eq!(job.counts.memory.load(Relaxed), 0);
        assert_eq!(job.counts.queued.load(Relaxed), 0);
        assert!(rx.try_recv().is_err());
    };
    inactive();
    let guard = taps.attach(1, &sink).unwrap();
    assert!(taps.pixels());
    assert_eq!(taps.diagnostic_ticket(capture, job.start - 1), 0);
    assert_eq!(taps.diagnostic_ticket(capture, job.start), job.cfg.ticket);
    job.pause();
    inactive();
    drop(guard);
    inactive();
}

#[test]
fn invalid_window_input_exhausts_fallback_without_opening_a_codec() {
    let job = job(GAME, PathBuf::new(), 0);
    let frame = Arc::new(Frame {
        meta: Metadata {
            width: 1,
            height: 1,
            epoch: 1,
            sequence: 1,
            capture: job.start,
            ..Default::default()
        },
        ..Default::default()
    });
    let mut window = video::Window::default();
    let mut output = Vec::new();
    let result = window.submit(&job, &frame, &mut output);
    assert_eq!(window.encoding(), "mfh264enc");
    job.finish(Status::default(), result.map(|_| SAVED));
    let (status, message) = job.status.lock().unwrap().clone();
    assert_eq!(status.phase, 4);
    assert_eq!(message, "Invalid window dimensions");
    assert_eq!(status.saved, 0);
    assert!(output.is_empty());
}

pub(super) struct Scratch(pub(super) Arc<Job>);
impl Scratch {
    pub(super) fn new(mode: u32, bytes: u64) -> Self {
        let root = PathBuf::from(std::env::var_os("ACCESSRELAY_RECORDING_TEST_ROOT").unwrap());
        assert!(
            matches!(root.components().next(), Some(Component::Prefix(p))
            if matches!(p.kind(), Prefix::Disk(b'M' | b'm')))
        );
        directory(&root).unwrap();
        let job = job(mode, root, bytes);
        fs::create_dir(job.cfg.folder()).unwrap();
        Self(job)
    }
    pub(super) fn report(&self, file: &str) -> Value {
        serde_json::from_slice(&fs::read(self.0.cfg.folder().join(file)).unwrap()).unwrap()
    }
    fn images(
        &self,
        age_first: bool,
        space: impl FnMut(&Path) -> io::Result<u64>,
    ) -> (Status, String) {
        let job = &self.0;
        let (sink, rx) = tap::open(job);
        let _guard = job.port.recordings.attach(1, &sink).unwrap();
        for sequence in 1..=3 {
            offer(job, sequence);
        }
        assert_eq!(job.counts.images.load(Relaxed), 2);
        assert_eq!(job.counts.queued.load(Relaxed), 6);
        job.pause();
        // Reuse real reservations and payloads. Age just the first queued
        // image instead of blocking a writer or changing the system clock.
        let (tx, aged) = mpsc::sync_channel(6);
        for (index, mut q) in rx.try_iter().enumerate() {
            if age_first && index == 0 {
                q.at -= 2 * qpc_frequency();
            }
            assert!(tx.try_send(q).is_ok());
        }
        drop(tx);
        let mut status = Status::default();
        let result = diagnostic::write_images(job, aged, &mut status, space);
        job.finish(status, result);
        assert_eq!(job.counts.queued.load(Relaxed), 0);
        assert_eq!(job.counts.memory.load(Relaxed), 0);
        assert_eq!(job.counts.images.load(Relaxed), 0);
        job.status.lock().unwrap().clone()
    }
}
impl Drop for Scratch {
    fn drop(&mut self) {
        // No recursion or traversal of unexpected files, even on test failure.
        let folder = self.0.cfg.folder();
        if directory(&folder).is_err() {
            return;
        }
        for name in [
            "diagnostic.json",
            "diagnostic.json.tmp",
            "recording.json",
            "recording.json.tmp",
            "frames.csv",
            "controller.csv",
            "frame-00000001.bgra.gz",
            "frame-00000002.bgra.gz",
            "frame-00000001.bgra.gz.tmp",
            "frame-00000002.bgra.gz.tmp",
            "shot-00001.json",
            "shot-00001.json.tmp",
            "shot-00002.json",
            "shot-00002.json.tmp",
        ] {
            let _ = fs::remove_file(folder.join(name));
        }
        let _ = fs::remove_dir(folder);
    }
}

#[test]
#[ignore = "requires a private ACCESSRELAY_RECORDING_TEST_ROOT on M:"]
fn expired_and_queue_full_images_keep_exact_timestamps_and_decisions() {
    let test = Scratch::new(IMAGES, 0);
    let (status, reason) = test.images(true, |_| Ok(u64::MAX));
    assert_eq!((status.phase, reason.as_str()), (3, SAVED));
    assert_eq!((status.observed, status.saved, status.missed), (3, 1, 2));
    let doc = test.report("diagnostic.json");
    assert_eq!(doc["finalized"], true);
    assert_eq!(doc["failed"], false);
    assert_eq!(doc["lostMetadata"], 0);
    let rows = doc["frames"].as_array().unwrap();
    assert_eq!(rows.len(), 3);
    assert_eq!(rows[0]["imageStatus"], "writerExpired");
    assert_eq!(rows[1]["imageStatus"], "saved");
    assert_eq!(rows[2]["imageStatus"], "writerQueueFull");
    for (index, row) in rows.iter().enumerate() {
        let sequence = index as i64 + 1;
        let at = test.0.start + sequence * 10;
        assert_eq!(row["sequence"], sequence);
        assert_eq!(row["captureTicks"], at);
        assert_eq!(row["compositorTicks"], at - 1);
        assert_eq!(row["completedTicks"], at + 2);
        assert_eq!(row["sourcePtsNs"], sequence * 1_000);
        assert_eq!(row["predictionAcknowledged"], true);
        assert_eq!(row["predictionAccepted"], sequence % 2 != 0);
        assert_eq!(row["file"].is_null(), sequence != 2);
    }
    let name = "frame-00000002.bgra.gz";
    assert_eq!(rows[1]["file"], name);
    let file = File::open(test.0.cfg.folder().join(name)).unwrap();
    assert_eq!(status.bytes, file.metadata().unwrap().len());
    let mut decoded = Vec::new();
    GzDecoder::new(file).read_to_end(&mut decoded).unwrap();
    assert_eq!(decoded, [2; 16]);
}

#[test]
#[ignore = "requires a private ACCESSRELAY_RECORDING_TEST_ROOT on M:"]
fn limits_stop_writes_and_keep_the_reason_on_queued_rows() {
    for (budget, available, expected, message) in [
        (1, u64::MAX, "sizeLimit", LIMIT),
        (0, RESERVE + (64 << 20) + 16, "diskReserve", DISK_LIMIT),
    ] {
        let test = Scratch::new(IMAGES, budget);
        let mut queries = 0;
        let (status, reason) = test.images(false, |_| {
            queries += 1;
            Ok(available)
        });
        assert_eq!(queries, 1);
        assert_eq!((status.phase, reason.as_str()), (3, message));
        assert_eq!((status.observed, status.saved, status.missed), (3, 0, 3));
        let doc = test.report("diagnostic.json");
        assert_eq!(doc["finalized"], true);
        assert_eq!(doc["failed"], false);
        assert_eq!(doc["compressedBytes"], 0);
        assert_eq!(doc["stopReason"], message);
        let rows = doc["frames"].as_array().unwrap();
        assert_eq!(rows.len(), 3);
        for row in rows {
            assert_eq!(row["imageStatus"], expected);
            assert_eq!(row["predictionAcknowledged"], true);
            assert!(row["file"].is_null());
        }
    }
}

#[test]
#[ignore = "requires a private ACCESSRELAY_RECORDING_TEST_ROOT on M:"]
fn image_failure_retains_first_error_and_drains_accepted_decisions() {
    let test = Scratch::new(IMAGES, 0);
    let pending = test.0.cfg.folder().join("frame-00000001.bgra.gz.tmp");
    File::create_new(&pending)
        .unwrap()
        .write_all(b"unfinished")
        .unwrap();
    let (status, reason) = test.images(false, |_| Ok(u64::MAX));
    assert_eq!(status.phase, 4);
    assert!(!reason.is_empty());
    assert_eq!((status.observed, status.saved, status.missed), (3, 0, 3));
    let doc = test.report("diagnostic.json");
    assert_eq!(doc["finalized"], true);
    assert_eq!(doc["failed"], true);
    assert_eq!(doc["message"], reason);
    assert_eq!(doc["storedFrames"], 0);
    let rows = doc["frames"].as_array().unwrap();
    assert_eq!(rows.len(), 3);
    for (i, row) in rows.iter().enumerate() {
        assert_eq!(
            row["imageStatus"],
            if i == 0 {
                "writeFailed"
            } else {
                "writerFailed"
            }
        );
        assert_eq!(row["captureTicks"], test.0.start + (i as i64 + 1) * 10);
        assert_eq!(row["predictionAcknowledged"], true);
        assert_eq!(row["predictionAccepted"], i % 2 == 0);
        assert!(row["file"].is_null());
    }
    assert_eq!(fs::read(&pending).unwrap(), b"unfinished");
    assert!(!test.0.cfg.folder().join("frame-00000002.bgra.gz").exists());
}

#[test]
#[ignore = "requires a private ACCESSRELAY_RECORDING_TEST_ROOT on M:"]
fn interrupted_final_report_keeps_last_unfinished_manifest() {
    let test = Scratch::new(IMAGES, 0);
    let pending = test.0.cfg.folder().join("diagnostic.json.tmp");
    let (status, reason) = test.images(false, |_| {
        // Occupy only the final commit path, after the initial report is durable.
        File::create_new(&pending)?.write_all(b"partial")?;
        Ok(RESERVE)
    });
    assert_eq!(status.phase, 4);
    assert_ne!(reason, SAVED);
    let doc = test.report("diagnostic.json");
    assert_eq!(doc["finalized"], false);
    assert!(doc["stopReason"].is_null());
    assert_eq!(doc["message"], "Recording diagnostics.");
    assert_eq!(fs::read(&pending).unwrap(), b"partial");
}

#[test]
#[ignore = "requires a private ACCESSRELAY_RECORDING_TEST_ROOT on M:"]
fn ended_game_reports_rejected_and_expired_packets_without_claiming_video() {
    use crate::{clock::FrameTiming, video::Picture};
    use access_relay_transport::rtp::AccessUnit;

    let test = Scratch::new(GAME, 0);
    let job = &test.0;
    let source = job.source.as_ref().unwrap();
    let (sink, rx) = tap::open(job);
    let now = Instant::now();
    let mut picture = Arc::new(Picture {
        au: AccessUnit {
            timestamp: 1,
            first_packet: now,
            marker_received: now,
            completed: now,
            annex_b: vec![1; 8],
            idr: false,
            discontinuity: false,
        },
        timing: FrameTiming {
            exit_qpc: job.start,
            ..Default::default()
        },
    });
    source.recordings.packet(&picture, 1);
    assert_eq!(Arc::strong_count(&picture), 1);
    let _guard = source.recordings.attach(0, &sink).unwrap();
    Arc::get_mut(&mut picture).unwrap().timing.exit_qpc -= 1;
    source.recordings.packet(&picture, 2);
    assert_eq!(Arc::strong_count(&picture), 1);
    assert!(rx.try_recv().is_err());

    // Fill the producer queue with references to one tiny synthetic payload.
    // One offer must fail immediately, leaving the writer to account for
    // that rejection separately from the accepted packets which aged out.
    Arc::get_mut(&mut picture).unwrap().timing.exit_qpc = job.start;
    for serial in 3..=1027 {
        source.recordings.packet(&picture, serial);
    }
    assert_eq!(job.counts.queued.load(Relaxed), 1024);
    assert_eq!(job.counts.packets.load(Relaxed), 1);
    assert_eq!(job.counts.memory.load(Relaxed), 1024 * 8);
    assert!(job.counts.idr.load(Acquire));
    let (tx, aged) = mpsc::sync_channel(1024);
    for mut q in rx.try_iter() {
        q.at -= 3 * qpc_frequency();
        assert!(tx.try_send(q).is_ok());
    }
    drop(tx);
    source.ended.store(true, Release);
    let mut status = Status::default();
    let result = game::write(job, aged, &mut status);
    job.finish(status, result);
    let (status, reason) = job.status.lock().unwrap().clone();
    assert_eq!((status.phase, status.saved), (4, 0));
    assert_eq!((status.observed, status.missed), (1024, 1025));
    assert!(source.request_idr.load(Acquire));
    assert_eq!(job.counts.queued.load(Relaxed), 0);
    assert_eq!(job.counts.memory.load(Relaxed), 0);
    assert_eq!(Arc::strong_count(&picture), 1);
    assert_eq!(reason, "No complete picture was recorded");
    let doc = test.report("recording.json");
    assert_eq!(doc["finished"], true);
    assert_eq!(doc["failed"], true);
    assert_eq!(doc["message"], reason);
    assert_eq!(doc["frames"], 0);
    assert_eq!(doc["missedFrames"], 1025);
    assert_eq!(doc["segments"].as_array().unwrap().len(), 0);
    for name in ["frames.csv", "controller.csv"] {
        let csv = fs::read_to_string(job.cfg.folder().join(name)).unwrap();
        assert_eq!(csv.lines().count(), 1);
    }
}
