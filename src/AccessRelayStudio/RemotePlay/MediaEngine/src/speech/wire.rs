//! Bounded little-endian packets shared by the engine and its local speech host.
use std::io::{Read, Write};

pub fn write(out: &mut impl Write, bytes: &[u8]) -> Result<(), String> {
    out.write_all(bytes)
        .map_err(|_| "The voice input stream closed.".into())
}
pub fn flush(out: &mut impl Write) -> Result<(), String> {
    out.flush()
        .map_err(|_| "The voice input stream closed.".into())
}
pub fn read(input: &mut impl Read, bytes: &mut [u8]) -> Result<(), String> {
    input
        .read_exact(bytes)
        .map_err(|_| "The voice output stream closed.".into())
}
pub fn integer(input: &mut impl Read) -> Result<i32, String> {
    let mut bytes = [0; 4];
    read(input, &mut bytes)?;
    Ok(i32::from_le_bytes(bytes))
}
pub fn length(input: &mut impl Read, maximum: usize) -> Result<usize, String> {
    usize::try_from(integer(input)?)
        .ok()
        .filter(|n| *n <= maximum)
        .ok_or_else(|| "Invalid voice packet length.".into())
}
pub fn number(out: &mut impl Write, value: i32) -> Result<(), String> {
    write(out, &value.to_le_bytes())
}
pub fn text(out: &mut impl Write, value: &str) -> Result<(), String> {
    number(
        out,
        i32::try_from(value.len()).map_err(|_| "Invalid voice text length.")?,
    )?;
    write(out, value.as_bytes())
}
pub fn string(input: &mut impl Read, maximum: usize) -> Result<String, String> {
    let mut bytes = vec![0; length(input, maximum)?];
    read(input, &mut bytes)?;
    String::from_utf8(bytes).map_err(|_| "Invalid UTF-8 in voice packet.".into())
}
// Studio supports only little-endian Windows targets. All bit patterns of f32 and i16
// are initialized values. The byte views do not escape the original slice's borrow.
pub fn write_f32(out: &mut impl Write, data: &[f32]) -> Result<(), String> {
    let bytes =
        unsafe { std::slice::from_raw_parts(data.as_ptr().cast(), std::mem::size_of_val(data)) };
    write(out, bytes)
}
pub fn read_f32(input: &mut impl Read, data: &mut [f32]) -> Result<(), String> {
    let bytes = unsafe {
        std::slice::from_raw_parts_mut(data.as_mut_ptr().cast(), std::mem::size_of_val(data))
    };
    read(input, bytes)?;
    if data.iter().any(|x| !x.is_finite()) {
        return Err("Invalid sample from voice worker.".into());
    }
    Ok(())
}
pub fn write_i16(out: &mut impl Write, data: &[i16]) -> Result<(), String> {
    let bytes =
        unsafe { std::slice::from_raw_parts(data.as_ptr().cast(), std::mem::size_of_val(data)) };
    write(out, bytes)
}
pub fn read_i16(input: &mut impl Read, data: &mut [i16]) -> Result<(), String> {
    let bytes = unsafe {
        std::slice::from_raw_parts_mut(data.as_mut_ptr().cast(), std::mem::size_of_val(data))
    };
    read(input, bytes)
}
