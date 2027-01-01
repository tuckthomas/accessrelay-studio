//! Prototype only. Compare GPU-resident input through CPU-ready NCHW
//! readback with the current live-pose thumbnail and managed reference.
//! This does not replace Pose::live or the distinct direct acquisition path.
use super::*;
use crate::vision::model::image::Thumbnail;

fn coordinates(
    device: &ID3D11Device,
    src: u32,
    start: f64,
    span: f64,
    n: u32,
) -> Result<ID3D11ShaderResourceView> {
    let map: Vec<u32> = (0..n)
        .map(|x| {
            let at = start * src as f64 + (x as f64 + 0.5) * (src as f64 * span) / n as f64;
            (at as u32).min(src - 1)
        })
        .collect();
    let indices = buffer(
        device,
        4 * n,
        D3D11_BIND_SHADER_RESOURCE.0 as u32,
        4,
        Some(map.as_ptr().cast()),
    )?;
    read_view(device, &indices, n)
}

struct Plan {
    side: u32,
    shader: ID3D11ComputeShader,
    settings: ID3D11Buffer,
    columns: ID3D11ShaderResourceView,
    rows: ID3D11ShaderResourceView,
    write: ID3D11UnorderedAccessView,
    tensor: ID3D11Buffer,
    staging: ID3D11Buffer,
}
impl Plan {
    fn new(
        d: &ID3D11Device,
        image: Image<'_>,
        crop: Region,
        [side, height]: [u32; 2],
    ) -> Result<Self> {
        if !image.valid() || !crop.valid() || side != height || !matches!(side, 416 | 640) {
            return Err(invalid("pose sampling plan"));
        }
        // As in Pose::live: nearest-pixel thumbnail, then a full-region
        // Resize with scale 1, offset 0. There is no second resampling when
        // the longer dimension has already been fitted to the target side.
        let [w, h] = image
            .fit(crop, side as usize, side as usize)
            .map(|n| n as u32);
        assert_eq!(w.max(h), side);
        let columns = coordinates(d, image.w as u32, crop.left, crop.width, w)?;
        let rows = coordinates(d, image.h as u32, crop.top, crop.height, h)?;
        let source = include_bytes!("pose.hlsl");
        let (mut code, mut shader) = (None, None);
        unsafe {
            D3DCompile(
                source.as_ptr().cast(),
                source.len(),
                None,
                None,
                None,
                s!("main"),
                s!("cs_5_0"),
                0,
                0,
                &mut code,
                None,
            )
            .map_err(error)?;
            let code = code.ok_or_else(|| state("Missing pose shader"))?;
            let bytes = std::slice::from_raw_parts(
                code.GetBufferPointer().cast::<u8>(),
                code.GetBufferSize(),
            );
            d.CreateComputeShader(bytes, None, Some(&mut shader))
                .map_err(error)?;
        }
        let shader = shader.ok_or_else(|| state("Missing pose compute shader"))?;
        let settings = buffer(
            d,
            16,
            D3D11_BIND_CONSTANT_BUFFER.0 as u32,
            0,
            Some([side, w, h, 0].as_ptr().cast()),
        )?;
        let count = side * side * 3;
        let tensor = buffer(d, 4 * count, D3D11_BIND_UNORDERED_ACCESS.0 as u32, 4, None)?;
        let write = write_view(d, &tensor, count)?;
        let staging = buffer(d, 4 * count, 0, 0, None)?;
        Ok(Self {
            side,
            shader,
            settings,
            columns,
            rows,
            write,
            tensor,
            staging,
        })
    }

    fn run(&self, surface: &Surface, output: &mut [f32]) -> Result<Instant> {
        assert_eq!(output.len(), (3 * self.side * self.side) as usize);
        let ctx = surface.context.lock().unwrap();
        let reads = [
            Some(surface.view.clone()),
            Some(self.columns.clone()),
            Some(self.rows.clone()),
        ];
        let writes = [Some(self.write.clone())];
        unsafe {
            ctx.CSSetShaderResources(0, Some(&reads));
            ctx.CSSetUnorderedAccessViews(0, 1, Some(writes.as_ptr()), None);
            ctx.CSSetConstantBuffers(0, Some(&[Some(self.settings.clone())]));
            ctx.CSSetShader(&self.shader, None);
            ctx.Dispatch(self.side.div_ceil(8), self.side.div_ceil(8), 1);
            ctx.CSSetShaderResources(0, Some(&[None, None, None]));
            ctx.CSSetUnorderedAccessViews(0, 1, Some([None].as_ptr()), None);
            ctx.CSSetConstantBuffers(0, Some(&[None]));
            ctx.CSSetShader(None, None);
            ctx.CopyResource(&self.staging, &self.tensor);
            ctx.Flush();
            let submitted = Instant::now();
            let mut view = D3D11_MAPPED_SUBRESOURCE::default();
            ctx.Map(&self.staging, 0, D3D11_MAP_READ, 0, Some(&mut view))
                .map_err(error)?;
            if !view.pData.is_null() {
                // Mapped buffer and output have the same verified byte count.
                std::ptr::copy_nonoverlapping(
                    view.pData.cast::<u8>(),
                    output.as_mut_ptr().cast(),
                    std::mem::size_of_val(output),
                );
            }
            ctx.Unmap(&self.staging, 0);
            if view.pData.is_null() {
                return Err(state("Missing pose tensor readback"));
            }
            Ok(submitted)
        }
    }
}

fn expected(image: Image<'_>, crop: Region, side: usize) -> Result<Vec<f32>> {
    let mut thumbnail = Thumbnail::default();
    thumbnail.copy(image, crop, image.fit(crop, side, side))?;
    let thumb = thumbnail.image();
    let mut out = vec![114.; 3 * side * side];
    for (i, px) in thumb.pixels.chunks_exact(4).enumerate() {
        for c in 0..3 {
            out[c * side * side + i / thumb.w * side + i % thumb.w] = px[c] as f32;
        }
    }
    Ok(out)
}

#[test]
fn warp_pose_prototype_rejects_invalid_plans_and_preserves_portrait_padding() -> Result<()> {
    let mut source = Source::new(false)?;
    let pixels = gradient([41, 53]);
    let image = Image {
        pixels: &pixels,
        w: 41,
        h: 53,
    };
    for (crop, size) in [
        (Region::default(), [416, 416]),
        (CROP, [416, 640]),
        (CROP, [512, 512]),
    ] {
        assert!(
            matches!(Plan::new(&source.device, image, crop, size), Err(e) if e == invalid("pose sampling plan"))
        );
    }
    let plan = Plan::new(&source.device, image, CROP, [416, 416])?;
    let surface = source.publish([41, 53], &pixels)?;
    let mut result = vec![f32::NAN; 416 * 416 * 3];
    plan.run(surface, &mut result)?;
    check(&expected(image, CROP, 416)?, &result);
    Ok(())
}

#[test]
#[ignore = "release only, requires ACCESSRELAY_IMAGE_REFERENCE and idle D3D11 adapter matching CUDA device zero"]
fn hardware_pose_image_measurements() -> Result<()> {
    let cases = references(POSE);
    assert_eq!(cases.len(), 4);
    let mut source = Source::new(true)?;
    println!();
    for case in cases {
        let [w, h] = case.shape;
        let side = case.size[0] as usize;
        let pixels = gradient(case.shape);
        let image = Image {
            pixels: &pixels,
            w: w as usize,
            h: h as usize,
        };
        let plan = Plan::new(&source.device, image, case.crop, case.size)?;
        let baseline = source.texture(case.shape, &pixels)?;
        let mut changed = pixels.clone();
        for pixel in changed.chunks_exact_mut(4) {
            pixel[2] ^= 255;
        }
        let variant = source.texture(case.shape, &changed)?;
        let scalar = expected(image, case.crop, side)?;
        let mut output = vec![f32::NAN; scalar.len()];
        let red = 2 * side * side;
        let mut report = measure(
            &case,
            "prototype-rtmo-d3d11-readback",
            ["dispatchAndReadSubmitUs", "syncAndHostCopyUs"],
            |i| {
                let (texture, first_red) = if i % 2 == 0 {
                    (&variant, 255. - scalar[red])
                } else {
                    (&baseline, scalar[red])
                };
                let begin = Instant::now();
                let surface = source.capture(case.shape, texture)?;
                let copied = Instant::now();
                let submitted = plan.run(surface, &mut output)?;
                let end = Instant::now();
                assert_eq!(output[red], first_red, "stale pose tensor");
                Ok([begin, copied, submitted, end])
            },
        )?;
        report["tensorBytes"] = json!(std::mem::size_of_val(output.as_slice()));
        report["maxErrorScalar"] = json!(check(&scalar, &output));
        report["maxErrorManaged"] = json!(check(&case.reference.as_ref().unwrap().tensor, &output));
        println!("{report}");
    }
    Ok(())
}
