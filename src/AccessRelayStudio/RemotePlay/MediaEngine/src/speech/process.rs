//! One bounded transaction at a time over private OS pipes. No pipe operation
//! runs on the controller, capture or UI thread. A cancelled or malformed
//! exchange permanently retires the child and closes its process job.
use crate::platform::Handle;
use serde::Deserialize;
use std::{
    collections::HashMap,
    io::{BufReader, Read},
    os::windows::{
        io::{AsHandle, AsRawHandle},
        process::CommandExt,
    },
    path::{Path, PathBuf},
    process::{Child, ChildStdin, ChildStdout, Command, Stdio},
    sync::mpsc::{self, RecvTimeoutError, SyncSender},
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use windows::{
    Win32::{
        Foundation::HANDLE,
        System::{
            JobObjects::{
                AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JobObjectExtendedLimitInformation,
                SetInformationJobObject,
            },
            Threading::{BELOW_NORMAL_PRIORITY_CLASS, CREATE_NO_WINDOW},
        },
    },
    core::PCWSTR,
};

#[derive(Deserialize, Clone, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub(crate) struct Launch {
    pub path: PathBuf,
    pub cwd: PathBuf,
    pub args: Vec<String>,
    #[serde(default)]
    pub env: HashMap<String, String>,
}
impl Launch {
    fn valid(&self, app: &Path) -> bool {
        if !self.path.is_absolute()
            || !self.cwd.is_absolute()
            || !self.env.is_empty()
            || self.args.len() > 32
            || self
                .args
                .iter()
                .any(|s| s.contains('\0') || s.len() > 16_384)
            || self
                .path
                .components()
                .chain(self.cwd.components())
                .any(|p| matches!(p, std::path::Component::ParentDir))
        {
            return false;
        }
        let arg = |n: usize| self.args.get(n).map(String::as_str);
        let local =
            |sub: &str, exe: &str| self.cwd == app.join(sub) && self.path == self.cwd.join(exe);
        if self.path == app.join("accessrelay_speech_host.exe") {
            return match arg(0) {
                Some(
                    "--engine"
                    | "--speak"
                    | "--studio-transcribe-v1"
                    | "--studio-recognize-v1"
                    | "--studio-speak-windows-v1",
                ) => self.cwd == app,
                Some("--studio-speaker-embed-v1") => {
                    self.cwd == app.join("Assets/SpeakerDetection")
                }
                Some("--studio-narration-v1") => self.cwd == app.join("Narration"),
                _ => false,
            };
        }
        if local("NeuralVoice/MeanVC2", "PlaySignal.MeanVC2Host.exe")
            || local("NeuralVoice/MioCodec", "PlaySignal.MioCodecHost.exe")
        {
            return arg(0) == Some("--reference");
        }
        // The isolated RVC environment runs only the installed conversion script.
        self.path == self.cwd.join("env/Scripts/python.exe")
            && matches!(self.args.len(), 11 | 12)
            && self.args[..5] == ["-I", "-X", "utf8", "-W", "ignore"]
            && Path::new(&self.args[5]) == app.join("VoiceTraining/studio_voice.py")
            && arg(6) == Some("convert")
            && arg(7) == Some("--rvc")
            && Path::new(&self.args[8]) == self.cwd.join("rvc")
            && arg(9) == Some("--model")
            && Path::new(&self.args[10]).is_absolute()
            && matches!(arg(11), None | Some("--cpu"))
    }
}

type Exchange = Box<dyn FnOnce(&mut ChildStdin, &mut BufReader<ChildStdout>) + Send>;

pub(crate) struct Worker {
    child: Child,
    interrupt: Option<std::fs::File>,
    job: Option<Handle>,
    send: Option<SyncSender<Exchange>>,
    io: Option<JoinHandle<()>>,
}
fn job() -> Result<Handle, String> {
    let mut limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    let job = unsafe { CreateJobObjectW(None, PCWSTR::null()) }
        .map_err(|_| "Cannot create the voice worker job.")?;
    let owned = Handle(job.0 as isize);
    unsafe {
        SetInformationJobObject(
            job,
            JobObjectExtendedLimitInformation,
            std::ptr::from_ref(&limits).cast(),
            std::mem::size_of_val(&limits) as u32,
        )
    }
    .map_err(|_| "Cannot supervise the voice process.")?;
    Ok(owned)
}
impl Worker {
    pub fn spawn(launch: &Launch) -> Result<Self, String> {
        let executable =
            std::env::current_exe().map_err(|_| "Studio's install directory is missing.")?;
        if !executable.parent().is_some_and(|app| launch.valid(app))
            || !launch.path.is_file()
            || !launch.cwd.is_dir()
        {
            return Err(
                "The selected local voice worker is missing or has invalid settings.".into(),
            );
        }
        let job = job()?;
        let mut child = Command::new(&launch.path)
            .args(&launch.args)
            .current_dir(&launch.cwd)
            .creation_flags(CREATE_NO_WINDOW.0 | BELOW_NORMAL_PRIORITY_CLASS.0)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            // Never retain recognition text, model paths or potentially unbounded diagnostics.
            .stderr(Stdio::null())
            .spawn()
            .map_err(|_| "Cannot start the selected voice worker.")?;
        if unsafe { AssignProcessToJobObject(HANDLE(job.0 as _), HANDLE(child.as_raw_handle())) }
            .is_err()
        {
            let _ = child.kill();
            let _ = child.wait();
            return Err("Cannot supervise the voice worker.".into());
        }
        let mut worker = Self {
            child,
            interrupt: None,
            job: Some(job),
            send: None,
            io: None,
        };
        let mut input = worker
            .child
            .stdin
            .take()
            .ok_or("Missing voice input pipe.")?;
        if launch
            .args
            .first()
            .is_some_and(|s| s == "--studio-narration-v1")
        {
            let duplicate = input
                .as_handle()
                .try_clone_to_owned()
                .map_err(|_| "Cannot open the narration interrupt pipe.")?;
            worker.interrupt = Some(duplicate.into());
        }
        let mut output = BufReader::new(
            worker
                .child
                .stdout
                .take()
                .ok_or("Missing voice output pipe.")?,
        );
        let (send, recv) = mpsc::sync_channel::<Exchange>(1);
        let io = thread::Builder::new()
            .name("ar-speech-pipe".into())
            .spawn(move || {
                while let Ok(exchange) = recv.recv() {
                    exchange(&mut input, &mut output);
                }
            })
            .map_err(|_| "Cannot start voice stream I/O.")?;
        worker.send = Some(send);
        worker.io = Some(io);
        Ok(worker)
    }
    pub fn open(
        launch: &Launch,
        timeout: Duration,
        cancelled: impl Fn() -> bool,
    ) -> Result<Self, String> {
        if cancelled() {
            return Err("Voice loading cancelled.".into());
        }
        let mut worker = Self::spawn(launch)?;
        worker.request(timeout, cancelled, |_, output| read_greeting(output))?;
        Ok(worker)
    }
    pub fn request<T: Send + 'static>(
        &mut self,
        timeout: Duration,
        cancelled: impl Fn() -> bool,
        exchange: impl FnOnce(&mut ChildStdin, &mut BufReader<ChildStdout>) -> Result<T, String>
        + Send
        + 'static,
    ) -> Result<T, String> {
        if cancelled() || timeout.is_zero() {
            self.retire();
            return Err("Voice request cancelled.".into());
        }
        let started = Instant::now();
        let (send, recv) = mpsc::sync_channel(1);
        let task: Exchange = Box::new(move |input, output| {
            let _ = send.try_send(exchange(input, output));
        });
        if self
            .send
            .as_ref()
            .is_none_or(|tx| tx.try_send(task).is_err())
        {
            self.retire();
            return Err("The local model stopped responding.".into());
        }
        let response = await_reply(recv, started, timeout, cancelled);
        if response.is_err() {
            self.retire();
        }
        response
    }
    pub fn interrupt_writer(&self) -> Result<Option<std::fs::File>, String> {
        self.interrupt
            .as_ref()
            .map(std::fs::File::try_clone)
            .transpose()
            .map_err(|_| "Cannot interrupt narration.".into())
    }
    pub fn alive(&mut self) -> bool {
        self.job.is_some() && matches!(self.child.try_wait(), Ok(None))
    }
    fn retire(&mut self) {
        if self.job.is_none() {
            return;
        }
        self.send.take();
        self.interrupt.take();
        // Closing this job revokes child pipe handles, unblocking read_exact and write_all.
        self.job.take();
        let _ = self.child.kill();
        let start = Instant::now();
        while start.elapsed() < Duration::from_millis(500) {
            if self.io.as_ref().is_none_or(|io| io.is_finished())
                && matches!(self.child.try_wait(), Ok(Some(_)))
            {
                break;
            }
            thread::sleep(Duration::from_millis(2));
        }
        if let Some(io) = self.io.take().filter(|io| io.is_finished()) {
            let _ = io.join();
        }
    }
}
impl Drop for Worker {
    fn drop(&mut self) {
        self.retire();
    }
}

fn read_greeting(output: &mut impl Read) -> Result<(), String> {
    let mut ready = [0; 6];
    output
        .read_exact(&mut ready)
        .map_err(|_| "The local model failed during startup.")?;
    if ready == *b"READY\r" {
        let mut lf = [0];
        output
            .read_exact(&mut lf)
            .map_err(|_| "Invalid voice worker greeting.")?;
        if lf != [b'\n'] {
            return Err("Invalid voice worker greeting.".into());
        }
    } else if ready != *b"READY\n" {
        return Err("Invalid voice worker greeting.".into());
    }
    Ok(())
}

fn await_reply<T>(
    recv: mpsc::Receiver<Result<T, String>>,
    started: Instant,
    timeout: Duration,
    cancelled: impl Fn() -> bool,
) -> Result<T, String> {
    loop {
        let remaining = timeout.saturating_sub(started.elapsed());
        if remaining.is_zero() {
            break Err("The local model timed out.".into());
        }
        if cancelled() {
            break Err("Voice request cancelled.".into());
        }
        match recv.recv_timeout(remaining.min(Duration::from_millis(15))) {
            Ok(value) if !cancelled() && started.elapsed() <= timeout => break value,
            Ok(_) => break Err("The local response expired.".into()),
            Err(RecvTimeoutError::Disconnected) => {
                break Err("The local voice worker stopped.".into());
            }
            Err(RecvTimeoutError::Timeout) => (),
        }
    }
}

#[cfg(test)]
mod recovery;

#[cfg(test)]
mod checks {
    use super::*;

    #[test]
    fn startup_rejects_partial_frames_and_preserves_the_first_binary_reply() {
        for bad in ["", "READ", "READY\r", "READY\r!", "ready\n", "READY "] {
            assert!(read_greeting(&mut bad.as_bytes()).is_err());
        }
        for mut bytes in [&b"READY\n\x04\0\0\0"[..], &b"READY\r\n\x04\0\0\0"[..]] {
            read_greeting(&mut bytes).unwrap();
            assert_eq!(bytes, &4_u32.to_le_bytes());
        }
    }

    #[test]
    fn cancellation_wins_over_a_reply_already_waiting_in_the_pipe() {
        let (send, recv) = mpsc::sync_channel(1);
        send.try_send(Ok(42)).unwrap();
        let checked = std::cell::Cell::new(false);
        let result = await_reply(recv, Instant::now(), Duration::from_secs(10), || {
            checked.replace(true)
        });
        assert_eq!(result.unwrap_err(), "The local response expired.");
        assert!(send.try_send(Ok(43)).is_err());
    }

    #[test]
    fn failed_or_expired_exchange_does_not_poison_a_new_request() {
        let timeout = Duration::from_millis(100);
        let (send, recv) = mpsc::sync_channel(1);
        send.try_send(Ok(7)).unwrap();
        let started = Instant::now() - Duration::from_secs(1);
        assert!(await_reply(recv, started, timeout, || false).is_err());
        let (send, recv) = mpsc::sync_channel::<Result<i32, String>>(1);
        drop(send);
        assert!(await_reply(recv, Instant::now(), timeout, || false).is_err());
        let (send, recv) = mpsc::sync_channel(1);
        send.try_send(Ok(10)).unwrap();
        assert!(await_reply(recv, Instant::now(), timeout, || true).is_err());
        let (send, recv) = mpsc::sync_channel(1);
        send.try_send(Ok(11)).unwrap();
        assert_eq!(
            await_reply(recv, Instant::now(), timeout, || false).unwrap(),
            11
        );
    }
    #[test]
    fn only_supported_host_locations_and_modes_are_allowed() {
        let base = PathBuf::from(r"M:\Studio");
        let mut launch = Launch {
            path: base.join("accessrelay_speech_host.exe"),
            cwd: base.clone(),
            args: vec!["--studio-recognize-v1".into()],
            env: Default::default(),
        };
        assert!(launch.valid(&base));
        launch.args = vec!["--studio-narration-v1".into()];
        assert!(!launch.valid(&base));
        launch.cwd = base.join("Narration");
        assert!(launch.valid(&base));
        launch.path = base.join("other.exe");
        assert!(!launch.valid(&base));
    }
}
