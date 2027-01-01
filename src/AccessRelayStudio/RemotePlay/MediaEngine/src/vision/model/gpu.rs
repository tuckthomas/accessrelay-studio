//! D3D11 immediate commands are serialized with the WGC texture copies. No
//! WGC pool frame survives publication. The model owns its shader and CUDA copies.
use super::{
    Result,
    cuda::{Memory, Registration},
};
use crate::{
    engine::{Error, invalid, state},
    live_v3::Region,
};
use std::sync::{Arc, Mutex};
use windows::{
    Win32::Graphics::{
        Direct3D::{D3D11_SRV_DIMENSION_BUFFER, Fxc::D3DCompile},
        Direct3D11::*,
        Dxgi::Common::{DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC},
    },
    core::s,
};

pub(crate) type Immediate = Arc<Mutex<ID3D11DeviceContext>>;
fn error(e: windows::core::Error) -> Error {
    (crate::abi::AR_ERR_GPU, e.to_string())
}
pub(crate) struct Surface {
    pub(crate) device: ID3D11Device,
    pub(crate) context: Immediate,
    pub(crate) texture: ID3D11Texture2D,
    view: ID3D11ShaderResourceView,
    width: u32,
    height: u32,
}
impl Surface {
    pub fn copy(
        slot: &mut Option<Surface>,
        device: &ID3D11Device,
        context: &Immediate,
        source: &ID3D11Texture2D,
        width: u32,
        height: u32,
        staging: Option<&ID3D11Texture2D>,
    ) -> Result<()> {
        unsafe {
            if slot
                .as_ref()
                .is_none_or(|s| &s.device != device || s.width != width || s.height != height)
            {
                let desc = D3D11_TEXTURE2D_DESC {
                    Width: width,
                    Height: height,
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
                let mut texture = None;
                device
                    .CreateTexture2D(&desc, None, Some(&mut texture))
                    .map_err(error)?;
                let texture = texture.ok_or_else(|| state("Missing temporal texture"))?;
                let mut view = None;
                device
                    .CreateShaderResourceView(&texture, None, Some(&mut view))
                    .map_err(error)?;
                let view = view.ok_or_else(|| state("Missing temporal texture view"))?;
                *slot = Some(Surface {
                    device: device.clone(),
                    context: context.clone(),
                    width,
                    height,
                    texture,
                    view,
                });
            }
            let bounds = D3D11_BOX {
                right: width,
                bottom: height,
                back: 1,
                ..Default::default()
            };
            let ctx = context
                .lock()
                .map_err(|_| state("Capture device unavailable"))?;
            ctx.CopySubresourceRegion(
                &slot.as_ref().unwrap().texture,
                0,
                0,
                0,
                0,
                source,
                0,
                Some(&bounds),
            );
            if let Some(tex) = staging {
                ctx.CopySubresourceRegion(tex, 0, 0, 0, 0, source, 0, Some(&bounds));
            }
            // Submit all copies while the WGC lease is held. The pool may
            // recycle the source as soon as the capture thread closes the frame.
            ctx.Flush();
        }
        Ok(())
    }
}
fn buffer(
    d: &ID3D11Device,
    bytes: u32,
    bind: u32,
    stride: u32,
    data: Option<*const std::ffi::c_void>,
) -> Result<ID3D11Buffer> {
    let desc = D3D11_BUFFER_DESC {
        ByteWidth: bytes,
        BindFlags: bind,
        StructureByteStride: stride,
        Usage: if bind == 0 {
            D3D11_USAGE_STAGING
        } else {
            D3D11_USAGE_DEFAULT
        },
        CPUAccessFlags: if bind == 0 {
            D3D11_CPU_ACCESS_READ.0 as u32
        } else {
            0
        },
        MiscFlags: if stride == 0 {
            0
        } else {
            D3D11_RESOURCE_MISC_BUFFER_STRUCTURED.0 as u32
        },
    };
    let initial = data.map(|p| D3D11_SUBRESOURCE_DATA {
        pSysMem: p,
        ..Default::default()
    });
    let mut out = None;
    unsafe {
        d.CreateBuffer(
            &desc,
            initial.as_ref().map(std::ptr::from_ref),
            Some(&mut out),
        )
    }
    .map_err(error)?;
    out.ok_or_else(|| state("Missing D3D11 buffer"))
}
fn read_view(d: &ID3D11Device, b: &ID3D11Buffer, n: u32) -> Result<ID3D11ShaderResourceView> {
    let desc = D3D11_SHADER_RESOURCE_VIEW_DESC {
        ViewDimension: D3D11_SRV_DIMENSION_BUFFER,
        Anonymous: D3D11_SHADER_RESOURCE_VIEW_DESC_0 {
            Buffer: D3D11_BUFFER_SRV {
                Anonymous1: D3D11_BUFFER_SRV_0 { FirstElement: 0 },
                Anonymous2: D3D11_BUFFER_SRV_1 { NumElements: n },
            },
        },
        ..Default::default()
    };
    let mut out = None;
    unsafe { d.CreateShaderResourceView(b, Some(&desc), Some(&mut out)) }.map_err(error)?;
    out.ok_or_else(|| state("Missing D3D11 buffer view"))
}
fn write_view(d: &ID3D11Device, b: &ID3D11Buffer, n: u32) -> Result<ID3D11UnorderedAccessView> {
    let desc = D3D11_UNORDERED_ACCESS_VIEW_DESC {
        ViewDimension: D3D11_UAV_DIMENSION_BUFFER,
        Anonymous: D3D11_UNORDERED_ACCESS_VIEW_DESC_0 {
            Buffer: D3D11_BUFFER_UAV {
                NumElements: n,
                ..Default::default()
            },
        },
        ..Default::default()
    };
    let mut out = None;
    unsafe { d.CreateUnorderedAccessView(b, Some(&desc), Some(&mut out)) }.map_err(error)?;
    out.ok_or_else(|| state("Missing D3D11 write view"))
}
fn axis(
    d: &ID3D11Device,
    n: u32,
    source: u32,
    start: f64,
    span: f64,
) -> Result<ID3D11ShaderResourceView> {
    let mut data = Vec::<[u32; 4]>::with_capacity(n as usize);
    for i in 0..n {
        let x = ((i as f64 + 0.5) * 256. / n as f64 - 0.5).clamp(0., 255.);
        let first = x.floor();
        let sample = |at: f64| {
            (((start + (at.min(255.) + 0.5) / 256. * span) * source as f64) as u32).min(source - 1)
        };
        data.push([
            sample(first),
            sample(first + 1.),
            ((x - first) as f32).to_bits(),
            0,
        ]);
    }
    let b = buffer(
        d,
        n * 16,
        D3D11_BIND_SHADER_RESOURCE.0 as u32,
        16,
        Some(data.as_ptr().cast()),
    )?;
    read_view(d, &b, n)
}
// The model captures into CUDA. A test can consume the same D3D11 buffers
// on WARP without loading a CUDA driver or changing the live readback path.
pub(super) trait History {
    type Slot;
    fn register(&self, buffer: &ID3D11Buffer) -> Result<Self::Slot>;
    fn store(&self, slot: &Self::Slot, index: usize, shift: bool) -> Result<()>;
}
impl History for Memory {
    type Slot = Registration;
    fn register(&self, buffer: &ID3D11Buffer) -> Result<Registration> {
        Memory::register(self, buffer)
    }
    fn store(&self, slot: &Registration, index: usize, shift: bool) -> Result<()> {
        Memory::store(self, slot, index, shift)
    }
}
struct Rgb<R> {
    registration: R,
    read: ID3D11ShaderResourceView,
    write: ID3D11UnorderedAccessView,
}
struct Program<R> {
    device: ID3D11Device,
    size: [u32; 2],
    crop: Region,
    shader: ID3D11ComputeShader,
    x: ID3D11ShaderResourceView,
    y: ID3D11ShaderResourceView,
    rgb: [Rgb<R>; 2],
    flags: ID3D11Buffer,
    write: ID3D11UnorderedAccessView,
    read: ID3D11Buffer,
    settings: ID3D11Buffer,
    previous: usize,
}
impl<R> Program<R> {
    fn create(
        surface: &Surface,
        crop: Region,
        [w, h]: [u32; 2],
        memory: &impl History<Slot = R>,
    ) -> Result<Self> {
        if !crop.valid() || !(32..=512).contains(&w) || !(32..=512).contains(&h) {
            return Err(invalid("GPU sampling plan"));
        }
        let d = &surface.device;
        let source = include_bytes!("temporal.hlsl");
        let mut code = None;
        let mut shader = None;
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
            let code = code.ok_or_else(|| state("Cannot compile temporal RGB kernel"))?;
            let bytes = std::slice::from_raw_parts(
                code.GetBufferPointer().cast::<u8>(),
                code.GetBufferSize(),
            );
            d.CreateComputeShader(bytes, None, Some(&mut shader))
                .map_err(error)?;
        }
        let shader = shader.ok_or_else(|| state("Cannot create temporal RGB kernel"))?;
        let x = axis(d, w, surface.width, crop.left, crop.width)?;
        let y = axis(d, h, surface.height, crop.top, crop.height)?;
        let uav = D3D11_BIND_UNORDERED_ACCESS.0 as u32;
        let rgb = || -> Result<Rgb<R>> {
            let n = w * h * 3;
            let b = buffer(d, n * 4, uav | D3D11_BIND_SHADER_RESOURCE.0 as u32, 4, None)?;
            Ok(Rgb {
                read: read_view(d, &b, n)?,
                write: write_view(d, &b, n)?,
                registration: memory.register(&b)?,
            })
        };
        let flags = buffer(d, 16, uav, 4, None)?;
        let write = write_view(d, &flags, 4)?;
        let read = buffer(d, 16, 0, 0, None)?;
        let settings = buffer(d, 64, D3D11_BIND_CONSTANT_BUFFER.0 as u32, 0, None)?;
        Ok(Self {
            device: d.clone(),
            size: [surface.width, surface.height],
            crop,
            shader,
            x,
            y,
            rgb: [rgb()?, rgb()?],
            flags,
            write,
            read,
            settings,
            previous: 0,
        })
    }
    fn render(&mut self, s: &Surface, constants: [u32; 16]) -> Result<[u32; 4]> {
        let next = 1 - self.previous;
        let ctx = s
            .context
            .lock()
            .map_err(|_| state("Capture context unavailable"))?;
        let srvs = [
            Some(s.view.clone()),
            Some(self.x.clone()),
            Some(self.y.clone()),
            Some(self.rgb[self.previous].read.clone()),
        ];
        let uavs = [Some(self.rgb[next].write.clone()), Some(self.write.clone())];
        unsafe {
            ctx.UpdateSubresource(&self.settings, 0, None, constants.as_ptr().cast(), 0, 0);
            ctx.ClearUnorderedAccessViewUint(&self.write, &[0; 4]);
            ctx.CSSetShaderResources(0, Some(&srvs));
            ctx.CSSetUnorderedAccessViews(0, 2, Some(uavs.as_ptr()), None);
            ctx.CSSetConstantBuffers(0, Some(&[Some(self.settings.clone())]));
            ctx.CSSetShader(&self.shader, None);
            ctx.Dispatch(constants[0].div_ceil(8), constants[1].div_ceil(8), 1);
            ctx.CSSetShaderResources(0, Some(&[None, None, None, None]));
            ctx.CSSetUnorderedAccessViews(0, 2, Some([None, None].as_ptr()), None);
            ctx.CSSetConstantBuffers(0, Some(&[None]));
            ctx.CSSetShader(None, None);
            ctx.CopyResource(&self.read, &self.flags);
            ctx.Flush();
            drop(ctx);
            // Only four status words cross back. Release the immediate-context
            // lock while waiting so capture can continue to fill its pool.
            let start = std::time::Instant::now();
            loop {
                let ctx = s
                    .context
                    .lock()
                    .map_err(|_| state("Capture context unavailable"))?;
                let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
                match ctx.Map(
                    &self.read,
                    0,
                    D3D11_MAP_READ,
                    D3D11_MAP_FLAG_DO_NOT_WAIT.0 as u32,
                    Some(&mut mapped),
                ) {
                    Ok(()) => {
                        let flags = (!mapped.pData.is_null())
                            .then(|| mapped.pData.cast::<[u32; 4]>().read_unaligned());
                        ctx.Unmap(&self.read, 0);
                        self.previous = next;
                        return flags.ok_or_else(|| state("Missing RGB status"));
                    }
                    Err(e)
                        if e.code()
                            == windows::Win32::Graphics::Dxgi::DXGI_ERROR_WAS_STILL_DRAWING
                            && start.elapsed().as_millis() < 40 =>
                    {
                        drop(ctx);
                        std::thread::sleep(std::time::Duration::from_millis(1));
                    }
                    Err(e) => return Err(error(e)),
                }
            }
        }
    }
}
pub(super) struct Gpu<M: History = Memory> {
    program: Option<Program<M::Slot>>,
    pub memory: Arc<M>,
    size: [u32; 2],
    mean: [f32; 3],
    std: [f32; 3],
    prior: bool,
}
impl Gpu {
    pub fn new(w: usize, h: usize, depth: usize, mean: [f32; 3], std: [f32; 3]) -> Result<Self> {
        Ok(Self {
            program: None,
            memory: Arc::new(Memory::new(3 * w * h, depth)?),
            size: [w as u32, h as u32],
            mean,
            std,
            prior: false,
        })
    }
}
impl<M: History> Gpu<M> {
    pub fn reset(&mut self) {
        self.prior = false;
    }
    pub fn prepare(
        &mut self,
        s: &Surface,
        crop: Region,
        index: usize,
        shift: bool,
        frozen: bool,
    ) -> Result<(bool, u64)> {
        if self
            .program
            .as_ref()
            .is_none_or(|p| p.device != s.device || p.size != [s.width, s.height] || p.crop != crop)
        {
            self.program = Some(Program::create(s, crop, self.size, self.memory.as_ref())?);
            self.prior = false;
        }
        let program = self.program.as_mut().unwrap();
        let mut constants = [0u32; 16];
        constants[..5].copy_from_slice(&[
            self.size[0],
            self.size[1],
            s.width,
            s.height,
            u32::from(self.prior),
        ]);
        constants[8..11].copy_from_slice(&self.mean.map(f32::to_bits));
        constants[12..15].copy_from_slice(&self.std.map(f32::to_bits));
        let [changed, lo, hi, bad] = program.render(s, constants)?;
        if bad != 0 {
            return Err(invalid("nonfinite temporal RGB"));
        }
        let restart = frozen && changed != 0;
        self.memory.store(
            &program.rgb[program.previous].registration,
            if restart { 0 } else { index },
            shift && !restart,
        )?;
        self.prior = true;
        Ok((changed != 0, lo as u64 | ((hi as u64) << 32)))
    }
}

#[cfg(test)]
mod checks;
