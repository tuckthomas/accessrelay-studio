//! Offline, serialized wall times. Inputs are synthetic, already-resident
//! D3D11 textures, like a capture pool. Include Surface::copy and its Flush,
//! not texture creation, shader compilation, model loading or inference.
use super::*;
use crate::platform::Library;
use serde_json::{Value, json};
use std::{io::Read, time::Instant};

mod pose;

const WARM: usize = 12;
const RUNS: usize = 100;
const DEPTH: usize = 4; // Matches WindowsVerification/CudaPreprocessingProbe.
const QHD: [u32; 2] = [2560, 1440];
const TEMPORAL: u32 = 0;
const POSE: u32 = 1;

struct Reference {
    cpu_us: [f64; RUNS],
    tensor: Vec<f32>,
}
struct Case {
    shape: [u32; 2],
    size: [u32; 2],
    crop: Region,
    reference: Option<Reference>,
}

// Read only the matched prefix of RustImageReference.cs. Dimensions and
// allocation sizes always come from this fixed plan, never the input file.
fn references(mode: u32) -> Vec<Case> {
    assert!(!cfg!(debug_assertions), "use an optimized test build");
    let path = std::env::var_os("ACCESSRELAY_IMAGE_REFERENCE")
        .expect("set ACCESSRELAY_IMAGE_REFERENCE to a --rust-image-reference file");
    let mut file = std::io::BufReader::new(std::fs::File::open(path).unwrap());
    fn bytes<const N: usize>(file: &mut impl Read) -> [u8; N] {
        let mut b = [0; N];
        file.read_exact(&mut b).expect("truncated ARIMG001 file");
        b
    }
    assert_eq!(bytes::<8>(&mut file), *b"ARIMG001");
    let mut cases = Vec::new();
    let mut read = |kind: u32, shape @ [w, h]: [u32; 2], size @ [tw, th]: [u32; 2]| {
        for (index, crop) in [Region::FULL, CROP].into_iter().enumerate() {
            for field in [kind, w, h, tw, th, index as u32] {
                assert_eq!(u32::from_le_bytes(bytes(&mut file)), field, "case layout");
            }
            let cpu_us = std::array::from_fn(|_| f64::from_le_bytes(bytes(&mut file)));
            let tensor = (0..3 * tw * th)
                .map(|_| f32::from_le_bytes(bytes(&mut file)))
                .collect();
            if kind == mode {
                cases.push(Case {
                    shape,
                    size,
                    crop,
                    reference: Some(Reference { cpu_us, tensor }),
                });
            }
        }
    };
    for shape in [[2, 3], [53, 41], [337, 193]] {
        for size in [[1, 1], [37, 43], [160, 160]] {
            read(TEMPORAL, shape, size);
        }
    }
    if mode == POSE {
        for side in [416, 640] {
            read(POSE, QHD, [side, side]);
        }
    }
    cases
}

fn check(expected: &[f32], actual: &[f32]) -> f32 {
    assert_eq!(expected.len(), actual.len());
    let mut max = 0f32;
    for (i, (&a, &b)) in expected.iter().zip(actual).enumerate() {
        let error = (b - a).abs();
        assert!(
            a.is_finite() && b.is_finite() && error <= 2e-6 + 2e-6 * a.abs(),
            "tensor element {i}, expected {a}, received {b}"
        );
        max = max.max(error);
    }
    max
}

fn stats(mut us: [f64; RUNS]) -> Value {
    assert!(us.iter().all(|v| v.is_finite() && *v >= 0.));
    us.sort_unstable_by(f64::total_cmp);
    json!({"p50": (us[49] + us[50]) * 0.5, "p95": us[94], "p99": us[98], "max": us[99]})
}

// Timings are successive CPU boundaries, not GPU timestamps. Work submitted
// asynchronously is charged to the stage that actually waits for completion.
fn measure(
    case: &Case,
    name: &str,
    stages: [&str; 2],
    mut frame: impl FnMut(usize) -> Result<[Instant; 4]>,
) -> Result<Value> {
    for i in 0..WARM {
        frame(i)?;
    }
    let mut times = [[0.; RUNS]; 4];
    let start = Instant::now();
    for i in 0..RUNS {
        let [a, b, c, d] = frame(WARM + i)?;
        for (dst, interval) in times.iter_mut().zip([b - a, c - b, d - c, d - a]) {
            dst[i] = interval.as_secs_f64() * 1e6;
        }
    }
    let fps = RUNS as f64 / start.elapsed().as_secs_f64();
    let mut report = json!({
        "benchmark":name, "source":case.shape, "target":case.size,
        "crop":u32::from(case.crop != Region::FULL), "warmup":WARM, "samples":RUNS,
        "managedCpuUs":case.reference.as_ref().map(|r| stats(r.cpu_us)),
        "captureCopySubmitUs":stats(times[0]), "totalUs":stats(times[3]),
        "serialFramesPerSecond":fps,
    });
    report[stages[0]] = stats(times[1]);
    report[stages[1]] = stats(times[2]);
    Ok(report)
}

// Independent scalar interpolation in f64 on the model's virtual 256 grid.
fn scalar(case: &Case, pixels: &[u8]) -> Vec<f32> {
    let [w, h] = case.shape;
    let [tw, th] = case.size;
    let plane = (tw * th) as usize;
    let mut out = vec![0.; 3 * plane];
    let axis = |at: u32, n: u32, src: u32, origin: f64, span: f64| {
        let p = ((at as f64 + 0.5) * 256. / n as f64 - 0.5).clamp(0., 255.);
        let sample = |i: f64| {
            (((origin + (i.min(255.) + 0.5) / 256. * span) * src as f64) as u32).min(src - 1)
        };
        (sample(p.floor()), sample(p.floor() + 1.), p.fract())
    };
    for y in 0..th {
        let (t, b, dy) = axis(y, th, h, case.crop.top, case.crop.height);
        for x in 0..tw {
            let (l, r, dx) = axis(x, tw, w, case.crop.left, case.crop.width);
            for c in 0..3 {
                let at = |x: u32, y: u32| pixels[4 * (y * w + x) as usize + 2 - c] as f64;
                let row = |y| (1. - dx) * at(l, y) + dx * at(r, y);
                let unit = ((1. - dy) * row(t) + dy * row(b)) / 255.;
                out[c * plane + (y * tw + x) as usize] =
                    ((unit - MEAN[c] as f64) / DEV[c] as f64) as f32;
            }
        }
    }
    out
}

// Keep registration, shifting, mapping, copying and synchronization in the
// production CUDA implementation. Only observe the boundary after render().
struct Timed {
    memory: Memory,
    entered: Mutex<Option<Instant>>,
}
impl History for Timed {
    type Slot = Registration;
    fn register(&self, buffer: &ID3D11Buffer) -> Result<Registration> {
        self.memory.register(buffer)
    }
    fn store(&self, slot: &Registration, index: usize, shift: bool) -> Result<()> {
        let start = Instant::now();
        self.memory.store(slot, index, shift)?;
        *self.entered.lock().unwrap() = Some(start);
        Ok(())
    }
}

// Copy the actual CUDA input tensor back only after the throughput run.
// Resolve the owning context via the unified-addressing allocation instead
// of changing the worker's thread context or adding a live readback hook.
fn read_history(memory: &Memory) -> (Vec<f32>, Value) {
    let mut data = vec![f32::NAN; memory.bytes / std::mem::size_of::<f32>()];
    assert_eq!(std::mem::size_of_val(data.as_slice()), memory.bytes);
    let lib = Library::system("nvcuda.dll").expect("CUDA driver");
    let mut times = [0.; RUNS];
    // SAFETY: Windows x64 CUDA driver signatures. Memory owns the live
    // allocation and context until after the synchronous copy and pop.
    unsafe {
        let attribute: unsafe extern "system" fn(*mut std::ffi::c_void, i32, u64) -> i32 =
            lib.proc(c"cuPointerGetAttribute").unwrap();
        let push: unsafe extern "system" fn(isize) -> i32 =
            lib.proc(c"cuCtxPushCurrent_v2").unwrap();
        let pop: unsafe extern "system" fn(*mut isize) -> i32 =
            lib.proc(c"cuCtxPopCurrent_v2").unwrap();
        let copy: unsafe extern "system" fn(*mut std::ffi::c_void, u64, usize) -> i32 =
            lib.proc(c"cuMemcpyDtoH_v2").unwrap();
        let mut owner = 0isize;
        const CU_POINTER_ATTRIBUTE_CONTEXT: i32 = 1;
        assert_eq!(
            attribute(
                std::ptr::from_mut(&mut owner).cast(),
                CU_POINTER_ATTRIBUTE_CONTEXT,
                memory.input
            ),
            0
        );
        assert_ne!(owner, 0);
        assert_eq!(push(owner), 0);
        let mut result = copy(data.as_mut_ptr().cast(), memory.input, memory.bytes);
        for sample in &mut times {
            if result != 0 {
                break;
            }
            let start = Instant::now();
            result = copy(data.as_mut_ptr().cast(), memory.input, memory.bytes);
            *sample = start.elapsed().as_secs_f64() * 1e6;
        }
        let mut popped = 0;
        assert_eq!(pop(&mut popped), 0);
        assert_eq!(popped, owner);
        assert_eq!(result, 0, "CUDA history readback");
    }
    (data, stats(times))
}

fn temporal(source: &mut Source, case: Case) -> Result<()> {
    let [tw, th] = case.size;
    let length = (3 * tw * th) as usize;
    let mut pixels = gradient(case.shape);
    if case.size == [1, 1] {
        let surface = source.publish(case.shape, &pixels)?;
        assert_eq!(
            software(case.size).prepare(surface, case.crop, 0, false, false),
            Err(invalid("GPU sampling plan"))
        );
        return Ok(());
    }
    let mut gpu = Gpu {
        program: None,
        size: case.size,
        mean: MEAN,
        std: DEV,
        prior: false,
        memory: Arc::new(Timed {
            memory: Memory::new(length, DEPTH)?,
            entered: Mutex::new(None),
        }),
    };
    // Five distinct inputs for four slots. A stale slot or a skipped shift
    // cannot reproduce the expected last four frames after 112 submissions.
    let mut inputs = Vec::new();
    for _ in 0..=DEPTH {
        inputs.push((
            source.texture(case.shape, &pixels)?,
            fingerprint(case.shape, &pixels),
            scalar(&case, &pixels),
        ));
        for pixel in pixels.chunks_exact_mut(4) {
            pixel[2] = pixel[2].wrapping_add(37);
        }
    }
    let mut report = measure(
        &case,
        "temporal-d3d11-cuda",
        ["shaderAndStatusSyncUs", "cudaStoreAndSyncUs"],
        |i| {
            let (texture, stamp, _) = &inputs[i % inputs.len()];
            let begin = Instant::now();
            let surface = source.capture(case.shape, texture)?;
            let submitted = Instant::now();
            let status = gpu.prepare(surface, case.crop, i.min(DEPTH - 1), i >= DEPTH, false)?;
            let end = Instant::now();
            assert_eq!(status, (true, *stamp));
            let rendered = gpu.memory.entered.lock().unwrap().take().unwrap();
            Ok([begin, submitted, rendered, end])
        },
    )?;
    let (actual, read_us) = read_history(&gpu.memory.memory);
    report["validationOnlyHistoryReadUs"] = read_us;
    report["historyDepth"] = json!(DEPTH);
    report["historyBytes"] = json!(gpu.memory.memory.bytes);
    let mut max = 0f32;
    for (i, frame) in actual.chunks_exact(length).enumerate() {
        let index = (WARM + RUNS - DEPTH + i) % inputs.len();
        max = max.max(check(&inputs[index].2, frame));
        if index == 0
            && let Some(reference) = &case.reference
        {
            report["maxErrorManaged"] = json!(check(&reference.tensor, frame));
        }
    }
    assert_eq!(
        report["maxErrorManaged"].is_number(),
        case.reference.is_some()
    );
    report["maxErrorScalar"] = json!(max);
    println!("{report}");
    Ok(())
}

#[test]
#[ignore = "release only, requires ACCESSRELAY_IMAGE_REFERENCE and idle D3D11/CUDA device zero"]
fn hardware_temporal_image_measurements() -> Result<()> {
    let mut cases = references(TEMPORAL);
    for crop in [Region::FULL, CROP] {
        cases.push(Case {
            shape: QHD,
            size: [160, 160],
            crop,
            reference: None,
        });
    }
    let mut source = Source::new(true)?;
    println!();
    for case in cases {
        temporal(&mut source, case)?;
    }
    Ok(())
}
