use super::{
    acoustic::{Analyzer, FRAME, Frame, Segmenter},
    rate::Filter,
    wire,
};
fn signal(at: i64, level: i16) -> Frame {
    Frame {
        samples: [level; FRAME],
        at,
    }
}
#[test]
fn endpoints_preserve_two_lead_frames_and_trim_six_quiet_frames() {
    let mut segmenter = Segmenter::new(0.015);
    for t in 1..=3 {
        assert!(segmenter.push(signal(t, 0)).is_none());
    }
    for t in 4..=6 {
        assert!(segmenter.push(signal(t, 1200)).is_none());
    }
    for t in 7..=11 {
        assert!(segmenter.push(signal(t, 0)).is_none());
    }
    let utterance = segmenter.push(signal(12, 0)).unwrap();
    assert_eq!(
        (utterance.onset, utterance.end, utterance.pcm.len()),
        (2, 6, 5 * FRAME)
    );
    let mut analyzer = Analyzer::new();
    let reference = analyzer.extract(utterance.pcm).clone();
    assert!(reference.valid());
    assert!(reference.similarity(&reference) > 0.99);
    let other = analyzer.extract(&[1000; FRAME * 10]);
    assert_eq!(reference.similarity(other), 0.);
}
#[test]
fn continuous_noise_cannot_turn_into_a_late_command() {
    let mut segmenter = Segmenter::new(0.01);
    for t in 1..=115 {
        assert!(segmenter.push(signal(t, 2000)).is_none());
    }
    for t in 116..=121 {
        assert!(segmenter.push(signal(t, 0)).is_none());
    }
    for t in 122..=124 {
        assert!(segmenter.push(signal(t, 2200)).is_none());
    }
    for t in 125..=129 {
        assert!(segmenter.push(signal(t, 0)).is_none());
    }
    let utterance = segmenter.push(signal(130, 0)).unwrap();
    assert_eq!((utterance.onset, utterance.end), (122, 124));
}
#[test]
fn bounded_binary_messages_fail_closed() {
    for count in [-1_i32, 48001] {
        assert!(wire::length(&mut count.to_le_bytes().as_slice(), 48000).is_err());
    }
    let mut samples = [0.; 1];
    assert!(wire::read_f32(&mut f32::NAN.to_le_bytes().as_slice(), &mut samples).is_err());
    assert!(wire::read_f32(&mut [1, 2, 3].as_slice(), &mut samples).is_err());
    let mut bytes = Vec::new();
    wire::text(&mut bytes, "Voice settings").unwrap();
    assert_eq!(
        wire::string(&mut bytes.as_slice(), 1024).unwrap(),
        "Voice settings"
    );
    assert!(wire::string(&mut bytes.as_slice(), 4).is_err());
}
#[test]
fn whole_and_sliced_speech_resampling_agree() {
    let input = vec![0.25; 4410];
    let all = Filter::convert(&input, 44100, 48000);
    assert_eq!(all.len(), 4800);
    let mut slice = [0.; 128];
    Filter::new(44100, 48000).apply(&input, 379, &mut slice);
    assert_eq!(&all[379..507], &slice);
    assert!(slice.iter().all(|v| (v - 0.25).abs() < 0.0001));
}

#[test]
fn equal_duration_personal_sounds_are_distinguished_by_spectrum() {
    // Same 200 ms reference tones and thresholds as VoiceCommandVerification.Run.
    let tone = |hz: f64| -> Vec<i16> {
        (0..10 * FRAME)
            .map(|i| {
                let phase = std::f64::consts::TAU * hz * i as f64 / 16_000.;
                (14_000. * phase.sin()) as i16
            })
            .collect()
    };
    let mut analyzer = Analyzer::new();
    let reference = analyzer.extract(&tone(440.)).clone();
    let other = analyzer.extract(&tone(1600.));
    assert!(reference.valid() && other.valid());
    assert!(reference.similarity(&reference) >= 0.999);
    assert!(reference.similarity(other) <= 0.9);

    // Reject a persisted template whose duration does not match its frame count.
    let mut saved = serde_json::to_value(&reference).unwrap();
    assert_eq!(saved["durationMs"], 200);
    saved["durationMs"] = 220.into();
    let bad: super::acoustic::Template = serde_json::from_value(saved).unwrap();
    assert!(!bad.valid());
}
