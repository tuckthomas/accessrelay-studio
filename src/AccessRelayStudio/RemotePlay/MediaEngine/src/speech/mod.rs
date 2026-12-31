//! Experimental local speech, voice commands, cues and narration.
pub(crate) mod acoustic;
pub(crate) mod board;
#[cfg(test)]
mod checks;
mod commands;
pub(crate) mod conversion;
mod narration;
pub(crate) mod process;
mod rate;
mod speech;
mod wav;
mod wire;

use crate::engine::{Error, invalid, state};
use process::Launch;
use serde::de::DeserializeOwned;
use std::{path::PathBuf, time::Duration};

fn app() -> Result<PathBuf, String> {
    let mut path = std::env::current_exe().map_err(|_| "Cannot locate Studio.")?;
    if !path.pop() {
        return Err("Cannot locate Studio.".into());
    }
    Ok(path)
}
fn host(mode: &str) -> Result<Launch, String> {
    let app = app()?;
    let cwd = if mode == "--studio-narration-v1" {
        app.join("Narration")
    } else {
        app.clone()
    };
    Ok(Launch {
        path: app.join("accessrelay_speech_host.exe"),
        cwd,
        args: vec![mode.into()],
        env: Default::default(),
    })
}
const POLL: Duration = Duration::from_millis(5);
unsafe fn settings<T: DeserializeOwned>(
    data: *const u8,
    len: usize,
    limit: usize,
) -> Result<T, Error> {
    if data.is_null() || !(1..=limit).contains(&len) {
        return Err(invalid("speech settings size"));
    }
    serde_json::from_slice(unsafe { std::slice::from_raw_parts(data, len) })
        .map_err(|_| invalid("speech settings"))
}
unsafe fn response(
    out: *mut u8,
    size: usize,
    written: *mut usize,
    value: serde_json::Value,
) -> Result<(), Error> {
    let bytes = serde_json::to_vec(&value).map_err(|_| state("Cannot serialize speech status"))?;
    if out.is_null() || written.is_null() || bytes.len() > size {
        return Err(invalid("speech status buffer"));
    }
    unsafe {
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), out, bytes.len());
        written.write(bytes.len());
    }
    Ok(())
}
