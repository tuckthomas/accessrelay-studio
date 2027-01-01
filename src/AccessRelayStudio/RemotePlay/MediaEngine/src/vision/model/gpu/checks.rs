//! Synthetic inputs only. Match WindowsVerification/GpuPreprocessingChecks.cs
//! against the compiled temporal.hlsl, including its status words. WARP covers
//! correctness only. The separate hardware transfer exercise requires opt-in.
use super::super::{
    cuda,
    image::{Image, Normalize, Sampler},
};
use super::*;
use windows::Win32::{
    Foundation::HMODULE,
    Graphics::Direct3D::{D3D_DRIVER_TYPE_UNKNOWN, D3D_DRIVER_TYPE_WARP},
};

mod measure;

const MEAN: [f32; 3] = [0.13, -0.21, 0.37];
const DEV: [f32; 3] = [0.31, 0.53, 1.71];
const CROP: Region = Region {
    left: 0.137,
    top: 0.213,
    width: 0.681,
    height: 0.537,
};

struct Source {
    device: ID3D11Device,
    context: Immediate,
    slot: Option<Surface>,
}
impl Source {
    fn new(hardware: bool) -> Result<Self> {
        let adapter = if hardware {
            Some(cuda::adapter()?)
        } else {
            None
        };
        let driver = if hardware {
            D3D_DRIVER_TYPE_UNKNOWN
        } else {
            D3D_DRIVER_TYPE_WARP
        };
        let (mut device, mut context) = (None, None);
        unsafe {
            D3D11CreateDevice(
                adapter.as_ref(),
                driver,
                HMODULE::default(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                None,
                D3D11_SDK_VERSION,
                Some(&mut device),
                None,
                Some(&mut context),
            )
        }
        .map_err(error)?;
        Ok(Self {
            device: device.ok_or_else(|| state("No D3D11 test device"))?,
            context: Arc::new(Mutex::new(context.ok_or_else(|| state("No test context"))?)),
            slot: None,
        })
    }

    fn texture(&self, [w, h]: [u32; 2], pixels: &[u8]) -> Result<ID3D11Texture2D> {
        assert_eq!(pixels.len(), (w * h * 4) as usize);
        let desc = D3D11_TEXTURE2D_DESC {
            Width: w,
            Height: h,
            MipLevels: 1,
            ArraySize: 1,
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            Usage: D3D11_USAGE_DEFAULT,
            BindFlags: D3D11_BIND_SHADER_RESOURCE.0 as u32,
            ..Default::default()
        };
        let initial = D3D11_SUBRESOURCE_DATA {
            pSysMem: pixels.as_ptr().cast(),
            SysMemPitch: w * 4,
            ..Default::default()
        };
        let mut input = None;
        unsafe {
            self.device
                .CreateTexture2D(&desc, Some(&initial), Some(&mut input))
        }
        .map_err(error)?;
        input.ok_or_else(|| state("Missing test texture"))
    }

    // Inference reads the retained Surface::copy, never a test-only texture
    // alias. Timing cases can submit an already GPU-resident input like WGC.
    fn publish(&mut self, shape: [u32; 2], pixels: &[u8]) -> Result<&Surface> {
        let input = self.texture(shape, pixels)?;
        self.capture(shape, &input)
    }

    fn capture(&mut self, [w, h]: [u32; 2], input: &ID3D11Texture2D) -> Result<&Surface> {
        Surface::copy(
            &mut self.slot,
            &self.device,
            &self.context,
            input,
            w,
            h,
            None,
        )?;
        self.slot
            .as_ref()
            .ok_or_else(|| state("Missing captured test surface"))
    }
}

// Only the final handoff to CUDA is replaced. Observe the exact buffer and
// history destination chosen by Gpu::prepare before the next dispatch.
#[derive(Default)]
struct Writes {
    last: Option<ID3D11Buffer>,
    positions: Vec<(usize, bool)>,
}
#[derive(Default)]
struct Readback(Mutex<Writes>);
impl History for Readback {
    type Slot = ID3D11Buffer;
    fn register(&self, buffer: &ID3D11Buffer) -> Result<Self::Slot> {
        Ok(buffer.clone())
    }
    fn store(&self, slot: &Self::Slot, index: usize, shift: bool) -> Result<()> {
        let mut writes = self.0.lock().unwrap();
        writes.last = Some(slot.clone());
        writes.positions.push((index, shift));
        Ok(())
    }
}
fn software(size: [u32; 2]) -> Gpu<Readback> {
    Gpu {
        program: None,
        memory: Arc::new(Readback::default()),
        size,
        mean: MEAN,
        std: DEV,
        prior: false,
    }
}
fn tensor(gpu: &Gpu<Readback>, surface: &Surface) -> Result<Vec<f32>> {
    let src = gpu
        .memory
        .0
        .lock()
        .unwrap()
        .last
        .clone()
        .expect("no shader output");
    let length = (3 * gpu.size[0] * gpu.size[1]) as usize;
    let mut data = vec![0.0f32; length];
    let bytes = std::mem::size_of_val(data.as_slice());
    let mut desc = D3D11_BUFFER_DESC::default();
    unsafe { src.GetDesc(&mut desc) };
    assert_eq!(desc.ByteWidth as usize, bytes);
    let staging = buffer(&surface.device, desc.ByteWidth, 0, 0, None)?;
    let ctx = surface.context.lock().unwrap();
    unsafe {
        ctx.CopyResource(&staging, &src);
        let mut view = D3D11_MAPPED_SUBRESOURCE::default();
        ctx.Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut view))
            .map_err(error)?;
        if !view.pData.is_null() {
            // Exactly one mapped staging buffer of the verified size. Byte
            // copies impose no additional alignment on the returned address.
            std::ptr::copy_nonoverlapping(view.pData.cast::<u8>(), data.as_mut_ptr().cast(), bytes);
        }
        ctx.Unmap(&staging, 0);
        if view.pData.is_null() {
            return Err(state("Missing shader readback"));
        }
    }
    Ok(data)
}

fn gradient([w, h]: [u32; 2]) -> Vec<u8> {
    let mut bytes = Vec::with_capacity((w * h * 4) as usize);
    for y in 0..h {
        for x in 0..w {
            bytes.extend_from_slice(&[
                (x * 11 + y * 17) as u8,
                (x * 29 + y * 7) as u8,
                (x * 3 + y * 43) as u8,
                (x + y) as u8,
            ]);
        }
    }
    bytes
}

fn fingerprint([w, h]: [u32; 2], pixels: &[u8]) -> u64 {
    let mut hash = 14695981039346656037u64;
    for y in (0..h).step_by((h / 36).max(1) as usize) {
        for x in (0..w).step_by((w / 64).max(1) as usize) {
            let offset = ((y * w + x) * 4) as usize;
            for &byte in &pixels[offset..offset + 3] {
                hash = (hash ^ u64::from(byte)).wrapping_mul(1099511628211);
            }
        }
    }
    hash
}

#[test]
fn warp_temporal_rgb_matches_cpu_and_resets_content_identity() -> Result<()> {
    let mut source = Source::new(false)?;
    let mut sampler = Sampler::default();
    for shape @ [w, h] in [[2, 3], [53, 41], [337, 193]] {
        let pixels = gradient(shape);
        let stamp = fingerprint(shape, &pixels);
        let surface = source.publish(shape, &pixels)?;
        let image = Image {
            pixels: &pixels,
            w: w as usize,
            h: h as usize,
        };
        // A 1x1 target is legal in the standalone managed sampler. The native
        // temporal model explicitly requires at least 32 samples on each axis.
        assert_eq!(
            software([1, 1]).prepare(surface, Region::FULL, 0, false, false),
            Err(invalid("GPU sampling plan"))
        );
        for size in [[32, 32], [37, 43], [160, 160]] {
            let output = size.map(|n| n as usize);
            for crop in [Region::FULL, CROP] {
                let mut gpu = software(size);
                let first = gpu.prepare(surface, crop, 0, false, false)?;
                assert_eq!(first, (true, stamp), "source {shape:?}, {size:?}, {crop:?}");
                let mut expected = vec![0.0; 3 * output[0] * output[1]];
                sampler.fill(
                    image,
                    crop,
                    output,
                    output,
                    Normalize::Temporal(MEAN, DEV),
                    &mut expected,
                )?;
                let actual = tensor(&gpu, surface)?;
                for (i, (&a, &b)) in actual.iter().zip(&expected).enumerate() {
                    assert!(
                        a.is_finite() && (a - b).abs() <= 2e-6 + 2e-6 * b.abs(),
                        "source {shape:?}, target {size:?}, crop {crop:?}, element {i}: WARP {a}, CPU {b}"
                    );
                }
                assert_eq!(gpu.prepare(surface, crop, 1, false, false)?, (false, stamp));
                gpu.reset();
                assert_eq!(gpu.prepare(surface, crop, 0, false, false)?, (true, stamp));
            }
        }
    }
    Ok(())
}

fn overlay_sequence<M: History>(gpu: &mut Gpu<M>, source: &mut Source) -> Result<()> {
    let shape = [64, 32];
    let crop = Region {
        width: 0.5,
        ..Region::FULL
    };
    let mut pixels = gradient(shape);
    let first = fingerprint(shape, &pixels);
    let input = source.publish(shape, &pixels)?;
    assert_eq!(gpu.prepare(input, crop, 0, false, false)?, (true, first));

    // Alpha is never part of the RGB tensor or the sparse source stamp.
    for pixel in pixels.chunks_exact_mut(4) {
        pixel[3] ^= 255;
    }
    let input = source.publish(shape, &pixels)?;
    assert_eq!(gpu.prepare(input, crop, 1, false, false)?, (false, first));

    // An animated right-hand overlay changes only the full-source stamp.
    for row in pixels.chunks_exact_mut(64 * 4) {
        for pixel in row[32 * 4..].chunks_exact_mut(4) {
            pixel[0] ^= 255;
        }
    }
    let outside = fingerprint(shape, &pixels);
    assert_ne!(outside, first);
    let input = source.publish(shape, &pixels)?;
    assert_eq!(gpu.prepare(input, crop, 1, true, false)?, (false, outside));

    // Once frozen, changes within the tracked half restart at slot zero.
    for row in pixels.chunks_exact_mut(64 * 4) {
        for pixel in row[..32 * 4].chunks_exact_mut(4) {
            pixel[2] ^= 255;
        }
    }
    let inside = fingerprint(shape, &pixels);
    let input = source.publish(shape, &pixels)?;
    assert_eq!(gpu.prepare(input, crop, 1, true, true)?, (true, inside));
    assert_eq!(gpu.prepare(input, crop, 1, false, false)?, (false, inside));
    Ok(())
}

#[test]
fn warp_outside_animation_does_not_mask_player_freeze() -> Result<()> {
    let mut gpu = software([32, 32]);
    overlay_sequence(&mut gpu, &mut Source::new(false)?)?;
    let writes = gpu.memory.0.lock().unwrap();
    assert_eq!(
        writes.positions,
        [(0, false), (1, false), (1, true), (0, false), (1, false)]
    );
    Ok(())
}

#[test]
fn warp_crop_or_size_change_discards_previous_even_for_constant_pixels() -> Result<()> {
    let mut gpu = software([32, 32]);
    let mut source = Source::new(false)?;
    let input = source.publish([4, 3], &[127; 4 * 3 * 4])?;
    assert!(gpu.prepare(input, Region::FULL, 0, false, false)?.0);
    assert!(!gpu.prepare(input, Region::FULL, 1, false, false)?.0);
    assert!(gpu.prepare(input, CROP, 0, false, false)?.0);
    assert!(!gpu.prepare(input, CROP, 1, false, false)?.0);
    let resized = source.publish([2, 2], &[127; 2 * 2 * 4])?;
    assert!(gpu.prepare(resized, CROP, 0, false, false)?.0);
    assert!(!gpu.prepare(resized, CROP, 1, false, false)?.0);
    Ok(())
}

#[test]
fn warp_invalid_sampling_plan_does_not_publish_or_advance_history() -> Result<()> {
    let mut source = Source::new(false)?;
    let surface = source.publish([4, 3], &gradient([4, 3]))?;
    let mut gpu = software([32, 32]);
    assert!(gpu.prepare(surface, CROP, 0, false, false)?.0);
    for crop in [
        Region {
            left: f64::NAN,
            ..CROP
        },
        Region { top: -0.1, ..CROP },
        Region { height: 0., ..CROP },
        Region { width: 1., ..CROP },
    ] {
        assert_eq!(
            gpu.prepare(surface, crop, 1, false, false),
            Err(invalid("GPU sampling plan"))
        );
    }
    assert_eq!(gpu.memory.0.lock().unwrap().positions, [(0, false)]);
    assert!(!gpu.prepare(surface, CROP, 1, false, false)?.0);
    for shape in [[31, 32], [32, 513]] {
        assert_eq!(
            software(shape).prepare(surface, CROP, 0, false, false),
            Err(invalid("GPU sampling plan"))
        );
    }
    Ok(())
}

#[test]
fn warp_nonfinite_normalization_cannot_enter_history() -> Result<()> {
    let mut source = Source::new(false)?;
    let input = source.publish([1, 1], &[255; 4])?;
    let mut gpu = software([32, 32]);
    gpu.mean = [0.; 3];
    // Match C# float.Epsilon, the smallest positive subnormal.
    gpu.std = [f32::from_bits(1), 1., 1.];
    assert_eq!(
        gpu.prepare(input, Region::FULL, 0, false, false),
        Err(invalid("nonfinite temporal RGB"))
    );
    assert!(gpu.memory.0.lock().unwrap().positions.is_empty());
    assert!(!gpu.prior);
    Ok(())
}

#[test]
#[ignore = "requires an idle Windows system with a D3D11 adapter matching CUDA device zero"]
fn hardware_temporal_rgb_registration_transfer_and_shift() -> Result<()> {
    // Run the production CUDA register/map/copy/unmap/sync chain. This checks
    // driver success and shader status only. Inference and readback stay off.
    let mut source = Source::new(true)?;
    let mut gpu = Gpu::new(32, 32, 2, MEAN, DEV)?;
    overlay_sequence(&mut gpu, &mut source)
}
