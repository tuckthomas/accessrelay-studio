//! Offline verification. These fixtures do not open WASAPI, the USB helper,
//! a model or an Xbox connection.
use super::{
    capture::{BATCH, Decimator},
    dsp::{CLEAN_MS, REFERENCE_MS, SAMPLES_MS, Settings, Signal},
    effects::Config,
    pitch::{Pitch, WINDOW},
};

fn fixture(n: usize) -> Vec<f32> {
    let mut seed = 0x7812_3456_u32;
    (0..n)
        .map(|_| {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            (seed as f32 / u32::MAX as f32 - 0.5) * 0.8
        })
        .collect()
}

#[test]
fn clean_voice_is_unity_gain_until_the_soft_knee() {
    let input = [
        0.,
        0.25,
        -0.5,
        0.85,
        -0.85,
        1.2,
        -1.2,
        f32::NAN,
        f32::INFINITY,
    ];
    let mut signal = Signal::new(Settings::default(), false, 0);
    signal.write(&input);
    let mut out = [0.; 9];
    assert!(signal.read(&mut out, true));
    assert_eq!(out[..5], input[..5]);
    let expected = 0.85 + 0.13 * 0.15 / (0.13 + 0.15);
    assert!((out[5] - expected).abs() < 1e-6);
    assert_eq!(out[6], -out[5]);
    assert_eq!(out[7..], [0., 0.]);
    assert_eq!(signal.buffered(), 0);
}

#[test]
fn queue_rejects_partial_blocks_then_fades_and_reprimes_after_underflow() {
    let mut s = Signal::new(Settings::default(), false, 20);
    let mut out = [0.; 480];
    s.write(&[0.3; 720]);
    assert!(!s.read(&mut out, true));
    assert_eq!(s.buffered(), 720);
    s.write(&[0.3; 360]);
    assert!(s.read(&mut out, true));
    assert!(s.read(&mut out, true));
    assert!(!s.read(&mut out, true));
    assert!(s.read(&mut out, false));
    assert_eq!(s.underflows, 1);
    assert_eq!(out[0], 0.3);
    assert!(out[88] > out[118]);
    assert!(out[119..].iter().all(|&x| x == 0.));
    s.write(&[0.3; 480]);
    assert!(!s.read(&mut out, true));
}

#[test]
fn overrun_retains_only_the_latest_audio_and_clear_drops_old_reference() {
    let mut s = Signal::new(Settings::default(), false, 0);
    s.write(&[0.1; 240]);
    s.write(&[0.25; CLEAN_MS * SAMPLES_MS + 96]);
    assert_eq!(s.dropped, 336);
    let mut out = [0.; 480];
    assert!(s.read(&mut out, true));
    assert_eq!(out, [0.25; 480]);
    s.clear(true, 0);
    s.write(&vec![0.2; REFERENCE_MS * SAMPLES_MS + 1]);
    assert_eq!(s.buffered(), REFERENCE_MS * SAMPLES_MS);
    s.clear(false, 0);
    assert!(!s.read(&mut out, true));
}

#[test]
fn mute_boundary_discards_echo_and_vocoder_history() {
    let mut settings = Settings {
        preset: 3,
        effects: Config {
            echo: 1.,
            echo_ms: 30.,
            reverb: 0.8,
            ..Config::default()
        },
        ..Settings::default()
    };
    let mut s = Signal::new(settings, false, 0);
    let mut out = [0.; 480];
    for _ in 0..20 {
        s.write(&[0.5; 480]);
        assert!(s.read(&mut out, true));
    }
    settings.muted = true;
    s.set(settings);
    s.clear(false, 0);
    s.write(&[0.5; 480]);
    assert!(s.read(&mut out, true));
    assert_eq!(out, [0.; 480]);
    settings.muted = false;
    s.set(settings);
    s.clear(false, 0);
    for _ in 0..20 {
        s.write(&[0.; 480]);
        assert!(s.read(&mut out, true));
        assert_eq!(out, [0.; 480]);
    }
}

#[test]
fn stateful_fir_is_independent_of_capture_packet_partition() {
    let input = fixture(BATCH);
    let mut complete = [0; 960];
    let mut decimator = Decimator::default();
    assert_eq!(decimator.convert(&input, &mut complete), 960);
    for width in [1, 5, 73, 127, 480, 500, 960] {
        let mut decimator = Decimator::default();
        let mut actual = Vec::new();
        for chunk in input.chunks(width) {
            let mut out = [0; 960];
            let n = decimator.convert(chunk, &mut out);
            actual.extend_from_slice(&out[..n]);
        }
        assert_eq!(actual, &complete[..]);
    }
}

#[test]
fn unity_pitch_reconstructs_input_after_the_declared_window_latency() {
    let input = fixture(8192);
    let mut output = input.clone();
    output.resize(input.len() + WINDOW, 0.);
    let mut p = Pitch::default();
    for chunk in output.chunks_mut(173) {
        p.process(chunk, 1.);
    }
    let error = input
        .iter()
        .zip(&output[WINDOW..])
        .map(|(&a, &b)| (a - b).abs())
        .fold(0_f32, f32::max);
    assert!(error < 0.005, "peak error {error}");
}

#[test]
fn full_chain_stays_finite_across_irregular_blocks_and_preset_changes() {
    let effects = Config {
        formant_semitones: 2.,
        pre_eq_db: [1.; 10],
        post_eq_db: [-1.; 10],
        low_cut_hz: 70.,
        hum_hz: 60,
        gate_threshold_db: -50.,
        compressor_threshold_db: -12.,
        de_esser: 0.5,
        noise_reduction: 0.8,
        robot: 0.4,
        distortion: 0.5,
        bit_depth: 10,
        downsample_hz: 17000,
        chorus: 0.2,
        phaser: 0.3,
        vibrato: 0.4,
        tremolo: 0.6,
        gapper: 0.2,
        growl: 0.4,
        nasal: 0.2,
        breathy: 0.4,
        underwater: 0.6,
        monotone: 0.9,
        diode: 0.3,
        octave_up: true,
        animal: 0.2,
        animal_delay_ms: 50.,
        harmony: 0.5,
        detune: 0.4,
        echo: 0.1,
        echo_ms: 30.,
        reverb: 0.4,
        mix: 0.6,
        ..Config::default()
    };
    let mut settings = Settings {
        effects,
        pitch_semitones: 1.,
        gain_db: 12.,
        ..Settings::default()
    };
    assert!(settings.valid());
    let mut signal = Signal::new(settings, false, 0);
    let input = fixture(BATCH);
    let mut out = [0.; BATCH];
    let mut nonzero = false;
    for preset in 0..5 {
        settings.preset = preset;
        signal.set(settings);
        for count in [31, 64, 128, 256, 441, 480, 960, 1024, BATCH] {
            signal.write(&input[..count]);
            assert!(signal.read(&mut out[..count], true));
            nonzero |= out[..count].iter().any(|v| v.abs() > 1e-6);
            assert!(
                out[..count]
                    .iter()
                    .all(|v| v.is_finite() && v.abs() <= 0.981)
            );
        }
    }
    assert!(nonzero);
}

#[test]
fn native_settings_enforce_the_managed_ranges() {
    let mut settings = Settings::default();
    assert!(settings.valid());
    settings.effects.echo_feedback = 0.851;
    assert!(!settings.valid());
    settings.effects = Config {
        monotone: 0.1,
        hypertone: 0.1,
        ..Config::default()
    };
    assert!(!settings.valid());
    settings.effects = Config::default();
    settings.effects.post_eq_db[9] = f32::NAN;
    assert!(!settings.valid());
    settings.effects = Config::default();
    settings.preset = 5;
    assert!(!settings.valid());
}
