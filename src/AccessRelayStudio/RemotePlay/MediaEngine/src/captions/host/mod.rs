//! Transcription and speaker recognition modes of accessrelay_speech_host.
//! The process runs below normal priority in a kill-on-close job. Frames are
//! private, length-prefixed little endian. Stdout is reserved for the protocol.
mod sherpa;

use crate::audio_cpp::Transcriber;
use std::io::{self, Read, Write};

const MAX_PCM: usize = 12 * 16_000;
const MAX_TEXT: usize = 16 * 1024;

enum Model {
    Speech(Transcriber),
    Speaker(sherpa::Speaker),
}

pub fn run(args: &[String]) -> Result<(), String> {
    let mut model = match args {
        [mode, eng, engine, fam, family, m, model, l, language]
            if mode == "--studio-transcribe-v1"
                && eng == "--engine"
                && fam == "--family"
                && m == "--model"
                && l == "--language" =>
        {
            Model::Speech(Transcriber::open(engine, family, model, language)?)
        }
        [mode, model] if mode == "--studio-speaker-embed-v1" => {
            Model::Speaker(sherpa::Speaker::open(model)?)
        }
        _ => return Err("Invalid caption worker arguments.".into()),
    };
    serve(
        &mut model,
        &mut io::stdin().lock(),
        &mut io::stdout().lock(),
    )
    .map_err(|_| "Caption exchange failed.".into())
}

fn serve(model: &mut Model, input: &mut impl Read, output: &mut impl Write) -> io::Result<()> {
    output.write_all(b"READY\n")?;
    output.flush()?;
    let mut bytes = Vec::new();
    let mut samples = Vec::new();
    loop {
        let mut count = [0; 4];
        if input.read(&mut count[..1])? == 0 {
            return Ok(());
        }
        input.read_exact(&mut count[1..])?;
        let n = u32::from_le_bytes(count) as usize;
        if !(1..=MAX_PCM).contains(&n) {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let mut split = [0u8];
        if matches!(model, Model::Speaker(_)) {
            input.read_exact(&mut split)?;
            if split[0] > 1 {
                return Err(io::ErrorKind::InvalidData.into());
            }
        }
        bytes.resize(n * 2, 0);
        input.read_exact(&mut bytes)?;
        samples.clear();
        samples.extend(
            bytes
                .chunks_exact(2)
                .map(|p| f32::from(i16::from_le_bytes([p[0], p[1]])) / 32768.0),
        );
        match model {
            Model::Speech(speech) => {
                let text = speech.read(&samples).map_err(io::Error::other)?;
                if text.len() > MAX_TEXT {
                    return Err(io::ErrorKind::InvalidData.into());
                }
                output.write_all(&(text.len() as u32).to_le_bytes())?;
                output.write_all(text.as_bytes())?;
            }
            Model::Speaker(speaker) => {
                let vector = speaker.extract(&samples).map_err(io::Error::other)?;
                let turns = if split[0] == 1 && samples.len() >= 19_200 {
                    speaker.turns(&samples).map_err(io::Error::other)?
                } else {
                    Vec::new()
                };
                output.write_all(&(vector.len() as u32).to_le_bytes())?;
                for x in vector {
                    output.write_all(&x.to_le_bytes())?;
                }
                output.write_all(&(turns.len() as u32).to_le_bytes())?;
                for turn in turns {
                    for x in turn {
                        output.write_all(&x.to_le_bytes())?;
                    }
                }
            }
        }
        output.flush()?;
    }
}
