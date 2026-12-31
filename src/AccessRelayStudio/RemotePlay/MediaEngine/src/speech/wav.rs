use std::{io::Read, path::Path};

pub(crate) fn read(path: &Path, seconds: usize) -> Result<(Vec<i16>, usize), String> {
    const INVALID: &str = "The reference must be a short 16-bit mono WAV.";
    const LIMIT: u64 = 8 * 1024 * 1024;
    if !path.is_absolute() || path.is_symlink() {
        return Err(INVALID.into());
    }
    let mut bytes = Vec::new();
    std::fs::File::open(path)
        .map_err(|_| INVALID)?
        .take(LIMIT + 1)
        .read_to_end(&mut bytes)
        .map_err(|_| INVALID)?;
    if !(44..=LIMIT as usize).contains(&bytes.len())
        || &bytes[..4] != b"RIFF"
        || &bytes[8..12] != b"WAVE"
    {
        return Err(INVALID.into());
    }
    let mut rate = 0;
    let mut data = None;
    let mut rest = &bytes[12..];
    while rest.len() >= 8 {
        let size = u32::from_le_bytes(rest[4..8].try_into().unwrap()) as usize;
        let body = rest.get(8..8 + size).ok_or(INVALID)?;
        match &rest[..4] {
            b"fmt " if size >= 16 => {
                if body[..4] != [1, 0, 1, 0] || body[14..16] != [16, 0] {
                    return Err(INVALID.into());
                }
                rate = u32::from_le_bytes(body[4..8].try_into().unwrap()) as usize;
            }
            b"data" if data.is_none() => data = Some(body),
            _ => (),
        }
        rest = rest.get(8 + size + (size & 1)..).unwrap_or_default();
    }
    let data = data.ok_or(INVALID)?;
    if !(8000..=96000).contains(&rate) || data.len() < rate {
        return Err(INVALID.into());
    }
    let samples = data
        .chunks_exact(2)
        .take(rate * seconds)
        .map(|x| i16::from_le_bytes([x[0], x[1]]))
        .collect::<Vec<_>>();
    Ok((samples, rate))
}
