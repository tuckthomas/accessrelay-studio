//! Reusable BGRA indicator crop. A GPU source stages only the chosen region.
//! Keep the immediate context unlocked while waiting for the GPU and copying
//! mapped bytes. No frame lease survives into OCR or evidence matching.
use crate::{
    engine::{Error, state},
    vision::{
        frame::{Frame, Metadata},
        model::gpu::Immediate,
    },
};
use std::time::{Duration, Instant};
use windows::Win32::Graphics::{
    Direct3D11::*,
    Dxgi::{
        Common::{DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC},
        DXGI_ERROR_WAS_STILL_DRAWING,
    },
};

fn bounds(m: Metadata, region: [f64; 4]) -> (usize, usize, Metadata) {
    let [left, top, width, height] = region;
    let x = (left * m.width as f64).floor() as usize;
    let y = (top * m.height as f64).floor() as usize;
    let right = (((left + width) * m.width as f64).ceil() as usize).clamp(x + 1, m.width);
    let bottom = (((top + height) * m.height as f64).ceil() as usize).clamp(y + 1, m.height);
    (
        x,
        y,
        Metadata {
            width: right - x,
            height: bottom - y,
            ..m
        },
    )
}

struct Staging {
    device: ID3D11Device,
    texture: ID3D11Texture2D,
    width: u32,
    height: u32,
}
#[derive(Default)]
pub(super) struct Reader {
    stage: Option<Staging>,
    pub crop: Frame,
}
impl Reader {
    pub fn frame(&mut self, src: &Frame, region: [f64; 4]) -> Result<bool, Error> {
        let m = src.meta;
        if !m.valid() {
            return Ok(false);
        }
        if src.pixels.len() == m.height * m.stride() {
            let (x, y, cropped) = bounds(m, region);
            if !self.crop.resize(cropped, false) {
                return Ok(false);
            }
            for (dy, row) in self
                .crop
                .pixels
                .chunks_exact_mut(cropped.stride())
                .enumerate()
            {
                let from = (y + dy) * m.stride() + x * 4;
                row.copy_from_slice(&src.pixels[from..from + cropped.stride()]);
            }
            return Ok(true);
        }
        let Some(gpu) = &src.gpu else {
            return Ok(false);
        };
        self.texture(m, region, &gpu.device, &gpu.context, &gpu.texture, false)
    }

    pub fn texture(
        &mut self,
        m: Metadata,
        region: [f64; 4],
        device: &ID3D11Device,
        context: &Immediate,
        input: &ID3D11Texture2D,
        standalone: bool,
    ) -> Result<bool, Error> {
        if !m.valid() {
            return Ok(false);
        }
        let (x, y, crop) = bounds(m, region);
        let (left, top, width, height) =
            (x as u32, y as u32, crop.width as u32, crop.height as u32);
        let mut desc = D3D11_TEXTURE2D_DESC::default();
        unsafe {
            input.GetDesc(&mut desc);
        }
        if desc.Width < left + width
            || desc.Height < top + height
            || desc.SampleDesc.Count != 1
            || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM
        {
            return Ok(false);
        }
        if self
            .stage
            .as_ref()
            .is_none_or(|s| &s.device != device || s.width != width || s.height != height)
        {
            let desc = D3D11_TEXTURE2D_DESC {
                Width: width,
                Height: height,
                MipLevels: 1,
                ArraySize: 1,
                Format: desc.Format,
                SampleDesc: DXGI_SAMPLE_DESC {
                    Count: 1,
                    Quality: 0,
                },
                Usage: D3D11_USAGE_STAGING,
                CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
                ..Default::default()
            };
            let mut destination = None;
            unsafe { device.CreateTexture2D(&desc, None, Some(&mut destination)) }
                .map_err(|_| state("Cannot stage the speaker crop."))?;
            self.stage = Some(Staging {
                device: device.clone(),
                width,
                height,
                texture: destination.ok_or_else(|| state("Missing speaker texture."))?,
            });
        }
        let tex = &self
            .stage
            .as_ref()
            .ok_or_else(|| state("Missing speaker texture."))?
            .texture;
        if !self.crop.resize(crop, false) {
            return Ok(false);
        }
        let rect = D3D11_BOX {
            left,
            top,
            right: left + width,
            bottom: top + height,
            back: 1,
            ..Default::default()
        };
        {
            let Ok(ctx) = context.try_lock() else {
                return Ok(false);
            };
            unsafe {
                ctx.CopySubresourceRegion(tex, 0, 0, 0, 0, input, 0, Some(&rect));
                if standalone {
                    ctx.Flush();
                }
            }
        }
        let started = Instant::now();
        let mut map = D3D11_MAPPED_SUBRESOURCE::default();
        loop {
            let Ok(ctx) = context.try_lock() else {
                return Ok(false);
            };
            let result = unsafe {
                ctx.Map(
                    tex,
                    0,
                    D3D11_MAP_READ,
                    D3D11_MAP_FLAG_DO_NOT_WAIT.0 as u32,
                    Some(&mut map),
                )
            };
            drop(ctx);
            match result {
                Ok(()) => break,
                Err(e) if e.code() == DXGI_ERROR_WAS_STILL_DRAWING => {
                    if started.elapsed() > Duration::from_millis(20) {
                        return Ok(false);
                    }
                    std::thread::park_timeout(Duration::from_millis(2));
                }
                Err(_) => return Err(state("Speaker crop readback failed.")),
            }
        }
        // The staging texture is private to this worker. The D3D11 mapping
        // stays valid until unmap even while unrelated GPU commands proceed.
        let valid = !map.pData.is_null()
            && map.RowPitch as usize >= crop.stride()
            && map.RowPitch <= 1_048_576;
        if valid {
            for (row, bytes) in self.crop.pixels.chunks_exact_mut(crop.stride()).enumerate() {
                unsafe {
                    let src = map.pData.cast::<u8>().add(row * map.RowPitch as usize);
                    std::ptr::copy_nonoverlapping(src, bytes.as_mut_ptr(), bytes.len());
                }
            }
        }
        let ctx = context.lock().unwrap_or_else(|poison| poison.into_inner());
        unsafe {
            ctx.Unmap(tex, 0);
        }
        Ok(valid)
    }
}
