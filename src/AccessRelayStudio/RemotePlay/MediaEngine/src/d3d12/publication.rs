//! GPU snapshots are independent of the video reference surfaces. Each consumer owns
//! a lease and uses the published fence. A slow consumer drops observations, never video.
use super::*;
use std::sync::Arc;

const SLOTS: usize = 4;

#[derive(Clone)]
pub(crate) struct Publication {
    pub frame: ExportedD3D12Frame,
    pub ticket: Arc<()>,
}
struct Slot {
    texture: ID3D12Resource,
    allocator: ID3D12CommandAllocator,
    list: ID3D12GraphicsCommandList,
    size: (u32, u32),
    ticket: Arc<()>,
    source: Option<ExportedD3D12Frame>,
    finished: u64,
}
impl Slot {
    fn new(device: &ID3D12Device, size: (u32, u32)) -> Result<Self, (i32, String)> {
        let texture = create_texture_2d(
            device,
            size.0,
            size.1,
            DXGI_FORMAT_NV12,
            D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS,
            D3D12_RESOURCE_STATE_COMMON,
        )?;
        unsafe {
            let allocator: ID3D12CommandAllocator = device
                .CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT)
                .map_err(gpu_error)?;
            let list: ID3D12GraphicsCommandList = device
                .CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &allocator, None)
                .map_err(gpu_error)?;
            list.Close().map_err(gpu_error)?;
            Ok(Self {
                texture,
                allocator,
                list,
                size,
                ticket: Arc::new(()),
                source: None,
                finished: 0,
            })
        }
    }
}
pub(super) fn gpu_error(e: windows::core::Error) -> (i32, String) {
    (AR_ERR_GPU, e.to_string())
}

#[derive(Default)]
pub(super) struct Pool(Vec<Slot>);

impl D3D12Presenter {
    pub(crate) fn publish(
        &mut self,
        src: &ExportedD3D12Frame,
    ) -> Result<Option<Publication>, (i32, String)> {
        self.copy_picture(src).inspect_err(|_| {
            // An earlier display or copy may already be reading the source.
            src.invalidate_producer();
            self.completion.failed.store(true, Ordering::Release);
        })
    }

    fn copy_picture(
        &mut self,
        src: &ExportedD3D12Frame,
    ) -> Result<Option<Publication>, (i32, String)> {
        self.completion.check().map_err(|e| (AR_ERR_GPU, e))?;
        let desc = unsafe { src.resource.GetDesc() };
        if desc.Format != DXGI_FORMAT_NV12
            || desc.DepthOrArraySize != 1
            || desc.MipLevels != 1
            || desc.Width > 16384
            || desc.Height > 16384
            || desc.Width < u64::from(src.width)
            || desc.Height < src.height
        {
            return Err((AR_ERR_GPU, "Unsupported decoder surface.".into()));
        }
        let size = (desc.Width as u32, desc.Height);
        let done = unsafe { self.fence.GetCompletedValue() };
        if done == u64::MAX {
            return Err((AR_ERR_GPU, "GPU removed during export.".into()));
        }
        let pool = &mut self.publication.0;
        let free = pool
            .iter()
            .position(|s| s.finished <= done && Arc::strong_count(&s.ticket) == 1);
        let index = if let Some(i) = free {
            i
        } else if pool.len() < SLOTS {
            pool.push(Slot::new(&self.device, size)?);
            pool.len() - 1
        } else {
            return Ok(None);
        };
        let slot = &mut pool[index];
        if slot.size != size {
            *slot = Slot::new(&self.device, size)?;
        }
        slot.source = Some(src.clone());
        let list = &slot.list;
        unsafe {
            slot.allocator.Reset().map_err(gpu_error)?;
            list.Reset(&slot.allocator, None).map_err(gpu_error)?;
            barriers(
                list,
                [
                    transition_barrier(
                        &src.resource,
                        D3D12_RESOURCE_STATE_COMMON,
                        D3D12_RESOURCE_STATE_COPY_SOURCE,
                    ),
                    transition_barrier(
                        &slot.texture,
                        D3D12_RESOURCE_STATE_COMMON,
                        D3D12_RESOURCE_STATE_COPY_DEST,
                    ),
                ],
            );
            list.CopyResource(&slot.texture, &src.resource);
            barriers(
                list,
                [
                    transition_barrier(
                        &src.resource,
                        D3D12_RESOURCE_STATE_COPY_SOURCE,
                        D3D12_RESOURCE_STATE_COMMON,
                    ),
                    transition_barrier(
                        &slot.texture,
                        D3D12_RESOURCE_STATE_COPY_DEST,
                        D3D12_RESOURCE_STATE_COMMON,
                    ),
                ],
            );
            list.Close().map_err(gpu_error)?;
            self.queue
                .Wait(&src.fence, src.fence_value)
                .map_err(gpu_error)?;
            let command = list.cast::<ID3D12CommandList>().map_err(gpu_error)?;
            self.completion
                .execute(&self.queue, &self.fence, &mut self.fence_value, command)
                .map_err(|e| (AR_ERR_GPU, e))?;
            slot.finished = self.fence_value;
        }
        Ok(Some(Publication {
            ticket: slot.ticket.clone(),
            frame: ExportedD3D12Frame {
                producer: None,
                resource: slot.texture.clone(),
                fence: self.fence.clone(),
                fence_value: slot.finished,
                width: src.width,
                height: src.height,
                pts_ns: src.pts_ns,
                decoded_qpc: src.decoded_qpc,
            },
        }))
    }

    /// Order future reference reads and decoder writes behind the last GPU read of this picture.
    pub(crate) fn finish_picture(
        &mut self,
        decoder: &crate::decode::H264Decoder,
        frame: &ExportedD3D12Frame,
    ) -> Result<(), (i32, String)> {
        if let Some(bridge) = &mut self.shared_bridge
            && let Some(slot) = bridge
                .slots
                .iter_mut()
                .find(|s| s.d3d12_res == frame.resource)
        {
            slot.finished = self.fence_value;
        }
        decoder.after_present(&self.fence, self.fence_value)
    }
}
