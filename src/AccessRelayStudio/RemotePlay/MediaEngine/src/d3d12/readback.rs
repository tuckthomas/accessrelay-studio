//! GPU-side NV12 conversion and optional color masks. A private queue consumes a
//! published texture and retains its pool ticket until the readback fence completes.
use super::{publication::Publication, *};
use crate::{
    platform::Handle,
    vision::frame::{Colors, Frame, Metadata},
};
use windows::Win32::Graphics::{
    Direct3D12::{
        D3D12_BUFFER_UAV, D3D12_HEAP_TYPE_READBACK, D3D12_RANGE, D3D12_UAV_DIMENSION_BUFFER,
    },
    Dxgi::Common::DXGI_FORMAT_R32_UINT,
};
type Error = (i32, String);
fn problem(s: &str) -> Error {
    (AR_ERR_GPU, s.into())
}

// Only one direct observation lane may own submissions at once. If a driver
// stalls during stop, keep its last submission alive without blocking shutdown.
// A replacement reader can reuse this lane only after the fence completes.
static LANE: std::sync::Mutex<Option<Analysis>> = std::sync::Mutex::new(None);
pub(crate) struct Readback(std::sync::MutexGuard<'static, Option<Analysis>>);
struct Analysis {
    device: ID3D12Device,
    queue: ID3D12CommandQueue,
    allocator: ID3D12CommandAllocator,
    list: ID3D12GraphicsCommandList,
    signature: ID3D12RootSignature,
    pso: ID3D12PipelineState,
    heap: ID3D12DescriptorHeap,
    buffer: ID3D12Resource,
    read: ID3D12Resource,
    fence: ID3D12Fence,
    done: Handle,
    value: u64,
    pending: Option<Publication>,
    capacity: usize,
}
impl Analysis {
    fn create(device: ID3D12Device, capacity: usize) -> Result<Self, Error> {
        let bytes = (capacity * 4) as u64;
        let (signature, pso, heap) =
            compute::nv12_program(&device, include_bytes!("analysis.hlsl"), 16, 3)?;
        let buffer = create_buffer(
            &device,
            bytes,
            D3D12_HEAP_TYPE_DEFAULT,
            D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
            D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
        )?;
        let read = create_buffer(
            &device,
            bytes,
            D3D12_HEAP_TYPE_READBACK,
            D3D12_RESOURCE_FLAG_NONE,
            D3D12_RESOURCE_STATE_COPY_DEST,
        )?;
        let done = Handle::event(false).ok_or_else(|| problem("Missing GPU readback event"))?;
        unsafe {
            let queue: ID3D12CommandQueue = device
                .CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC {
                    Type: D3D12_COMMAND_LIST_TYPE_DIRECT,
                    ..Default::default()
                })
                .map_err(gpu_error)?;
            let allocator: ID3D12CommandAllocator = device
                .CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT)
                .map_err(gpu_error)?;
            let list: ID3D12GraphicsCommandList = device
                .CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &allocator, Some(&pso))
                .map_err(gpu_error)?;
            list.Close().map_err(gpu_error)?;
            let fence: ID3D12Fence = device
                .CreateFence(0, D3D12_FENCE_FLAG_NONE)
                .map_err(gpu_error)?;
            let inc = device
                .GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV)
                as usize;
            let cpu = heap.GetCPUDescriptorHandleForHeapStart();
            let view = D3D12_UNORDERED_ACCESS_VIEW_DESC {
                Format: DXGI_FORMAT_R32_UINT,
                ViewDimension: D3D12_UAV_DIMENSION_BUFFER,
                Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 {
                    Buffer: D3D12_BUFFER_UAV {
                        NumElements: capacity as u32,
                        ..Default::default()
                    },
                },
            };
            device.CreateUnorderedAccessView(
                &buffer,
                None,
                Some(&view),
                D3D12_CPU_DESCRIPTOR_HANDLE {
                    ptr: cpu.ptr + 2 * inc,
                },
            );
            Ok(Self {
                device,
                queue,
                allocator,
                list,
                signature,
                pso,
                heap,
                buffer,
                read,
                fence,
                done,
                value: 0,
                pending: None,
                capacity,
            })
        }
    }
    fn completed(&mut self) -> Result<bool, Error> {
        if self.pending.is_none() {
            return Ok(true);
        }
        let value = unsafe { self.fence.GetCompletedValue() };
        if value == u64::MAX {
            self.pending = None;
            return Err(problem("Analysis device removed"));
        }
        if value < self.value {
            return Ok(false);
        }
        self.pending = None;
        Ok(true)
    }
    fn dispatch(
        &mut self,
        source: &Publication,
        colors: Option<Colors>,
        words: usize,
    ) -> Result<(), Error> {
        let frame = &source.frame;
        let mut constants = [0u32; 16];
        constants[..3].copy_from_slice(&[frame.width, frame.height, u32::from(colors.is_some())]);
        if let Some(colors) = colors {
            constants[4..15].copy_from_slice(&colors.values.map(f32::to_bits));
        }
        unsafe {
            let inc = self
                .device
                .GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV)
                as usize;
            let cpu = self.heap.GetCPUDescriptorHandleForHeapStart();
            for (i, format) in [DXGI_FORMAT_R8_UNORM, DXGI_FORMAT_R8G8_UNORM]
                .into_iter()
                .enumerate()
            {
                let view = D3D12_SHADER_RESOURCE_VIEW_DESC {
                    Format: format,
                    ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
                    Shader4ComponentMapping: DEFAULT_SHADER_4_COMPONENT_MAPPING,
                    Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                        Texture2D: D3D12_TEX2D_SRV {
                            MipLevels: 1,
                            PlaneSlice: i as u32,
                            ..Default::default()
                        },
                    },
                };
                self.device.CreateShaderResourceView(
                    &frame.resource,
                    Some(&view),
                    D3D12_CPU_DESCRIPTOR_HANDLE {
                        ptr: cpu.ptr + i * inc,
                    },
                );
            }
            let list = &self.list;
            self.allocator.Reset().map_err(gpu_error)?;
            list.Reset(&self.allocator, &self.pso).map_err(gpu_error)?;
            barriers(
                list,
                [transition_barrier(
                    &frame.resource,
                    D3D12_RESOURCE_STATE_COMMON,
                    D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE,
                )],
            );
            list.SetComputeRootSignature(&self.signature);
            list.SetDescriptorHeaps(&[Some(self.heap.clone())]);
            list.SetComputeRootDescriptorTable(0, self.heap.GetGPUDescriptorHandleForHeapStart());
            list.SetComputeRoot32BitConstants(1, 16, constants.as_ptr().cast(), 0);
            list.Dispatch(frame.width.div_ceil(64), frame.height.div_ceil(8), 1);
            barriers(
                list,
                [
                    transition_barrier(
                        &frame.resource,
                        D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE,
                        D3D12_RESOURCE_STATE_COMMON,
                    ),
                    transition_barrier(
                        &self.buffer,
                        D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                        D3D12_RESOURCE_STATE_COPY_SOURCE,
                    ),
                ],
            );
            list.CopyBufferRegion(&self.read, 0, &self.buffer, 0, (words * 4) as u64);
            barriers(
                list,
                [transition_barrier(
                    &self.buffer,
                    D3D12_RESOURCE_STATE_COPY_SOURCE,
                    D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                )],
            );
            list.Close().map_err(gpu_error)?;
            let commands: ID3D12CommandList = list.cast().map_err(gpu_error)?;
            self.queue
                .Wait(&frame.fence, frame.fence_value)
                .map_err(gpu_error)?;
            self.pending = Some(source.clone());
            self.value += 1;
            self.queue.ExecuteCommandLists(&[Some(commands)]);
            self.queue
                .Signal(&self.fence, self.value)
                .map_err(gpu_error)?;
            self.fence
                .SetEventOnCompletion(self.value, HANDLE(self.done.0 as *mut c_void))
                .map_err(gpu_error)?;
        }
        Ok(())
    }
    fn copy(&self, frame: &mut Frame, words: usize) -> Result<(), Error> {
        let mut ptr = std::ptr::null_mut();
        let range = D3D12_RANGE {
            Begin: 0,
            End: words * 4,
        };
        if frame.pixels.len() + frame.mask.len() * 4 != range.End || words > self.capacity {
            return Err(problem("Readback size changed"));
        }
        unsafe {
            self.read
                .Map(0, Some(&range), Some(&mut ptr))
                .map_err(gpu_error)?;
            if ptr.is_null() {
                self.read.Unmap(0, Some(&D3D12_RANGE::default()));
                return Err(problem("Missing readback mapping"));
            }
            let data = ptr.cast::<u8>();
            std::ptr::copy_nonoverlapping(data, frame.pixels.as_mut_ptr(), frame.pixels.len());
            if !frame.mask.is_empty() {
                std::ptr::copy_nonoverlapping(
                    data.add(frame.pixels.len()),
                    frame.mask.as_mut_ptr().cast::<u8>(),
                    frame.mask.len() * 4,
                );
            }
            self.read.Unmap(0, Some(&D3D12_RANGE::default()));
        }
        Ok(())
    }
}
impl Readback {
    pub fn acquire() -> Result<Self, Error> {
        let mut lane = LANE
            .try_lock()
            .map_err(|_| problem("The previous GPU reader is still active"))?;
        if let Some(ref mut gpu) = *lane {
            match gpu.completed() {
                Ok(false) => return Err(problem("The previous GPU readback did not retire")),
                _ => *lane = None,
            }
        }
        Ok(Self(lane))
    }
    /// A late fence leaves the ticket in this worker. Never wait for it on the presentation thread.
    pub fn convert(
        &mut self,
        source: &Publication,
        out: &mut Frame,
        meta: Metadata,
        colors: Option<Colors>,
    ) -> Result<bool, Error> {
        if !meta.valid()
            || meta.width != source.frame.width as usize
            || meta.height != source.frame.height as usize
            || colors.is_some_and(|c| !c.valid())
        {
            return Err(problem("Invalid analysis dimensions or color rules"));
        }
        if let Some(gpu) = &mut *self.0
            && !gpu.completed()?
        {
            return Ok(false);
        }
        let mut device: Option<ID3D12Device> = None;
        unsafe {
            source
                .frame
                .resource
                .GetDevice(&mut device)
                .map_err(gpu_error)?;
        }
        let device = device.ok_or_else(|| problem("Missing GPU device"))?;
        let words = (meta.width
            + if colors.is_some() {
                meta.width.div_ceil(8)
            } else {
                0
            })
            * meta.height;
        if self
            .0
            .as_ref()
            .is_none_or(|g| g.device != device || g.capacity < words)
        {
            *self.0 = Some(Analysis::create(device, words)?);
        }
        let gpu = self.0.as_mut().unwrap();
        gpu.done.reset();
        gpu.dispatch(source, colors, words)?;
        if !gpu.completed()? {
            gpu.done.wait(40);
            if !gpu.completed()? {
                return Ok(false);
            }
        }
        if !out.resize(meta, colors.is_some()) {
            return Err(problem("Analysis storage limit"));
        }
        gpu.copy(out, words)?;
        Ok(true)
    }
}
impl Drop for Readback {
    fn drop(&mut self) {
        let Some(mut gpu) = self.0.take() else {
            return;
        };
        if matches!(gpu.completed(), Ok(false)) {
            // A timeout is not a completed copy. Keep the retained slot and resources alive until
            // the GPU signals completion or Windows reports device removal.
            let _ = unsafe { gpu.queue.Signal(&gpu.fence, gpu.value) };
            gpu.done.wait(50);
            if matches!(gpu.completed(), Ok(false)) {
                *self.0 = Some(gpu);
            }
        }
    }
}
