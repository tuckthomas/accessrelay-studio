//! Local model process. The parent owns device I/O, time limits and cancellation.
use crate::{audio_cpp::Session, rate::Filter, wire};
use std::{
    io::{self, BufRead},
    path::Path,
};
mod convert;
mod english;
mod narration;
mod windows_speech;

pub fn run(args: &[String]) -> Result<(), String> {
    match args.first().map(String::as_str) {
        Some("--studio-recognize-v1") => windows_speech::recognize(),
        Some("--studio-speak-windows-v1") => windows_speech::speak(),
        Some("--studio-narration-v1") => narration::run(),
        Some("--speak" | "--engine" | "--transcribe") => model(args),
        _ => Err("Unknown voice worker mode.".into()),
    }
}

fn model(args: &[String]) -> Result<(), String> {
    let speak = args[0] == "--speak";
    let options = &args[usize::from(speak)..];
    if options.len() % 2 != 0 {
        return Err("Invalid voice settings.".into());
    }
    let option = |name: &str| {
        options
            .chunks_exact(2)
            .find(|pair| pair[0] == name)
            .map(|pair| pair[1].as_str())
    };
    let required = |name: &str| option(name).ok_or("Missing voice setting.");
    let engine = required("--engine")?;
    let family = required("--family")?;
    let model = required("--model")?;
    if let Some(path) = option("--transcribe") {
        let mut session = crate::audio_cpp::Transcriber::open(engine, family, model, "auto")?;
        let text = session.read(&reference(path, 30, 16000)?)?;
        let mut output = io::stdout().lock();
        wire::write(&mut output, text.as_bytes())?;
        return wire::flush(&mut output);
    }
    let cpu = option("--backend") == Some("cpu");
    let mut input = io::stdin().lock();
    let mut out = io::BufWriter::with_capacity(65536, io::stdout().lock());
    let mut result = Vec::with_capacity(48000);
    if speak {
        let reference = option("--reference")
            .map(|file| reference(file, 30, 16000))
            .transpose()?;
        let mut session = Session::speaker(engine, family, model, reference.is_some(), cpu)?;
        wire::write(&mut out, b"READY\n")?;
        wire::flush(&mut out)?;
        while has_packet(&mut input)? {
            let text = wire::string(&mut input, 16384)?;
            if text.is_empty() || text.encode_utf16().count() > 1000 {
                return Err("Invalid speech length.".into());
            }
            match session.speak(
                &text,
                reference.as_deref(),
                option("--transcript"),
                &mut result,
            ) {
                Ok(rate) => {
                    wire::number(&mut out, rate as i32)?;
                    wire::number(&mut out, result.len() as i32)?;
                    wire::write_f32(&mut out, &result)?;
                }
                Err(_) => {
                    wire::number(&mut out, 0)?;
                    wire::text(&mut out, "The voice model could not speak this text.")?;
                }
            }
            wire::flush(&mut out)?;
        }
    } else {
        let mut converter =
            convert::Converter::open(engine, family, model, required("--reference")?, cpu)?;
        let mut block = vec![0.; 7680];
        wire::write(&mut out, b"READY\n")?;
        wire::flush(&mut out)?;
        while has_packet(&mut input)? {
            wire::read_f32(&mut input, &mut block)?;
            converter.convert(&mut block, &mut result)?;
            wire::number(&mut out, result.len() as i32)?;
            wire::write_f32(&mut out, &result)?;
            wire::flush(&mut out)?;
        }
    }
    Ok(())
}
fn has_packet(input: &mut impl BufRead) -> Result<bool, String> {
    Ok(!input
        .fill_buf()
        .map_err(|_| "Invalid speech input stream.")?
        .is_empty())
}

pub(crate) fn linear(input: &[f32], from: usize, output: &mut [f32], to: usize) {
    if input.is_empty() {
        output.fill(0.);
        return;
    }
    for (index, value) in output.iter_mut().enumerate() {
        let position = index * from;
        let low = (position / to).min(input.len() - 1);
        let high = (low + 1).min(input.len() - 1);
        *value = (input[low] + (input[high] - input[low]) * (position % to) as f32 / to as f32)
            .clamp(-1., 1.);
    }
}
fn reference(path: &str, seconds: usize, to: usize) -> Result<Vec<f32>, String> {
    let (pcm, rate) = crate::wav::read(Path::new(path), seconds)?;
    let samples = pcm
        .into_iter()
        .map(|x| x as f32 / 32768.)
        .collect::<Vec<_>>();
    Ok(Filter::convert(&samples, rate, to))
}
