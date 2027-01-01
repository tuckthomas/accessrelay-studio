//! Offline 48 kHz mono work budgets. Timing starts immediately before the
//! native queue write and stops after the corresponding output block. No
//! device wait, network, codec or helper process is involved.
use super::{Case, SAMPLE_RATE, Settings, Signal, compare, reference};
use crate::audio::{
    OPUS_FRAME_SAMPLES,
    capture::BATCH,
    dsp::{REFERENCE_MS, SAMPLES_MS},
    effects::Config,
    virtual_mic::BLOCK,
};
use std::{hint::black_box, time::Instant};

mod allocations {
    use std::{
        alloc::{GlobalAlloc, Layout, System},
        cell::Cell,
    };

    // This module is only compiled under audio::media's cfg(test). Resolve
    // directly to System in ordinary test binaries. Cargo tracks option_env!
    // and rebuilds this crate for the dedicated allocation run.
    pub(super) const ENABLED: bool = match option_env!("ACCESSRELAY_MEASURE_DSP_ALLOC") {
        Some(value) => matches!(value.as_bytes(), b"1"),
        None => false,
    };
    struct Select<const ACTIVE: bool>;
    trait Choice {
        type Alloc: GlobalAlloc;
        const VALUE: Self::Alloc;
    }
    impl Choice for Select<false> {
        type Alloc = System;
        const VALUE: Self::Alloc = System;
    }
    impl Choice for Select<true> {
        type Alloc = Counting;
        const VALUE: Self::Alloc = Counting;
    }
    #[global_allocator]
    static ALLOC: <Select<ENABLED> as Choice>::Alloc = <Select<ENABLED> as Choice>::VALUE;

    struct Counting;
    thread_local! {
        static CALLS: Cell<Option<(u64, u64)>> = const { Cell::new(None) };
    }
    fn note(alloc: u64, free: u64) {
        // Native TLS, constant initialization, no drop glue or heap access.
        let _ = CALLS.try_with(|slot| {
            if let Some((a, f)) = slot.get() {
                slot.set(Some((a.saturating_add(alloc), f.saturating_add(free))));
            }
        });
    }
    // Safety: all requests, layouts and pointers are forwarded to System
    // unchanged. The counters neither allocate nor unwind.
    unsafe impl GlobalAlloc for Counting {
        unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
            note(1, 0);
            unsafe { System.alloc(layout) }
        }
        unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
            note(1, 0);
            unsafe { System.alloc_zeroed(layout) }
        }
        unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, size: usize) -> *mut u8 {
            note(1, 0);
            unsafe { System.realloc(ptr, layout, size) }
        }
        unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
            note(0, 1);
            unsafe { System.dealloc(ptr, layout) }
        }
    }

    pub(super) fn count(action: impl FnOnce()) -> (u64, u64) {
        struct Reset;
        impl Drop for Reset {
            fn drop(&mut self) {
                CALLS.set(None);
            }
        }
        let _reset = Reset;
        CALLS.set(Some((0, 0)));
        action();
        CALLS.get().unwrap()
    }
}

const SIZES: [usize; 5] = [137, 240, BLOCK, OPUS_FRAME_SAMPLES, BATCH];
const ROUNDS: usize = if cfg!(debug_assertions) { 100 } else { 300 };

fn render(signal: &mut Signal, input: &[f32], width: usize, out: &mut [f32]) {
    assert_eq!(input.len(), out.len());
    for (src, dst) in input.chunks(width).zip(out.chunks_mut(width)) {
        signal.write(src);
        assert!(signal.read(dst, true), "unexpected unprimed voice block");
    }
}

// Added native-only workloads cover the FFT paths absent from the managed
// corpus. Neither uses a pitch estimator whose analysis depends on block size.
fn spectral_cases() -> [Case; 2] {
    [
        Case {
            name: "spectral-cleanup".into(),
            settings: Settings {
                effects: Config {
                    low_cut_hz: 80.,
                    hum_hz: 60,
                    noise_reduction: 0.7,
                    de_esser: 0.4,
                    gate_threshold_db: -48.,
                    compressor_threshold_db: -14.,
                    pre_eq_db: [1.; 10],
                    post_eq_db: [-1.; 10],
                    ..Config::default()
                },
                ..Settings::default()
            },
        },
        Case {
            name: "pitch-harmony".into(),
            settings: Settings {
                pitch_semitones: 3.,
                effects: Config {
                    formant_semitones: -1.,
                    harmony: 0.6,
                    detune: 0.2,
                    echo: 0.2,
                    echo_ms: 80.,
                    reverb: 0.2,
                    mix: 0.8,
                    ..Config::default()
                },
                ..Settings::default()
            },
        },
    ]
}

fn probe(case: &Case) {
    let mut pulse = vec![0.; SAMPLE_RATE / 4];
    pulse[0] = 0.5;
    let mut result = vec![0.; pulse.len()];
    render(
        &mut Signal::new(case.settings, false, 0),
        &pulse,
        BLOCK,
        &mut result,
    );
    // First response above -80 dBFS and strongest response to a single
    // impulse, not estimates of capture-to-playback latency.
    let onset = result.iter().position(|x| x.abs() >= 1e-4);
    assert_eq!(onset.is_none(), case.settings.muted);
    if let Some(first) = onset {
        let (peak, _) = result
            .iter()
            .enumerate()
            .max_by(|(_, a), (_, b)| a.abs().total_cmp(&b.abs()))
            .unwrap();
        println!(
            "impulse effect={} onset_samples={first} peak_samples={peak}",
            case.name
        );
    }
}

fn continuity(name: &str, width: usize, actual: &[f32], expected: &[f32]) {
    assert_eq!(actual.len(), expected.len());
    if let Some(index) = actual
        .iter()
        .zip(expected)
        .position(|(&a, &b)| a != b || !a.is_finite() || a.abs() > 0.981)
    {
        panic!("{name} block {width} discontinuity at sample {index}");
    }
}

fn measure(case: &Case, warm: &[f32], managed: Option<&[f32]>, stream: &[f32]) {
    let name = &case.name;
    assert!(case.settings.valid());
    probe(case);
    // The complete timed sequence must match one uninterrupted 10 ms native
    // stream, including all block boundaries, with no reset after warm-up.
    let mut reference = Signal::new(case.settings, false, 0);
    let mut warm_reference = vec![0.; warm.len()];
    render(&mut reference, warm, BLOCK, &mut warm_reference);
    let mut expected = vec![0.; stream.len()];
    render(&mut reference, stream, BLOCK, &mut expected);
    assert_eq!(expected.iter().all(|x| *x == 0.), case.settings.muted);

    for width in SIZES {
        let mut signal = Signal::new(case.settings, false, 0);
        let mut first = vec![0.; warm.len()];
        render(&mut signal, warm, width, &mut first);
        continuity(name, width, &first, &warm_reference);
        if let Some(managed) = managed {
            compare(name, width, &first, managed);
        }

        let input = &stream[..width * ROUNDS];
        let mut output = vec![0.; input.len()];
        let mut times = [0_u64; ROUNDS];
        for ((src, dst), time) in input
            .chunks_exact(width)
            .zip(output.chunks_exact_mut(width))
            .zip(&mut times)
        {
            let at = Instant::now();
            signal.write(src);
            let complete = signal.read(dst, true);
            *time = at.elapsed().as_nanos() as u64;
            assert!(complete, "{name} missing block of {width}");
        }
        continuity(name, width, &output, &expected[..output.len()]);
        if allocations::ENABLED {
            // Keep TLS activation and the positive control out of timing.
            let (alloc, free) = allocations::count(|| {
                render(&mut signal, input, width, &mut output);
                black_box(&output);
            });
            assert_eq!((alloc, free), (0, 0), "{name} heap traffic for {width}");
        }
        assert_eq!(
            (signal.buffered(), signal.dropped, signal.underflows),
            (0, 0, 0)
        );

        times.sort_unstable();
        let percentile = |p: usize| times[(p * ROUNDS).div_ceil(100) - 1] as f64 / 1000.;
        let budget = width as f64 * 1e6 / SAMPLE_RATE as f64;
        let over = times
            .iter()
            .filter(|&&ns| ns as f64 > budget * 1000.)
            .count();
        let max = percentile(100);
        let throughput = input.len() as f64 * 1e9 / times.iter().sum::<u64>() as f64;
        assert!(throughput.is_finite());
        println!(
            "voice_budget effect={name} block={width} n={ROUNDS} samples_s={throughput:.0} realtime_x={:.2} p50_us={:.2} p95_us={:.2} p99_us={:.2} max_us={max:.2} budget_us={budget:.2} over_budget={over} worst_over_us={:.2} dropped=0 underflows=0 heap_calls={}",
            throughput / SAMPLE_RATE as f64,
            percentile(50),
            percentile(95),
            percentile(99),
            (max - budget).max(0.),
            if allocations::ENABLED {
                "0"
            } else {
                "unmeasured"
            }
        );
    }
}

#[test]
#[ignore = "requires ACCESSRELAY_AUDIO_REFERENCE from WindowsVerification"]
fn measure_live_blocks() {
    assert!(
        allocations::ENABLED || std::env::var_os("ACCESSRELAY_MEASURE_DSP_ALLOC").is_none(),
        "rebuild the Rust test binary with ACCESSRELAY_MEASURE_DSP_ALLOC=1"
    );
    if allocations::ENABLED {
        let (alloc, free) = allocations::count(|| drop(black_box(Box::new(7_u32))));
        assert!(alloc > 0 && free > 0, "inactive allocation counter");
    }
    let (input, cases) = reference();
    let stream: Vec<_> = input.iter().copied().cycle().take(BATCH * ROUNDS).collect();
    println!(
        "voice_workload rate={SAMPLE_RATE} warmup_samples={} native_reference_block={BLOCK} debug={} allocation_probe={}",
        input.len(),
        cfg!(debug_assertions),
        allocations::ENABLED,
    );
    for (case, expected) in &cases {
        measure(case, &input, Some(expected), &stream);
    }
    for case in spectral_cases() {
        measure(&case, &input, None, &stream);
    }
}

// A converter reply is 160 ms. Reproduce a stalled producer followed by
// a stalled consumer on the real 900 ms reference queue, without a model.
#[test]
fn delayed_replies_reprime_and_a_stalled_sink_retains_only_recent_audio() {
    const REPLY: usize = 160 * SAMPLES_MS;
    const CAPACITY: usize = REFERENCE_MS * SAMPLES_MS;
    let mut signal = Signal::new(Settings::default(), true, 40);
    let mut block = [0.; BLOCK];
    signal.write(&vec![0.25; REPLY]);
    for _ in 0..REPLY / BLOCK {
        assert!(signal.read(&mut block, false));
        assert_eq!(block, [0.25; BLOCK]);
    }
    for _ in 0..REPLY / BLOCK {
        assert!(signal.read(&mut block, false));
        assert_eq!(block, [0.; BLOCK]);
    }
    assert_eq!(signal.underflows, 1);
    signal.write(&[-0.25; BLOCK]);
    assert!(signal.read(&mut block, false));
    assert_eq!(block, [0.; BLOCK]);
    assert_eq!(signal.buffered(), BLOCK);
    signal.write(&[-0.25; 3 * BLOCK]);
    for _ in 0..4 {
        assert!(signal.read(&mut block, false));
        assert_eq!(block, [-0.25; BLOCK]);
    }

    let burst: Vec<f32> = (1..=6)
        .flat_map(|i| std::iter::repeat_n(i as f32 / 8., REPLY))
        .collect();
    for reply in burst.chunks_exact(REPLY) {
        signal.write(reply);
        assert!(signal.buffered() <= CAPACITY);
    }
    let lost = burst.len() - CAPACITY;
    assert_eq!(signal.dropped, lost as u64);
    for recent in burst[lost..].chunks_exact(BLOCK) {
        assert!(signal.read(&mut block, true));
        assert_eq!(block, recent);
    }
    assert_eq!((signal.buffered(), signal.underflows), (0, 1));
    // Fence queued samples at a discontinuity even with a full reply pending.
    signal.write(&vec![0.5; REPLY]);
    signal.clear(true, 40);
    assert!(!signal.read(&mut block, true));
    signal.write(&vec![-0.5; REPLY]);
    assert!(signal.read(&mut block, true));
    assert_eq!(block, [-0.5; BLOCK]);
}
