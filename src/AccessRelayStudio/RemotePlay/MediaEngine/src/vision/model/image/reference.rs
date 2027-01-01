//! Source and case order match WindowsVerification/RustImageReference.cs.
use super::*;
use std::{hint::black_box, io::Read, time::Instant};

#[derive(Clone, Copy, Debug)]
enum Mode {
    Temporal,
    Pose,
    Hand,
}
const PLAYER: Region = Region {
    left: 0.137,
    top: 0.213,
    width: 0.681,
    height: 0.537,
};
const RGB: Normalize = Normalize::Temporal([0.13, -0.21, 0.37], [0.31, 0.53, 1.71]);
const RUNS: usize = 100;

fn pixels(w: usize, h: usize) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(w * h * 4);
    for y in 0..h {
        for x in 0..w {
            bytes.extend_from_slice(&[
                (11 * x + 17 * y) as u8,
                (29 * x + 7 * y) as u8,
                (3 * x + 43 * y) as u8,
                (x + y) as u8,
            ]);
        }
    }
    bytes
}

fn check(reference: &[f32], actual: &[f32]) -> f32 {
    assert_eq!(reference.len(), actual.len());
    let mut max = 0f32;
    for (i, (&a, &b)) in reference.iter().zip(actual).enumerate() {
        let delta = (b - a).abs();
        assert!(
            a.is_finite() && b.is_finite() && delta <= 2e-6 + 2e-6 * a.abs(),
            "tensor mismatch at {i}: expected {a}, got {b}"
        );
        max = max.max(delta);
    }
    max
}

#[test]
fn gradient_edges_change_of_crop_vector_tail_and_cached_coordinates() {
    let mut sampler = Sampler::default();
    let mut scalar = Sampler::default();
    for (w, h) in [(2, 3), (53, 41), (337, 193)] {
        let bytes = pixels(w, h);
        let src = Image {
            pixels: &bytes,
            w,
            h,
        };
        for (tw, th) in [(1, 1), (37, 43), (160, 160)] {
            let shape = [tw, th];
            let mut expected = vec![0.; tw * th * 3];
            let mut actual = vec![0.; tw * th * 3];
            for crop in [Region::FULL, PLAYER, Region::FULL] {
                for norm in [RGB, Normalize::Bgr(1., 0.), Normalize::Rgb(1. / 255., 0.)] {
                    scalar
                        .sample::<false>(src, crop, shape, shape, norm, &mut expected)
                        .unwrap();
                    sampler
                        .fill(src, crop, shape, shape, norm, &mut actual)
                        .unwrap();
                    check(&expected, &actual);
                }
            }
        }
    }
}

#[test]
fn nonfinite_normalization_cannot_enter_model_history() {
    for deviation in [0., -1., f32::INFINITY, f32::NAN, f32::from_bits(1)] {
        assert!(!Normalize::Temporal([0.; 3], [deviation, 1., 1.]).finite());
    }
    assert!(!Normalize::Temporal([f32::MAX; 3], [0.1; 3]).finite());
    assert!(!Normalize::Rgb(f32::MAX, 0.).finite());
}

fn measure<const VECTOR: bool>(
    mode: Mode,
    src: Image<'_>,
    crop: Region,
    target: [usize; 2],
    dst: &mut [f32],
) -> [f64; RUNS] {
    let mut sampler = Sampler::default();
    let mut thumb = Thumbnail::default();
    let mut stage = || {
        match mode {
            Mode::Temporal => sampler
                .sample::<VECTOR>(src, crop, target, target, RGB, dst)
                .unwrap(),
            Mode::Hand => sampler
                .sample::<VECTOR>(
                    src,
                    crop,
                    target,
                    target,
                    Normalize::Rgb(1. / 255., 0.),
                    dst,
                )
                .unwrap(),
            Mode::Pose => {
                let [tw, th] = target;
                thumb.copy(src, crop, src.fit(crop, tw, th)).unwrap();
                let image = thumb.image();
                let (w, h) = (image.w as f64, image.h as f64);
                let ratio = (tw as f64 / w).min(th as f64 / h);
                let content = [
                    ((w * ratio) as usize).clamp(1, tw),
                    ((h * ratio) as usize).clamp(1, th),
                ];
                dst.fill(114.);
                sampler
                    .sample::<VECTOR>(
                        image,
                        Region::FULL,
                        content,
                        target,
                        Normalize::Bgr(1., 0.),
                        dst,
                    )
                    .unwrap();
            }
        }
        black_box(&*dst);
    };
    for _ in 0..12 {
        stage();
    }
    std::array::from_fn(|_| {
        let start = Instant::now();
        stage();
        start.elapsed().as_secs_f64() * 1e6
    })
}

fn percentiles(mut us: [f64; RUNS]) -> [f64; 3] {
    assert!(us.iter().all(|v| v.is_finite() && *v >= 0.));
    us.sort_unstable_by(f64::total_cmp);
    [(us[49] + us[50]) / 2., us[94], us[98]]
}

fn read<const N: usize>(file: &mut impl Read) -> [u8; N] {
    let mut data = [0; N];
    file.read_exact(&mut data)
        .expect("truncated reference corpus");
    data
}

#[test]
#[ignore = "Requires a matching --rust-image-reference file and an idle machine"]
fn managed_and_native_image_measurements() {
    assert!(
        !cfg!(debug_assertions),
        "use an optimized test build for timing"
    );
    let path =
        std::env::var_os("ACCESSRELAY_IMAGE_REFERENCE").expect("set ACCESSRELAY_IMAGE_REFERENCE");
    let mut file = std::io::BufReader::new(std::fs::File::open(path).unwrap());
    assert_eq!(&read::<8>(&mut file), b"ARIMG001");
    #[cfg(target_arch = "x86_64")]
    let avx2 = std::arch::is_x86_feature_detected!("avx2");
    #[cfg(not(target_arch = "x86_64"))]
    let avx2 = false;
    let mut case = |mode: Mode, w: usize, h: usize, tw: usize, th: usize| {
        let bytes = pixels(w, h);
        let src = Image {
            pixels: &bytes,
            w,
            h,
        };
        for (index, crop) in [Region::FULL, PLAYER].into_iter().enumerate() {
            for expected in [mode as usize, w, h, tw, th, index] {
                assert_eq!(
                    u32::from_le_bytes(read(&mut file)) as usize,
                    expected,
                    "unexpected case layout"
                );
            }
            let managed = std::array::from_fn(|_| f64::from_le_bytes(read(&mut file)));
            let mut values = vec![0.; 3 * tw * th];
            let mut expected = values.clone();
            for x in &mut expected {
                *x = f32::from_le_bytes(read(&mut file));
            }
            let scalar = measure::<false>(mode, src, crop, [tw, th], &mut values);
            let a = check(&expected, &values);
            values.fill(f32::NAN);
            let native = measure::<true>(mode, src, crop, [tw, th], &mut values);
            let b = check(&expected, &values);
            println!(
                "{mode:?} {w}x{h} -> {tw}x{th} crop={index} AVX2={avx2} max_error={} p50/p95/p99_us managed={:?} scalar={:?} native={:?}",
                a.max(b),
                percentiles(managed),
                percentiles(scalar),
                percentiles(native)
            );
        }
    };
    for (w, h) in [(2, 3), (53, 41), (337, 193)] {
        for (tw, th) in [(1, 1), (37, 43), (160, 160)] {
            case(Mode::Temporal, w, h, tw, th);
        }
    }
    for size in [416, 640] {
        case(Mode::Pose, 2560, 1440, size, size);
    }
    case(Mode::Hand, 337, 193, 224, 224);
    assert_eq!(file.read(&mut [0]).unwrap(), 0, "trailing reference data");
}
