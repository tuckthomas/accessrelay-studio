//! WindowsVerification --rust-audio-reference <new-file> writes a synthetic
//! managed recording. No managed runtime, audio device or codec is needed here.
use crate::audio::{
    SAMPLE_RATE,
    dsp::{Settings, Signal},
};
use std::{
    fs::File,
    io::{BufReader, Read},
};

mod measurements;

#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct Case {
    name: String,
    settings: Settings,
}

fn word(file: &mut impl Read) -> u32 {
    let mut bytes = [0; 4];
    file.read_exact(&mut bytes).unwrap();
    u32::from_le_bytes(bytes)
}

fn samples(file: &mut impl Read) -> Vec<f32> {
    (0..SAMPLE_RATE * 2 / 5)
        .map(|_| f32::from_bits(word(file)))
        .collect()
}

fn reference() -> (Vec<f32>, Vec<(Case, Vec<f32>)>) {
    let path = std::env::var_os("ACCESSRELAY_AUDIO_REFERENCE").unwrap();
    let mut file = BufReader::new(File::open(path).unwrap());
    let mut magic = [0; 8];
    file.read_exact(&mut magic).unwrap();
    assert_eq!(&magic, b"ARAUD001");
    assert_eq!(word(&mut file) as usize, SAMPLE_RATE);
    assert_eq!(word(&mut file) as usize, SAMPLE_RATE * 2 / 5);
    let input = samples(&mut file);
    assert!(input.iter().all(|x| x.is_finite() && x.abs() <= 1.0));
    let cases = [
        "clean",
        "gain",
        "muted",
        "bypass",
        "gate-compressor",
        "robot-drive",
        "bitcrusher",
        "echo",
    ];
    assert_eq!(word(&mut file) as usize, cases.len());
    let mut prepared = Vec::with_capacity(cases.len());
    for name in cases {
        let count = word(&mut file) as usize;
        assert!((1..=4096).contains(&count));
        let mut header = vec![0; count];
        file.read_exact(&mut header).unwrap();
        let case: Case = serde_json::from_slice(&header).unwrap();
        assert_eq!(case.name, name);
        assert!(case.settings.valid());
        let expected = samples(&mut file);
        assert!(expected.iter().all(|x| x.is_finite() && x.abs() <= 0.981));
        prepared.push((case, expected));
    }
    assert_eq!(file.read(&mut [0]).unwrap(), 0, "unexpected trailing data");
    (input, prepared)
}

fn compare(name: &str, size: usize, actual: &[f32], expected: &[f32]) {
    assert_eq!(actual.len(), expected.len());
    let mut peak = 0.0_f64;
    let mut at = 0;
    let mut sum = 0.0;
    for (i, (&x, &y)) in actual.iter().zip(expected).enumerate() {
        assert!(
            x.is_finite() && x.abs() <= 0.981,
            "{name}, {size}, sample {i}"
        );
        let error = (f64::from(x) - f64::from(y)).abs();
        if error > peak {
            peak = error;
            at = i;
        }
        sum += error * error;
    }
    let rms = (sum / actual.len() as f64).sqrt();
    // Require exact dry, bypass and mute output. All other cases allow
    // less than a third of one signed 16-bit PCM step at any sample.
    let (max_peak, max_rms) = if matches!(name, "clean" | "bypass" | "muted") {
        (0.0, 0.0)
    } else {
        (1e-5, 2e-6)
    };
    assert!(
        peak <= max_peak && rms <= max_rms,
        "{name}, {size}: peak {peak} at sample {at}, RMS {rms}"
    );
    eprintln!("voice {name}, block {size}: peak error {peak:.3e}, RMS error {rms:.3e}");
}

#[test]
#[ignore = "requires ACCESSRELAY_AUDIO_REFERENCE from WindowsVerification"]
fn managed_recording_parity() {
    let (input, cases) = reference();
    for (case, expected) in cases {
        let name = case.name;
        // Managed capture drains 480-sample blocks. Also exercise an odd packet
        // boundary and the 20 ms media frame without changing the reference.
        for size in [480, 137, 960] {
            let mut signal = Signal::new(case.settings, false, 0);
            let mut actual = vec![0.0; input.len()];
            for (src, dst) in input.chunks(size).zip(actual.chunks_mut(size)) {
                signal.write(src);
                assert!(signal.read(dst, true), "{name}, {size}: missing audio");
            }
            assert_eq!(
                (signal.buffered(), signal.dropped, signal.underflows),
                (0, 0, 0)
            );
            compare(&name, size, &actual, &expected);
        }
    }
}
