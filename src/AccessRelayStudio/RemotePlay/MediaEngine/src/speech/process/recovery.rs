//! Stage the lib test executable beside the matching accessrelay_speech_host.exe
//! and an empty Narration directory. The host reads the rate and count before
//! opening any model. This fixture never supplies a valid pair or sends audio.
use super::*;
use crate::speech::wire;
use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};

const LIMIT: Duration = Duration::from_secs(5);

fn waiting_host(launch: &Launch) -> Worker {
    let mut worker = Worker::spawn(launch).unwrap();
    assert!(worker.interrupt.is_some());
    // Send only the first integer. The real host waits for the second.
    worker
        .request(LIMIT, || false, |input, _| {
            wire::number(input, 0)?;
            wire::flush(input)
        })
        .unwrap();
    assert!(worker.alive());
    worker
}

fn retired(worker: &mut Worker) {
    assert!(!worker.alive());
    assert!(worker.job.is_none() && worker.interrupt.is_none() && worker.send.is_none());
    assert!(worker.child.try_wait().unwrap().is_some());
    assert!(worker
        .request(LIMIT, || false, |_, _| -> Result<(), String> {
            panic!("retired host accepted a new exchange")
        })
        .is_err());
}

#[test]
#[ignore = "stage the real speech host and an empty Narration directory beside the test exe"]
fn host_timeout_cancellation_failure_and_restart() {
    let exe = std::env::current_exe().unwrap();
    let app = exe.parent().unwrap();
    let launch = Launch {
        path: app.join("accessrelay_speech_host.exe"),
        cwd: app.join("Narration"),
        args: vec!["--studio-narration-v1".into()],
        env: Default::default(),
    };
    assert!(launch.path.is_file());
    assert!(launch.cwd.read_dir().unwrap().next().is_none());
    let absent = Launch {
        cwd: app.join("NeuralVoice/MeanVC2"),
        path: app.join("NeuralVoice/MeanVC2/PlaySignal.MeanVC2Host.exe"),
        args: vec!["--reference".into()],
        env: Default::default(),
    };
    assert!(absent.valid(app) && !absent.path.exists());
    assert!(Worker::spawn(&absent).is_err());

    let mut slow = waiting_host(&launch);
    let error = slow
        .request(Duration::from_millis(250), || false, |_, out| wire::integer(out))
        .unwrap_err();
    assert_eq!(error, "The local model timed out.");
    retired(&mut slow);

    let mut cancelled = waiting_host(&launch);
    let reading = Arc::new(AtomicBool::new(false));
    let started = reading.clone();
    let error = cancelled
        .request(
            LIMIT,
            || reading.load(Ordering::Acquire),
            move |_, out| {
                started.store(true, Ordering::Release);
                wire::integer(out)
            },
        )
        .unwrap_err();
    assert_eq!(error, "Voice request cancelled.");
    retired(&mut cancelled);

    let mut failed = waiting_host(&launch);
    let error = failed
        .request(LIMIT, || false, |input, out| {
            // A count of one is invalid for rate zero, forcing a protocol exit.
            wire::number(input, 1)?;
            wire::flush(input)?;
            wire::integer(out)
        })
        .unwrap_err();
    assert_eq!(error, "The voice output stream closed.");
    retired(&mut failed);

    let mut restarted = waiting_host(&launch);
    restarted.retire();
    retired(&mut restarted);
}
