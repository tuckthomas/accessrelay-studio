//! Paired with WindowsVerification/RecordedOcrChecks.cs. Opt-in, synthetic,
//! CPU-only. Run the isolated test executable beside Studio's onnxruntime.dll.
use super::*;
use crate::vision::model::ort::Runtime;
use std::{
    env, fs, hint::black_box, io::Read, os::windows::fs::OpenOptionsExt, path::Path, time::Instant,
};
use windows::Win32::{
    Foundation::FILETIME,
    System::Threading::{GetCurrentProcess, GetProcessTimes},
};

struct Reference<'a>(&'a [u8]);

impl<'a> Reference<'a> {
    fn take(&mut self, len: usize) -> &'a [u8] {
        let (bytes, rest) = self.0.split_at_checked(len).expect("short OCR reference");
        self.0 = rest;
        bytes
    }

    fn count(&mut self, max: usize) -> usize {
        let n = u32::from_le_bytes(self.take(4).try_into().unwrap()) as usize;
        assert!(n <= max, "invalid OCR reference count {n}");
        n
    }

    fn text(&mut self) -> &'a str {
        let n = self.count(512);
        std::str::from_utf8(self.take(n)).unwrap()
    }

    fn number(&mut self) -> f64 {
        let n = f64::from_le_bytes(self.take(8).try_into().unwrap());
        assert!(n.is_finite());
        n
    }

    fn tensor(&mut self, input: &[f32], case: usize, stage: &str) {
        let expected = self.take(input.len() * 4).chunks_exact(4);
        for (i, (bytes, &value)) in expected.zip(input).enumerate() {
            assert!(value.is_finite());
            assert_eq!(bytes, value.to_le_bytes(), "frame {case} {stage} float {i}");
        }
    }
}

// The model directory is supplied separately from the reference. Pin each
// read-only file through session creation and require the managed SHA-256.
fn open(runtime: &std::sync::Arc<Runtime>, path: &Path, digest: &[u8]) -> Runner {
    #[link(name = "bcrypt")]
    unsafe extern "system" {
        fn BCryptHash(
            algorithm: isize,
            secret: usize,
            secret_len: u32,
            data: *const u8,
            len: u32,
            hash: *mut u8,
            capacity: u32,
        ) -> i32;
    }
    let mut file = fs::OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(path)
        .unwrap();
    let size = file.metadata().unwrap().len();
    assert!((1..=128 * 1024 * 1024).contains(&size));
    let mut bytes = Vec::with_capacity(size as usize);
    file.read_to_end(&mut bytes).unwrap();
    assert_eq!(bytes.len() as u64, size);
    let mut hash = [0; 32];
    // Windows 10+ predefined BCRYPT_SHA256_ALG_HANDLE. Both buffers remain
    // live for the call, and the bounded input length fits in a ULONG.
    const SHA256: isize = 0x41;
    let status = unsafe {
        BCryptHash(
            SHA256,
            0,
            0,
            bytes.as_ptr(),
            size as u32,
            hash.as_mut_ptr(),
            32,
        )
    };
    assert_eq!(status, 0);
    assert_eq!(hash, digest, "OCR model differs from managed reference");
    Runner::open(runtime, path, false, false).unwrap()
}

fn cpu_ticks() -> u64 {
    let ticks = |t: FILETIME| (u64::from(t.dwHighDateTime) << 32) | u64::from(t.dwLowDateTime);
    let [mut start, mut end, mut kernel, mut user] = [FILETIME::default(); 4];
    unsafe {
        GetProcessTimes(
            GetCurrentProcess(),
            &mut start,
            &mut end,
            &mut kernel,
            &mut user,
        )
        .unwrap();
    }
    ticks(kernel) + ticks(user)
}

// Match managed warm-up order, repetitions and nearest-rank percentiles.
// Kernel + user process time includes ONNX worker threads. No file I/O or
// reference comparison runs inside the measurement.
fn measure(
    reference: &mut Reference<'_>,
    stage: &str,
    images: &[Image<'_>],
    mut action: impl FnMut(Image<'_>),
) {
    let passes = reference.count(100);
    assert!(passes > 0);
    let (managed_cpu, managed_p50, managed_p95) =
        (reference.number(), reference.number(), reference.number());
    let mut wall = vec![0.; images.len() * passes];
    for _ in 0..2 {
        for &image in images {
            action(image);
        }
    }
    let start = cpu_ticks();
    for (i, sample) in wall.iter_mut().enumerate() {
        let image = images[i % images.len()];
        let at = Instant::now();
        action(image);
        *sample = at.elapsed().as_secs_f64() * 1e6;
    }
    let cpu = (cpu_ticks() - start) as f64 / 10. / wall.len() as f64;
    assert!(
        cpu > 0. && managed_cpu > 0.,
        "process CPU below clock resolution"
    );
    wall.sort_unstable_by(f64::total_cmp);
    let n = wall.len();
    let (p50, p95) = (wall[(n - 1) / 2], wall[(95 * n).div_ceil(100) - 1]);
    println!(
        "{stage} n={n} managed/rust process_cpu_us/frame={managed_cpu:.2}/{cpu:.2} wall_us_p50={managed_p50:.2}/{p50:.2} wall_us_p95={managed_p95:.2}/{p95:.2}"
    );
}

#[test]
#[ignore = "needs synthetic managed OCR reference, matching model files and the bundled CPU runtime"]
fn compare_managed_ocr() {
    let source = env::var_os("ACCESSRELAY_OCR_REFERENCE").expect("ACCESSRELAY_OCR_REFERENCE");
    let models = env::var_os("ACCESSRELAY_OCR_MODELS").expect("ACCESSRELAY_OCR_MODELS");
    let root = Path::new(&models);
    assert!(fs::metadata(&source).unwrap().len() <= 32 * 1024 * 1024);
    let bytes = fs::read(source).unwrap();
    let mut reference = Reference(&bytes);
    assert_eq!(reference.take(8), b"AROCR001");
    let runtime = Runtime::load().unwrap();
    let detector = open(&runtime, &root.join("text-det.onnx"), reference.take(32));
    let recognizer = open(&runtime, &root.join("text-rec.onnx"), reference.take(32));
    let mut ocr = Ocr::new(detector, recognizer).unwrap();
    let threads = std::thread::available_parallelism().map_or(1, |n| n.get().min(4));
    assert_eq!(
        reference.count(4),
        threads,
        "managed and Rust CPU thread settings differ"
    );
    let (w, h) = (reference.count(2048), reference.count(2048));
    let target = [reference.count(1536), reference.count(1536)];
    let [tw, th] = target;
    let count = reference.count(16);
    let mut images = Vec::with_capacity(count);
    let mut lines = Vec::new();
    let (mut hits, mut labels, mut emitted, mut exact) = (0, 0, 0, 0);
    let (mut pixels, mut boxes, mut rec_inputs, mut blanks) = (0, 0, 0, 0);
    for case in 0..count {
        let image = Image {
            pixels: reference.take(w * h * 4),
            w,
            h,
        };
        assert!(image.valid());
        images.push(image);
        let truth = (0..reference.count(64))
            .map(|_| reference.text())
            .collect::<Vec<_>>();
        assert!(ocr.read(image, &mut lines, || false).unwrap());
        assert_eq!(reference.count(64), lines.len(), "frame {case} line count");
        for line in &lines {
            assert_eq!(
                reference.text(),
                line.text.read().unwrap(),
                "frame {case} decoded text"
            );
            assert_eq!(
                reference.number(),
                line.confidence,
                "frame {case} confidence"
            );
            let bounds = Region {
                left: reference.number(),
                top: reference.number(),
                width: reference.number(),
                height: reference.number(),
            };
            assert_eq!(
                bounds, line.bounds,
                "frame {case} connected component bounds"
            );
        }
        let matches = truth
            .iter()
            .filter(|&&label| lines.iter().any(|line| line.text.read().unwrap() == label))
            .count();
        hits += matches;
        labels += truth.len();
        emitted += lines.len();
        exact += usize::from(matches == truth.len() && matches == lines.len());
        if truth.is_empty() {
            blanks += 1;
            assert!(lines.is_empty(), "stale OCR output on blank input");
        }

        // Re-requesting an unchanged CPU shape borrows the actual input from
        // Runner::prepare without clearing it. The detector mask covers all
        // foreground components, even those later filtered by shape or score.
        let input = ocr.detector.prepare(&[1, 3, th as i64, tw as i64]).unwrap();
        reference.tensor(input, case, "detector");
        let visited = reference.count(1536 * 1536);
        assert_eq!(visited, ocr.components.visited.len());
        let mask = reference.take(visited);
        assert!(
            mask == ocr.components.visited,
            "frame {case} detector component mask"
        );
        pixels += visited;
        boxes += ocr.components.boxes.len();
        if !lines.is_empty() {
            let last = ocr.recognizer.prepare(&[1, 3, 48, 320]).unwrap();
            reference.tensor(last, case, "last recognizer");
            rec_inputs += 1;
        }
    }
    assert_eq!(
        (count, labels, blanks),
        (5, 12, 1),
        "incomplete synthetic corpus"
    );
    assert!(hits > 0 && rec_inputs > 0, "no matching rendered text");
    println!(
        "paired OCR cpu_threads={threads} debug={} exact_lines={hits}/{labels} emitted={emitted} exact_frames={exact}/{count} mask_pixels={pixels} candidate_boxes={boxes} detector_tensors={count} last_recognizer_tensors={rec_inputs}",
        cfg!(debug_assertions)
    );
    let mut sampler = Sampler::default();
    let mut tensor = vec![0.; tw * th * 3];
    measure(&mut reference, "detector_resize", &images, |image| {
        sampler
            .fill(
                image,
                Region::FULL,
                target,
                target,
                Normalize::Bgr(1. / 127.5, -1.),
                &mut tensor,
            )
            .unwrap();
        black_box(&tensor);
    });
    measure(&mut reference, "full_ocr", &images, |image| {
        assert!(ocr.read(image, &mut lines, || false).unwrap());
        black_box(&lines);
    });
    assert!(reference.0.is_empty(), "trailing OCR reference data");
}
