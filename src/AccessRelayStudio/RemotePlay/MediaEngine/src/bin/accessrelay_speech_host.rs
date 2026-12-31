//! Experimental local speech workers, supervised by the engine's process job.
use std::io::IsTerminal;
use std::process::ExitCode;

#[path = "../speech/host/audio_cpp.rs"]
mod audio_cpp;
#[path = "../captions/host/mod.rs"]
mod captions;
#[path = "../speech/host/mod.rs"]
mod host;
#[allow(dead_code)]
#[path = "../platform.rs"]
mod platform;
#[path = "../speech/rate.rs"]
mod rate;
#[path = "../speech/wav.rs"]
mod wav;
#[path = "../speech/wire.rs"]
mod wire;

fn main() -> ExitCode {
    std::panic::set_hook(Box::new(|_| {}));
    if std::io::stdin().is_terminal() || std::io::stdout().is_terminal() {
        return ExitCode::FAILURE;
    }
    let args: Vec<_> = std::env::args().skip(1).collect();
    let result = match args.first().map(String::as_str) {
        Some("--studio-transcribe-v1" | "--studio-speaker-embed-v1") => captions::run(&args),
        _ => host::run(&args),
    };
    if result.is_ok() {
        ExitCode::SUCCESS
    } else {
        ExitCode::FAILURE
    }
}
