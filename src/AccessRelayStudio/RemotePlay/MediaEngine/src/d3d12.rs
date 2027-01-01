pub(crate) mod publication;
mod compute;
pub(crate) mod readback;
use publication::gpu_error;
use std::ffi::c_void;
use std::sync::{Arc, Mutex, atomic::{AtomicBool, Ordering}};

use windows::Win32::{
    Foundation::{CloseHandle, HANDLE, HWND},
    Graphics::{
        Direct3D::{D3D_FEATURE_LEVEL_11_0, Fxc::D3DCompile},
        Direct3D11::{
            D3D11_BIND_SHADER_RESOURCE, D3D11_BOX, D3D11_FENCE_FLAG_SHARED,
            D3D11_RESOURCE_MISC_SHARED, D3D11_RESOURCE_MISC_SHARED_NTHANDLE, D3D11_TEXTURE2D_DESC,
            D3D11_USAGE_DEFAULT, ID3D11Device, ID3D11Device5, ID3D11DeviceContext,
            ID3D11DeviceContext4, ID3D11Fence, ID3D11Texture2D,
        },
        Direct3D12::{
            D3D12_COMMAND_LIST_TYPE_DIRECT, D3D12_COMMAND_QUEUE_DESC, D3D12_CPU_DESCRIPTOR_HANDLE,
            D3D12_DESCRIPTOR_HEAP_DESC, D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
            D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, D3D12_DESCRIPTOR_RANGE,
            D3D12_DESCRIPTOR_RANGE_TYPE_SRV, D3D12_DESCRIPTOR_RANGE_TYPE_UAV,
            D3D12_FENCE_FLAG_NONE, D3D12_HEAP_FLAG_NONE, D3D12_HEAP_PROPERTIES,
            D3D12_HEAP_TYPE_DEFAULT, D3D12_HEAP_TYPE_UPLOAD, D3D12_PLACED_SUBRESOURCE_FOOTPRINT,
            D3D12_RESOURCE_BARRIER, D3D12_RESOURCE_BARRIER_0,
            D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, D3D12_RESOURCE_BARRIER_FLAG_NONE,
            D3D12_RESOURCE_BARRIER_TYPE_TRANSITION, D3D12_RESOURCE_DESC,
            D3D12_RESOURCE_DIMENSION_BUFFER, D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS,
            D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_FLAG_NONE,
            D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST,
            D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_GENERIC_READ,
            D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_PRESENT,
            D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATES,
            D3D12_RESOURCE_TRANSITION_BARRIER, D3D12_ROOT_CONSTANTS, D3D12_ROOT_DESCRIPTOR_TABLE,
            D3D12_ROOT_PARAMETER, D3D12_ROOT_PARAMETER_0, D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS,
            D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE, D3D12_ROOT_SIGNATURE_DESC,
            D3D12_ROOT_SIGNATURE_FLAG_NONE, D3D12_SHADER_BYTECODE, D3D12_SHADER_RESOURCE_VIEW_DESC,
            D3D12_SHADER_RESOURCE_VIEW_DESC_0, D3D12_SHADER_VISIBILITY_ALL,
            D3D12_SRV_DIMENSION_TEXTURE2D, D3D12_TEX2D_SRV, D3D12_TEX2D_UAV,
            D3D12_TEXTURE_COPY_LOCATION, D3D12_TEXTURE_COPY_LOCATION_0,
            D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT, D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
            D3D12_TEXTURE_LAYOUT_ROW_MAJOR, D3D12_TEXTURE_LAYOUT_UNKNOWN,
            D3D12_UAV_DIMENSION_TEXTURE2D, D3D12_UNORDERED_ACCESS_VIEW_DESC,
            D3D12_UNORDERED_ACCESS_VIEW_DESC_0, D3D12_COMPUTE_PIPELINE_STATE_DESC,
            D3D12CreateDevice, D3D12SerializeRootSignature, D3D_ROOT_SIGNATURE_VERSION_1,
            ID3D12CommandAllocator, ID3D12CommandList, ID3D12CommandQueue, ID3D12DescriptorHeap,
            ID3D12Device, ID3D12Fence, ID3D12GraphicsCommandList, ID3D12PipelineState,
            ID3D12Resource, ID3D12RootSignature,
        },
        Dxgi::{
            Common::{
                DXGI_ALPHA_MODE_IGNORE, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_NV12,
                DXGI_FORMAT_R8_UNORM, DXGI_FORMAT_R8G8_UNORM, DXGI_SAMPLE_DESC,
            },
            CreateDXGIFactory2, DXGI_CREATE_FACTORY_FLAGS, DXGI_FRAME_STATISTICS,
            DXGI_SCALING_STRETCH, DXGI_SHARED_RESOURCE_READ, DXGI_SWAP_CHAIN_DESC1,
            DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT, DXGI_SWAP_EFFECT_FLIP_DISCARD,
            DXGI_USAGE_RENDER_TARGET_OUTPUT, IDXGIAdapter1, IDXGIFactory4, IDXGIResource1,
            IDXGISwapChain3,
        },
    },
    System::Performance::{QueryPerformanceCounter, QueryPerformanceFrequency},
};
use windows::core::{GUID, IUnknown, Interface, s};

use crate::{
    abi::{AR_CAP_D3D12_AVAILABLE, AR_CAP_D3D12_VIDEO_DECODE, AR_CAP_WARP_AVAILABLE, AR_ERR_GPU},
    decode::DecodeTier,
};

// Official d3d12video.h IID_ID3D12VideoDevice
const IID_ID3D12_VIDEO_DEVICE: GUID = GUID::from_u128(0x1f052807_0b46_4acc_8a89_364f793718a4);
const DEFAULT_SHADER_4_COMPONENT_MAPPING: u32 = 0x1688;
const SHARED_RING_LEN: usize = 3;

pub fn qpc_now() -> i64 {
    let mut now = 0i64;
    let _ = unsafe { QueryPerformanceCounter(&mut now) };
    now
}

pub fn qpc_frequency() -> i64 {
    let mut freq = 0i64;
    let _ = unsafe { QueryPerformanceFrequency(&mut freq) };
    freq
}

pub fn probe_capabilities() -> (u32, u32) {
    let mut caps = 0u32;
    let mut tier = DecodeTier::Software;
    unsafe {
        let mut device: Option<ID3D12Device> = None;
        if D3D12CreateDevice(None::<&IUnknown>, D3D_FEATURE_LEVEL_11_0, &mut device).is_ok()
            && let Some(dev) = device
        {
            caps |= AR_CAP_D3D12_AVAILABLE;
            let mut video_ptr: *mut c_void = std::ptr::null_mut();
            let has_video =
                dev.query(&IID_ID3D12_VIDEO_DEVICE, &mut video_ptr).is_ok() && !video_ptr.is_null();
            if has_video {
                drop(IUnknown::from_raw(video_ptr));
                caps |= AR_CAP_D3D12_VIDEO_DECODE;
                tier = DecodeTier::D3D12Video;
            } else {
                tier = DecodeTier::D3D11Mft;
            }
        }
        if let Ok(factory) = CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))
            && let Ok(warp) = factory.EnumWarpAdapter::<IDXGIAdapter1>()
        {
            let mut warp_dev: Option<ID3D12Device> = None;
            if let Ok(warp_unk) = warp.cast::<IUnknown>()
                && D3D12CreateDevice(&warp_unk, D3D_FEATURE_LEVEL_11_0, &mut warp_dev).is_ok()
            {
                caps |= AR_CAP_WARP_AVAILABLE;
            }
        }
    }
    (caps, tier as u32)
}

// A command list can be in flight even when its following Signal fails. Only
// advance the published fence after Signal succeeds. A failed queue is never
// reset, returned to a pool, or trusted to have released its source textures.
pub(crate) struct QueueFence {
    event: Option<crate::platform::Handle>,
    pub(crate) failed: Arc<AtomicBool>,
    unmarked: bool,
}

impl QueueFence {
    pub(crate) fn new() -> Result<Self, String> {
        let event = crate::platform::Handle::event(false)
            .ok_or_else(|| "Cannot create GPU completion event".to_owned())?;
        Ok(Self {
            event: Some(event),
            failed: Arc::new(AtomicBool::new(false)),
            unmarked: false,
        })
    }

    pub(crate) fn check(&self) -> Result<(), String> {
        if self.failed.load(Ordering::Acquire) {
            return Err("GPU queue is no longer usable".into());
        }
        Ok(())
    }

    pub(crate) fn fail(&self, message: String) -> String {
        self.failed.store(true, Ordering::Release);
        message
    }

    pub(crate) fn wait(&self, fence: &ID3D12Fence, value: u64) -> Result<(), String> {
        self.check()?;
        let mut done = unsafe { fence.GetCompletedValue() };
        if done < value {
            let event = self.event.as_ref().expect("live queue event");
            unsafe { fence.SetEventOnCompletion(value, HANDLE(event.0 as *mut c_void)) }
                .map_err(|e| self.fail(format!("Cannot arm GPU fence: {e}")))?;
            if !event.wait(250) {
                return Err(self.fail("GPU fence wait failed or exceeded 250 ms".into()));
            }
            done = unsafe { fence.GetCompletedValue() };
        }
        if done == u64::MAX || done < value {
            return Err(self.fail("GPU removed or fence incomplete".into()));
        }
        Ok(())
    }

    pub(crate) fn execute(
        &mut self,
        queue: &ID3D12CommandQueue,
        fence: &ID3D12Fence,
        value: &mut u64,
        list: ID3D12CommandList,
    ) -> Result<(), String> {
        self.check()?;
        let next = *value + 1;
        self.unmarked = true;
        unsafe {
            queue.ExecuteCommandLists(&[Some(list)]);
            queue.Signal(fence, next).map_err(|e| self.fail(format!("GPU signal failed: {e}")))?;
        }
        self.unmarked = false;
        *value = next;
        Ok(())
    }

    pub(crate) fn retire(
        &mut self,
        queue: &ID3D12CommandQueue,
        fence: &ID3D12Fence,
        value: u64,
        retain: impl FnOnce() -> Box<dyn Send>,
    ) {
        if !self.unmarked && self.wait(fence, value).is_ok() {
            return;
        }
        let target = value + u64::from(self.unmarked);
        if unsafe { fence.GetCompletedValue() } >= target {
            // Includes UINT64_MAX on device removal. No queue work can resume.
            return;
        }
        let pending = Pending {
            queue: queue.clone(),
            fence: fence.clone(),
            target,
            retry_signal: self.unmarked,
            _event: self.event.take().expect("live queue event"),
            _resources: retain(),
        };
        let mut state = RETIRED.lock().unwrap_or_else(|e| e.into_inner());
        state.jobs.push(pending);
        state.start();
    }
}

struct Pending {
    queue: ID3D12CommandQueue,
    fence: ID3D12Fence,
    target: u64,
    retry_signal: bool,
    _event: crate::platform::Handle,
    _resources: Box<dyn Send>,
}

impl Pending {
    fn busy(&mut self) -> bool {
        if unsafe { self.fence.GetCompletedValue() } >= self.target {
            return false;
        }
        if self.retry_signal && unsafe { self.queue.Signal(&self.fence, self.target) }.is_ok() {
            self.retry_signal = false;
        }
        true
    }
}

// A stalled driver must not turn reconnect into an unbounded queue of live
// command allocators. Retain unfinished work until the fence or device retires.
// One short-lived worker releases it even when no new playback is requested.
struct Retirement {
    jobs: Vec<Pending>,
    running: bool,
}
static RETIRED: Mutex<Retirement> = Mutex::new(Retirement { jobs: Vec::new(), running: false });

impl Retirement {
    fn start(&mut self) {
        if self.running || self.jobs.is_empty() {
            return;
        }
        let worker = std::thread::Builder::new().name("ar-gpu-retire".into()).spawn(|| {
            let mut work = Vec::new();
            loop {
                {
                    let mut state = RETIRED.lock().unwrap_or_else(|e| e.into_inner());
                    work.append(&mut state.jobs);
                    if work.is_empty() {
                        state.running = false;
                        return;
                    }
                }
                // Poll and release COM references outside the lock used by teardown.
                work.retain_mut(Pending::busy);
                if !work.is_empty() {
                    std::thread::sleep(std::time::Duration::from_millis(100));
                }
            }
        });
        // If the thread could not start, the jobs remain owned. Retry on open.
        self.running = worker.is_ok();
    }
}

pub(crate) fn check_retirement() -> Result<(), String> {
    let mut state = RETIRED.lock().unwrap_or_else(|e| e.into_inner());
    state.start();
    if state.running || !state.jobs.is_empty() {
        Err("Previous GPU work is still pending".into())
    } else {
        Ok(())
    }
}

#[derive(Clone)]
pub struct ExportedD3D12Frame {
    pub(crate) producer: Option<Arc<AtomicBool>>,
    pub resource: ID3D12Resource,
    pub fence: ID3D12Fence,
    pub fence_value: u64,
    pub width: u32,
    pub height: u32,
    pub pts_ns: i64,
    pub decoded_qpc: i64,
}

impl ExportedD3D12Frame {
    fn invalidate_producer(&self) {
        if let Some(failed) = &self.producer {
            failed.store(true, Ordering::Release);
        }
    }
}

unsafe impl Send for ExportedD3D12Frame {}
unsafe impl Sync for ExportedD3D12Frame {}

struct SharedSlot {
    finished: u64,
    d3d11_tex: ID3D11Texture2D,
    d3d12_res: ID3D12Resource,
}

struct CachedD3D12Device(ID3D12Device);
unsafe impl Send for CachedD3D12Device {}
unsafe impl Sync for CachedD3D12Device {}

static HW_D3D12_DEVICE: Mutex<Option<CachedD3D12Device>> = Mutex::new(None);
static WARP_D3D12_DEVICE: Mutex<Option<CachedD3D12Device>> = Mutex::new(None);

pub(crate) fn shared_hw_d3d12_device() -> Result<ID3D12Device, (i32, String)> {
    let factory = unsafe {
        CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))
            .map_err(|e| (AR_ERR_GPU, format!("CreateDXGIFactory2 failed: {e}")))?
    };
    get_or_create_d3d12_device(&factory, false)
}

fn get_or_create_d3d12_device(
    factory: &IDXGIFactory4,
    warp: bool,
) -> Result<ID3D12Device, (i32, String)> {
    let cache = if warp { &WARP_D3D12_DEVICE } else { &HW_D3D12_DEVICE };
    let mut opt = cache.lock().map_err(|_| (AR_ERR_GPU, "D3D12 device cache unavailable".to_string()))?;
    if let Some(device) = opt.as_ref() && unsafe { device.0.GetDeviceRemovedReason() }.is_ok() {
        return Ok(device.0.clone());
    }
    opt.take();
    *opt = (|| unsafe {
        let adapter: Option<IDXGIAdapter1> = if warp {
            Some(factory.EnumWarpAdapter::<IDXGIAdapter1>().ok()?)
        } else {
            None
        };
        let mut device: Option<ID3D12Device> = None;
        let adapter_unk: Option<IUnknown> =
            adapter.as_ref().and_then(|a| a.cast::<IUnknown>().ok());
        if D3D12CreateDevice(adapter_unk.as_ref(), D3D_FEATURE_LEVEL_11_0, &mut device).is_ok() {
            device.map(CachedD3D12Device)
        } else {
            None
        }
    })();
    opt.as_ref()
        .map(|c| c.0.clone())
        .ok_or_else(|| (AR_ERR_GPU, format!("D3D12CreateDevice(warp={warp}) failed")))
}

struct SharedBridge {
    source: ID3D11Device,
    width: u32,
    height: u32,
    slots: Vec<SharedSlot>,
    next_slot: usize,
    d3d11_ctx4: ID3D11DeviceContext4,
    d3d11_fence: ID3D11Fence,
    d3d12_fence: ID3D12Fence,
    fence_value: u64,
}

struct CpuUploadState {
    width: u32,
    height: u32,
    nv12_res: ID3D12Resource,
    upload_buf: ID3D12Resource,
    y_pitch: u32,
    uv_offset: u64,
    state: D3D12_RESOURCE_STATES,
}

struct PresentPipeline {
    root_sig: ID3D12RootSignature,
    pso: ID3D12PipelineState,
    heap: ID3D12DescriptorHeap,
    bgra_res: ID3D12Resource,
    width: u32,
    height: u32,
}

pub struct D3D12Presenter {
    device: ID3D12Device,
    queue: ID3D12CommandQueue,
    allocators: [ID3D12CommandAllocator; 2],
    allocator_fences: [u64; 2],
    frame_idx: usize,
    cmd_list: ID3D12GraphicsCommandList,
    fence: ID3D12Fence,
    completion: QueueFence,
    fence_value: u64,
    swapchain: Option<IDXGISwapChain3>,
    low_latency: bool,
    publication: publication::Pool,
    in_flight: [Option<ExportedD3D12Frame>; 2],
    shared_bridge: Option<SharedBridge>,
    cpu_upload: Option<CpuUploadState>,
    present_pipe: Option<PresentPipeline>,
    warp: bool,
    pub width: u32,
    pub height: u32,
}

static HEADLESS_HW_PRESENTER: Mutex<Option<D3D12Presenter>> = Mutex::new(None);

unsafe impl Send for D3D12Presenter {}
unsafe impl Sync for D3D12Presenter {}

// Own the same free-threaded D3D objects as the presenter until retirement.
// Only the retirement worker drops them. It never drives the immediate context.
struct PresentWork {
    _allocators: [ID3D12CommandAllocator; 2],
    _list: ID3D12GraphicsCommandList,
    _swapchain: Option<IDXGISwapChain3>,
    _publication: publication::Pool,
    _sources: [Option<ExportedD3D12Frame>; 2],
    _bridge: Option<SharedBridge>,
    _upload: Option<CpuUploadState>,
    _pipeline: Option<PresentPipeline>,
}
unsafe impl Send for PresentWork {}

impl Drop for D3D12Presenter {
    fn drop(&mut self) {
        self.completion.retire(&self.queue, &self.fence, self.fence_value, || {
            Box::new(PresentWork {
                _allocators: self.allocators.clone(),
                _list: self.cmd_list.clone(),
                _swapchain: self.swapchain.take(),
                _publication: std::mem::take(&mut self.publication),
                _sources: std::mem::take(&mut self.in_flight),
                _bridge: self.shared_bridge.take(),
                _upload: self.cpu_upload.take(),
                _pipeline: self.present_pipe.take(),
            })
        });
    }
}

impl D3D12Presenter {
    /// Reuses a headless hardware `D3D12Presenter` across sessions/decoders to avoid
    /// paying ~75 ms of `CreateCommandQueue` driver overhead and WDDM queue handle retention.
    pub fn acquire_headless(width: u32, height: u32, low_latency: bool) -> Result<Self, (i32, String)> {
        check_retirement().map_err(|e| (AR_ERR_GPU, e))?;
        let pooled = HEADLESS_HW_PRESENTER.lock().ok().and_then(|mut g| g.take());
        if let Some(mut p) = pooled && unsafe { p.device.GetDeviceRemovedReason() }.is_ok() {
            p.low_latency = low_latency;
            p.width = width.max(2);
            p.height = height.max(2);
            return Ok(p);
        }
        Self::create(width, height, false, low_latency, false)
    }

    pub fn recycle_headless(self) {
        if self.warp || self.swapchain.is_some() || unsafe { self.device.GetDeviceRemovedReason() }.is_err() {
            return;
        }
        if self.wait_for_fence(self.fence_value).is_err() { return; }
        if let Ok(mut pool) = HEADLESS_HW_PRESENTER.lock()
            && pool.is_none()
        {
            *pool = Some(self);
        }
    }

    pub fn create(
        width: u32,
        height: u32,
        compose: bool,
        low_latency: bool,
        warp: bool,
    ) -> Result<Self, (i32, String)> {
        Self::create_internal(width, height, compose, None, low_latency, warp)
    }

    pub fn create_for_hwnd(
        hwnd: isize,
        width: u32,
        height: u32,
        low_latency: bool,
    ) -> Result<Self, (i32, String)> {
        Self::create_internal(width, height, false, Some(hwnd), low_latency, false)
    }

    fn create_internal(
        width: u32,
        height: u32,
        compose: bool,
        hwnd: Option<isize>,
        low_latency: bool,
        warp: bool,
    ) -> Result<Self, (i32, String)> {
        check_retirement().map_err(|e| (AR_ERR_GPU, e))?;
        let w = width.max(2);
        let h = height.max(2);
        unsafe {
            let factory = CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0))
                .map_err(|e| (AR_ERR_GPU, format!("CreateDXGIFactory2 failed: {e}")))?;
            let device = get_or_create_d3d12_device(&factory, warp)?;

            let q_desc = D3D12_COMMAND_QUEUE_DESC {
                Type: D3D12_COMMAND_LIST_TYPE_DIRECT,
                ..Default::default()
            };
            let queue: ID3D12CommandQueue = device
                .CreateCommandQueue(&q_desc)
                .map_err(|e| (AR_ERR_GPU, format!("CreateCommandQueue failed: {e}")))?;
            let alloc0: ID3D12CommandAllocator = device
                .CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT)
                .map_err(|e| (AR_ERR_GPU, format!("CreateCommandAllocator(0) failed: {e}")))?;
            let alloc1: ID3D12CommandAllocator = device
                .CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT)
                .map_err(|e| (AR_ERR_GPU, format!("CreateCommandAllocator(1) failed: {e}")))?;
            let cmd_list: ID3D12GraphicsCommandList = device
                .CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &alloc0, None)
                .map_err(|e| (AR_ERR_GPU, format!("CreateCommandList failed: {e}")))?;
            let _ = cmd_list.Close();
            let fence: ID3D12Fence = device
                .CreateFence(0, D3D12_FENCE_FLAG_NONE)
                .map_err(|e| (AR_ERR_GPU, format!("CreateFence failed: {e}")))?;
            let flags = if low_latency {
                DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT.0 as u32
            } else {
                0
            };
            let sc_desc = DXGI_SWAP_CHAIN_DESC1 {
                Width: w,
                Height: h,
                Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                Stereo: false.into(),
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                BufferUsage: DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount: 2,
                Scaling: DXGI_SCALING_STRETCH,
                SwapEffect: DXGI_SWAP_EFFECT_FLIP_DISCARD,
                AlphaMode: DXGI_ALPHA_MODE_IGNORE,
                Flags: flags,
            };

            let swapchain = if let Some(raw_hwnd) = hwnd {
                let sc1 = factory
                    .CreateSwapChainForHwnd(
                        &queue,
                        HWND(raw_hwnd as *mut c_void),
                        &sc_desc,
                        None,
                        None,
                    )
                    .map_err(|e| (AR_ERR_GPU, format!("CreateSwapChainForHwnd failed: {e}")))?;
                let sc3 = sc1
                    .cast::<IDXGISwapChain3>()
                    .map_err(|e| (AR_ERR_GPU, format!("IDXGISwapChain3 cast failed: {e}")))?;
                if low_latency {
                    let _ = sc3.SetMaximumFrameLatency(1);
                }
                Some(sc3)
            } else if compose {
                let sc1 = factory
                    .CreateSwapChainForComposition(&queue, &sc_desc, None)
                    .map_err(|e| {
                        (AR_ERR_GPU, format!("CreateSwapChainForComposition failed: {e}"))
                    })?;
                let sc3 = sc1
                    .cast::<IDXGISwapChain3>()
                    .map_err(|e| (AR_ERR_GPU, format!("IDXGISwapChain3 cast failed: {e}")))?;
                if low_latency {
                    let _ = sc3.SetMaximumFrameLatency(1);
                }
                Some(sc3)
            } else {
                None
            };

            // Create the owned auto-reset event only after swap-chain setup.
            let completion = QueueFence::new().map_err(|e| (AR_ERR_GPU, e))?;
            Ok(Self {
                device,
                queue,
                allocators: [alloc0, alloc1],
                allocator_fences: [0, 0],
                frame_idx: 0,
                cmd_list,
                fence,
                completion,
                fence_value: 0,
                swapchain,
                low_latency,
                publication: publication::Pool::default(),
                in_flight: [None, None],
                shared_bridge: None,
                cpu_upload: None,
                present_pipe: None,
                warp,
                width: w,
                height: h,
            })
        }
    }

    pub fn has_swapchain(&self) -> bool {
        self.swapchain.is_some()
    }

    pub fn preallocate_shared_bridge(
        &mut self,
        d3d11_dev: &ID3D11Device,
        d3d11_ctx: &ID3D11DeviceContext,
        width: u32,
        height: u32,
    ) -> Result<(), (i32, String)> {
        if width == 0 || height == 0 {
            return Ok(());
        }
        if self.shared_bridge.as_ref().is_none_or(|b| b.width != width || b.height != height || b.source.as_raw() != d3d11_dev.as_raw()) {
            self.wait_for_fence(self.fence_value)?;
            let bridge = self.create_shared_bridge(d3d11_dev, d3d11_ctx, width, height)?;
            self.shared_bridge = Some(bridge);
        }
        Ok(())
    }

    fn wait_for_fence(&self, value: u64) -> Result<(), (i32, String)> {
        self.completion.wait(&self.fence, value).map_err(|e| (AR_ERR_GPU, e))
    }

    /// Zero-copy GPU bridge from D3D11 DXVA NV12 texture array slice to a shared
    /// `ID3D12Resource` + shared `ID3D12Fence` ready for Vision compute shaders.
    #[allow(clippy::too_many_arguments)]
    pub fn import_d3d11_nv12(
        &mut self,
        d3d11_dev: &ID3D11Device,
        d3d11_ctx: &ID3D11DeviceContext,
        src_tex: &ID3D11Texture2D,
        subresource: u32,
        width: u32,
        height: u32,
        pts_ns: i64,
        decoded_qpc: i64,
    ) -> Result<ExportedD3D12Frame, (i32, String)> {
        if self.shared_bridge.as_ref().is_none_or(|b| b.width != width || b.height != height || b.source.as_raw() != d3d11_dev.as_raw()) {
            self.wait_for_fence(self.fence_value)?;
            let bridge = self.create_shared_bridge(d3d11_dev, d3d11_ctx, width, height)?;
            self.shared_bridge = Some(bridge);
        }
        let bridge = self.shared_bridge.as_ref().unwrap();
        let slot_idx = bridge.next_slot % bridge.slots.len();
        self.wait_for_fence(bridge.slots[slot_idx].finished)?;
        let bridge = self.shared_bridge.as_mut().unwrap();
        bridge.next_slot = bridge.next_slot.wrapping_add(1);
        let slot = &bridge.slots[slot_idx];

        let bx = D3D11_BOX {
            left: 0,
            top: 0,
            front: 0,
            right: width,
            bottom: height,
            back: 1,
        };
        unsafe {
            d3d11_ctx.CopySubresourceRegion(
                &slot.d3d11_tex,
                0,
                0,
                0,
                0,
                src_tex,
                subresource,
                Some(&bx),
            );
            bridge
                .d3d11_ctx4
                .Signal(&bridge.d3d11_fence, bridge.fence_value + 1)
                .map_err(|e| (AR_ERR_GPU, self.completion.fail(format!("D3D11 fence Signal failed: {e}"))))?;
            bridge.fence_value += 1;
            d3d11_ctx.Flush();
        }

        Ok(ExportedD3D12Frame {
            producer: None,
            resource: slot.d3d12_res.clone(),
            fence: bridge.d3d12_fence.clone(),
            fence_value: bridge.fence_value,
            width,
            height,
            pts_ns,
            decoded_qpc,
        })
    }

    fn create_shared_bridge(
        &self,
        d3d11_dev: &ID3D11Device,
        d3d11_ctx: &ID3D11DeviceContext,
        width: u32,
        height: u32,
    ) -> Result<SharedBridge, (i32, String)> {
        unsafe {
            let d3d11_ctx4: ID3D11DeviceContext4 = d3d11_ctx
                .cast()
                .map_err(|e| (AR_ERR_GPU, format!("ID3D11DeviceContext4 cast failed: {e}")))?;
            let desc = D3D11_TEXTURE2D_DESC {
                Width: width,
                Height: height,
                MipLevels: 1,
                ArraySize: 1,
                Format: DXGI_FORMAT_NV12,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Usage: D3D11_USAGE_DEFAULT,
                BindFlags: D3D11_BIND_SHADER_RESOURCE.0 as u32,
                CPUAccessFlags: 0,
                MiscFlags: (D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED).0 as u32,
            };
            let mut slots = Vec::with_capacity(SHARED_RING_LEN);
            for _ in 0..SHARED_RING_LEN {
                let mut tex_opt: Option<ID3D11Texture2D> = None;
                d3d11_dev
                    .CreateTexture2D(&desc, None, Some(&mut tex_opt))
                    .map_err(|e| (AR_ERR_GPU, format!("D3D11 shared NV12 CreateTexture2D failed: {e}")))?;
                let d3d11_tex = tex_opt.ok_or((AR_ERR_GPU, "CreateTexture2D returned null".into()))?;
                let dxgi_res: IDXGIResource1 = d3d11_tex
                    .cast()
                    .map_err(|e| (AR_ERR_GPU, format!("IDXGIResource1 cast failed: {e}")))?;
                let nt_handle = dxgi_res
                    .CreateSharedHandle(None, DXGI_SHARED_RESOURCE_READ.0, None)
                    .map_err(|e| (AR_ERR_GPU, format!("CreateSharedHandle(tex) failed: {e}")))?;
                let mut d3d12_res: Option<ID3D12Resource> = None;
                let open_res = self.device.OpenSharedHandle(nt_handle, &mut d3d12_res);
                let _ = CloseHandle(nt_handle);
                open_res.map_err(|e| (AR_ERR_GPU, format!("D3D12 OpenSharedHandle(tex) failed: {e}")))?;
                let d3d12_res =
                    d3d12_res.ok_or((AR_ERR_GPU, "OpenSharedHandle(tex) returned null".into()))?;
                slots.push(SharedSlot { d3d11_tex, d3d12_res, finished: 0 });
            }

            let dev5: ID3D11Device5 = d3d11_dev
                .cast()
                .map_err(|e| (AR_ERR_GPU, format!("ID3D11Device5 cast failed: {e}")))?;
            let mut d3d11_fence_opt: Option<ID3D11Fence> = None;
            dev5.CreateFence(0, D3D11_FENCE_FLAG_SHARED, &mut d3d11_fence_opt)
                .map_err(|e| (AR_ERR_GPU, format!("ID3D11Device5::CreateFence failed: {e}")))?;
            let d3d11_fence = d3d11_fence_opt.ok_or((AR_ERR_GPU, "ID3D11Device5::CreateFence returned null".into()))?;
            let fence_handle = d3d11_fence
                .CreateSharedHandle(None, 0x1000_0000 /* GENERIC_ALL */, None)
                .map_err(|e| (AR_ERR_GPU, format!("ID3D11Fence::CreateSharedHandle failed: {e}")))?;
            let mut d3d12_fence: Option<ID3D12Fence> = None;
            let open_f = self.device.OpenSharedHandle(fence_handle, &mut d3d12_fence);
            let _ = CloseHandle(fence_handle);
            open_f.map_err(|e| (AR_ERR_GPU, format!("D3D12 OpenSharedHandle(fence) failed: {e}")))?;
            let d3d12_fence =
                d3d12_fence.ok_or((AR_ERR_GPU, "OpenSharedHandle(fence) returned null".into()))?;

            Ok(SharedBridge {
                source: d3d11_dev.clone(),
                width,
                height,
                slots,
                next_slot: 0,
                d3d11_ctx4,
                d3d11_fence,
                d3d12_fence,
                fence_value: 0,
            })
        }
    }

    /// Uploads software-decoded NV12 planes to a D3D12 `NV12` texture and signals `_fence`.
    pub fn upload_cpu_nv12(
        &mut self,
        y: &[u8],
        uv: &[u8],
        width: u32,
        height: u32,
        pts_ns: i64,
        decoded_qpc: i64,
    ) -> Result<ExportedD3D12Frame, (i32, String)> {
        // Validate the complete, tightly packed planes before any raw row copy.
        if !(2..=16384).contains(&width) || !(2..=16384).contains(&height)
            || (width | height) & 1 != 0
            || y.len() < width as usize * height as usize
            || uv.len() < width as usize * (height / 2) as usize
        {
            return Err((AR_ERR_GPU, "Invalid NV12 dimensions or incomplete planes.".into()));
        }
        self.wait_for_fence(self.fence_value)?;
        if self.cpu_upload.as_ref().is_none_or(|u| u.width != width || u.height != height) {
            let y_pitch = (width + 255) & !255;
            let y_bytes = u64::from(y_pitch) * u64::from(height);
            let uv_offset = (y_bytes + 511) & !511u64;
            let total = uv_offset + u64::from(y_pitch) * u64::from(height / 2);
            let nv12_res = create_texture_2d(
                &self.device,
                width,
                height,
                DXGI_FORMAT_NV12,
                D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS,
                D3D12_RESOURCE_STATE_COMMON,
            )?;
            let upload_buf = create_buffer(
                &self.device,
                total,
                D3D12_HEAP_TYPE_UPLOAD,
                D3D12_RESOURCE_FLAG_NONE,
                D3D12_RESOURCE_STATE_GENERIC_READ,
            )?;
            self.cpu_upload = Some(CpuUploadState {
                width,
                height,
                nv12_res,
                upload_buf,
                y_pitch,
                uv_offset,
                state: D3D12_RESOURCE_STATE_COMMON,
            });
        }
        let slot = self.frame_idx & 1;
        self.frame_idx = self.frame_idx.wrapping_add(1);
        self.wait_for_fence(self.allocator_fences[slot])?;
        let up = self.cpu_upload.as_mut().unwrap();
        let w = width as usize;
        let h = height as usize;
        let pitch = up.y_pitch as usize;

        unsafe {
            let mut ptr: *mut u8 = std::ptr::null_mut();
            up.upload_buf
                .Map(0, None, Some(&mut ptr as *mut _ as *mut _))
                .map_err(|e| (AR_ERR_GPU, format!("upload Map failed: {e}")))?;
            for row in 0..h {
                std::ptr::copy_nonoverlapping(y.as_ptr().add(row * w), ptr.add(row * pitch), w);
            }
            for row in 0..(h / 2) {
                std::ptr::copy_nonoverlapping(
                    uv.as_ptr().add(row * w),
                    ptr.add(up.uv_offset as usize + row * pitch),
                    w,
                );
            }
            up.upload_buf.Unmap(0, None);

            self.allocators[slot]
                .Reset()
                .map_err(|e| (AR_ERR_GPU, format!("allocator Reset failed: {e}")))?;
            self.cmd_list
                .Reset(&self.allocators[slot], None)
                .map_err(|e| (AR_ERR_GPU, format!("cmd_list Reset failed: {e}")))?;

            if up.state != D3D12_RESOURCE_STATE_COPY_DEST {
                let barrier = transition_barrier(&up.nv12_res, up.state, D3D12_RESOURCE_STATE_COPY_DEST);
                barriers(&self.cmd_list, [barrier]);
                up.state = D3D12_RESOURCE_STATE_COPY_DEST;
            }
            let dst_y = D3D12_TEXTURE_COPY_LOCATION {
                pResource: std::mem::ManuallyDrop::new(Some(up.nv12_res.clone())),
                Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
            };
            let src_y = D3D12_TEXTURE_COPY_LOCATION {
                pResource: std::mem::ManuallyDrop::new(Some(up.upload_buf.clone())),
                Type: D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 {
                    PlacedFootprint: D3D12_PLACED_SUBRESOURCE_FOOTPRINT {
                        Offset: 0,
                        Footprint: windows::Win32::Graphics::Direct3D12::D3D12_SUBRESOURCE_FOOTPRINT {
                            Format: DXGI_FORMAT_R8_UNORM,
                            Width: width,
                            Height: height,
                            Depth: 1,
                            RowPitch: up.y_pitch,
                        },
                    },
                },
            };
            self.cmd_list.CopyTextureRegion(&dst_y, 0, 0, 0, &src_y, None);
            let dst_uv = D3D12_TEXTURE_COPY_LOCATION {
                pResource: std::mem::ManuallyDrop::new(Some(up.nv12_res.clone())),
                Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 1 },
            };
            let src_uv = D3D12_TEXTURE_COPY_LOCATION {
                pResource: std::mem::ManuallyDrop::new(Some(up.upload_buf.clone())),
                Type: D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 {
                    PlacedFootprint: D3D12_PLACED_SUBRESOURCE_FOOTPRINT {
                        Offset: up.uv_offset,
                        Footprint: windows::Win32::Graphics::Direct3D12::D3D12_SUBRESOURCE_FOOTPRINT {
                            Format: DXGI_FORMAT_R8G8_UNORM,
                            Width: width / 2,
                            Height: height / 2,
                            Depth: 1,
                            RowPitch: up.y_pitch,
                        },
                    },
                },
            };
            self.cmd_list.CopyTextureRegion(&dst_uv, 0, 0, 0, &src_uv, None);
            let _ = std::mem::ManuallyDrop::into_inner(dst_y.pResource);
            let _ = std::mem::ManuallyDrop::into_inner(src_y.pResource);
            let _ = std::mem::ManuallyDrop::into_inner(dst_uv.pResource);
            let _ = std::mem::ManuallyDrop::into_inner(src_uv.pResource);

            let to_common = transition_barrier(&up.nv12_res, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_COMMON);
            barriers(&self.cmd_list, [to_common]);
            up.state = D3D12_RESOURCE_STATE_COMMON;
            self.cmd_list.Close().map_err(|e| (AR_ERR_GPU, format!("Close failed: {e}")))?;

            let list = self.cmd_list.cast().map_err(gpu_error)?;
            self.completion.execute(&self.queue, &self.fence, &mut self.fence_value, list)
                .map_err(|e| (AR_ERR_GPU, e))?;
            self.allocator_fences[slot] = self.fence_value;

            Ok(ExportedD3D12Frame {
                producer: None,
                resource: up.nv12_res.clone(),
                fence: self.fence.clone(),
                fence_value: self.fence_value,
                width,
                height,
                pts_ns,
                decoded_qpc,
            })
        }
    }

    /// Presents an exported D3D12 NV12 frame onto the composition swap chain via
    /// a BT.709 NV12→BGRA compute pass (GPU-synchronized with `frame.fence`).
    pub fn present_nv12(&mut self, frame: &ExportedD3D12Frame) -> Result<(), (i32, String)> {
        self.present_inner(frame).inspect_err(|_| {
            // finish_picture cannot order decoder reuse on the error path.
            frame.invalidate_producer();
            self.completion.failed.store(true, Ordering::Release);
        })
    }

    fn present_inner(&mut self, frame: &ExportedD3D12Frame) -> Result<(), (i32, String)> {
        self.completion.check().map_err(|e| (AR_ERR_GPU, e))?;
        if self.swapchain.is_none() {
            return Ok(());
        }
        if frame.width > 0 && frame.height > 0 && (self.width != frame.width || self.height != frame.height) {
            self.resize(frame.width, frame.height)?;
        }
        let Some(sc) = self.swapchain.clone() else {
            return Ok(());
        };
        if self.present_pipe.as_ref().is_none_or(|p| p.width != frame.width || p.height != frame.height) {
            let pipe = self.create_present_pipeline(frame.width, frame.height)?;
            self.present_pipe = Some(pipe);
        }
        let pipe = self.present_pipe.as_ref().unwrap();

        let slot = self.frame_idx & 1;
        self.frame_idx = self.frame_idx.wrapping_add(1);
        // Double-buffered command allocator: wait only on the slot from 2 presents ago.
        self.wait_for_fence(self.allocator_fences[slot])?;
        unsafe {
            let inc = self.device.GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
            self.in_flight[slot] = Some(frame.clone());
            let mut cpu = pipe.heap.GetCPUDescriptorHandleForHeapStart();
            let mut gpu = pipe.heap.GetGPUDescriptorHandleForHeapStart();
            cpu.ptr += 3 * slot * inc as usize;
            gpu.ptr += 3 * slot as u64 * inc as u64;

            let y_srv = D3D12_SHADER_RESOURCE_VIEW_DESC {
                Format: DXGI_FORMAT_R8_UNORM,
                ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
                Shader4ComponentMapping: DEFAULT_SHADER_4_COMPONENT_MAPPING,
                Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                    Texture2D: D3D12_TEX2D_SRV { MipLevels: 1, PlaneSlice: 0, ..Default::default() },
                },
            };
            self.device.CreateShaderResourceView(&frame.resource, Some(&y_srv), cpu);

            let uv_srv = D3D12_SHADER_RESOURCE_VIEW_DESC {
                Format: DXGI_FORMAT_R8G8_UNORM,
                ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
                Shader4ComponentMapping: DEFAULT_SHADER_4_COMPONENT_MAPPING,
                Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                    Texture2D: D3D12_TEX2D_SRV { MipLevels: 1, PlaneSlice: 1, ..Default::default() },
                },
            };
            self.device.CreateShaderResourceView(
                &frame.resource,
                Some(&uv_srv),
                D3D12_CPU_DESCRIPTOR_HANDLE { ptr: cpu.ptr + inc as usize },
            );

            let back_idx = sc.GetCurrentBackBufferIndex();
            let backbuffer: ID3D12Resource = sc
                .GetBuffer(back_idx)
                .map_err(|e| (AR_ERR_GPU, format!("GetBuffer failed: {e}")))?;

            self.allocators[slot].Reset().map_err(|e| (AR_ERR_GPU, format!("allocator Reset failed: {e}")))?;
            self.cmd_list.Reset(&self.allocators[slot], &pipe.pso).map_err(|e| (AR_ERR_GPU, format!("cmd_list Reset failed: {e}")))?;

            let to_srv = transition_barrier(&frame.resource, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            barriers(&self.cmd_list, [to_srv]);
            self.cmd_list.SetComputeRootSignature(&pipe.root_sig);
            self.cmd_list.SetDescriptorHeaps(&[Some(pipe.heap.clone())]);
            self.cmd_list.SetComputeRootDescriptorTable(0, gpu);
            let dims = [frame.width, frame.height];
            self.cmd_list.SetComputeRoot32BitConstants(1, 2, dims.as_ptr() as *const c_void, 0);
            self.cmd_list.Dispatch(frame.width.div_ceil(8), frame.height.div_ceil(8), 1);

            let b1 = transition_barrier(&pipe.bgra_res, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE);
            let b2 = transition_barrier(&backbuffer, D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST);
            barriers(&self.cmd_list, [b1, b2]);
            self.cmd_list.CopyResource(&backbuffer, &pipe.bgra_res);
            let b3 = transition_barrier(&pipe.bgra_res, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            let b4 = transition_barrier(&backbuffer, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PRESENT);
            let b5 = transition_barrier(&frame.resource, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON);
            barriers(&self.cmd_list, [b3, b4, b5]);
            self.cmd_list.Close().map_err(|e| (AR_ERR_GPU, format!("Close failed: {e}")))?;

            self.queue.Wait(&frame.fence, frame.fence_value).map_err(gpu_error)?;
            let list = self.cmd_list.cast().map_err(gpu_error)?;
            self.completion.execute(&self.queue, &self.fence, &mut self.fence_value, list)
                .map_err(|e| (AR_ERR_GPU, e))?;
            self.allocator_fences[slot] = self.fence_value;
            sc.Present(if self.low_latency { 0 } else { 1 }, Default::default()).ok().map_err(gpu_error)?;
        }
        Ok(())
    }

    fn create_present_pipeline(&self, width: u32, height: u32) -> Result<PresentPipeline, (i32, String)> {
        const HLSL: &[u8] = b"
Texture2D<float> YPlane : register(t0);
Texture2D<float2> UvPlane : register(t1);
RWTexture2D<unorm float4> OutBgra : register(u0);
cbuffer Size : register(b0) { uint W; uint H; };
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (id.x >= W || id.y >= H) return;
    float y = YPlane.Load(int3(id.xy, 0)) * 255.0f - 16.0f;
    float2 uv = UvPlane.Load(int3(id.xy >> 1, 0)) * 255.0f - 128.0f;
    float l = 1.16438356f * y;
    float r = saturate((l + 1.79274107f * uv.y) / 255.0f);
    float g = saturate((l - 0.21324861f * uv.x - 0.53290933f * uv.y) / 255.0f);
    float b = saturate((l + 2.11240179f * uv.x) / 255.0f);
    // Typed BGRA UAVs accept logical RGBA components. The view packs the bytes.
    OutBgra[id.xy] = float4(r, g, b, 1.0f);
}\0";
        let (root_sig, pso, heap) = compute::nv12_program(&self.device, HLSL, 2, 6)?;
        unsafe {
            let bgra_res = create_texture_2d(
                &self.device,
                width,
                height,
                DXGI_FORMAT_B8G8R8A8_UNORM,
                D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
            )?;
            let inc = self.device.GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
            let cpu = heap.GetCPUDescriptorHandleForHeapStart();
            let uav_desc = D3D12_UNORDERED_ACCESS_VIEW_DESC {
                Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
                Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 {
                    Texture2D: D3D12_TEX2D_UAV::default(),
                },
            };
            for slot in 0..2 {
                self.device.CreateUnorderedAccessView(
                    &bgra_res, None, Some(&uav_desc),
                    D3D12_CPU_DESCRIPTOR_HANDLE { ptr: cpu.ptr + (3 * slot + 2) * inc as usize },
                );
            }

            Ok(PresentPipeline { root_sig, pso, heap, bgra_res, width, height })
        }
    }

    /// Returns an `AddRef`'d `IDXGISwapChain3*` owned by the caller (must `Release`).
    pub fn clone_swapchain_raw(&self) -> *mut c_void {
        match &self.swapchain {
            Some(sc) => sc.clone().into_raw(),
            None => std::ptr::null_mut(),
        }
    }

    pub fn resize(&mut self, width: u32, height: u32) -> Result<(), (i32, String)> {
        if width == 0 || height == 0 {
            return Err((AR_ERR_GPU, "invalid swap-chain dimensions".into()));
        }
        if self.swapchain.is_some() && self.width == width && self.height == height {
            return Ok(());
        }
        if let Some(sc) = &self.swapchain {
            self.wait_for_fence(self.fence_value)?;
            let flags = if self.low_latency {
                DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT
            } else {
                Default::default()
            };
            unsafe {
                sc.ResizeBuffers(0, width, height, DXGI_FORMAT_B8G8R8A8_UNORM, flags)
                    .map_err(|e| (AR_ERR_GPU, format!("ResizeBuffers failed: {e}")))?;
            }
        }
        self.width = width;
        self.height = height;
        Ok(())
    }

    pub fn submission_count(&self) -> Option<u32> {
        let sc = self.swapchain.as_ref()?;
        unsafe { sc.GetLastPresentCount() }.ok()
    }

    pub fn frame_statistics_qpc(&self) -> Option<(u32, i64)> {
        self.frame_statistics_full().map(|(count, _, sync_qpc)| (count, sync_qpc))
    }

    pub fn frame_statistics_full(&self) -> Option<(u32, u32, i64)> {
        let sc = self.swapchain.as_ref()?;
        let mut stats = DXGI_FRAME_STATISTICS::default();
        if unsafe { sc.GetFrameStatistics(&mut stats) }.is_ok() && stats.SyncQPCTime > 0 {
            Some((stats.PresentCount, stats.PresentRefreshCount, stats.SyncQPCTime))
        } else {
            None
        }
    }
}

fn create_buffer(
    device: &ID3D12Device,
    size: u64,
    heap_type: windows::Win32::Graphics::Direct3D12::D3D12_HEAP_TYPE,
    flags: windows::Win32::Graphics::Direct3D12::D3D12_RESOURCE_FLAGS,
    state: D3D12_RESOURCE_STATES,
) -> Result<ID3D12Resource, (i32, String)> {
    let heap = D3D12_HEAP_PROPERTIES { Type: heap_type, ..Default::default() };
    let desc = D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Width: size,
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        Flags: flags,
        ..Default::default()
    };
    let mut res: Option<ID3D12Resource> = None;
    unsafe { device.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, None, &mut res) }
        .map_err(|e| (AR_ERR_GPU, format!("CreateCommittedResource(buf) failed: {e}")))?;
    res.ok_or((AR_ERR_GPU, "CreateCommittedResource(buf) returned null".into()))
}

fn create_texture_2d(
    device: &ID3D12Device,
    width: u32,
    height: u32,
    format: windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT,
    flags: windows::Win32::Graphics::Direct3D12::D3D12_RESOURCE_FLAGS,
    state: D3D12_RESOURCE_STATES,
) -> Result<ID3D12Resource, (i32, String)> {
    let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() };
    let desc = D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
        Width: u64::from(width),
        Height: height,
        DepthOrArraySize: 1,
        MipLevels: 1,
        Format: format,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_UNKNOWN,
        Flags: flags,
        ..Default::default()
    };
    let mut res: Option<ID3D12Resource> = None;
    unsafe { device.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, None, &mut res) }
        .map_err(|e| (AR_ERR_GPU, format!("CreateCommittedResource(tex2d) failed: {e}")))?;
    res.ok_or((AR_ERR_GPU, "CreateCommittedResource(tex2d) returned null".into()))
}

// windows-rs represents the transition union with ManuallyDrop. The command list
// copies the descriptors, so release our cloned resource references immediately.
unsafe fn barriers<const N: usize>(list: &ID3D12GraphicsCommandList, mut items: [D3D12_RESOURCE_BARRIER; N]) {
    unsafe { list.ResourceBarrier(&items); }
    for item in &mut items {
        let mut t = unsafe { std::mem::ManuallyDrop::take(&mut item.Anonymous.Transition) };
        unsafe { std::mem::ManuallyDrop::drop(&mut t.pResource); }
    }
}

fn transition_barrier(
    resource: &ID3D12Resource,
    before: D3D12_RESOURCE_STATES,
    after: D3D12_RESOURCE_STATES,
) -> D3D12_RESOURCE_BARRIER {
    D3D12_RESOURCE_BARRIER {
        Type: D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
        Anonymous: D3D12_RESOURCE_BARRIER_0 {
            Transition: std::mem::ManuallyDrop::new(D3D12_RESOURCE_TRANSITION_BARRIER {
                pResource: std::mem::ManuallyDrop::new(Some(resource.clone())),
                Subresource: D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                StateBefore: before,
                StateAfter: after,
            }),
        },
    }
}
