//! Typed access to the app-local ONNX Runtime. The Rust dependency supplies C
//! declarations only. Models have one mutable owner and one cancellation handle.
use crate::{
    engine::{Error, invalid, state},
    platform::{Library, wide},
};
use ort_sys::*;
use std::{
    ffi::{CStr, CString, c_char},
    path::Path,
    ptr::{self, NonNull},
    sync::Arc,
};

type Result<T> = std::result::Result<T, Error>;
const FLOAT: ONNXTensorElementDataType =
    ONNXTensorElementDataType::ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT;
const MAX_FLOATS: usize = 32 * 1024 * 1024;
const OUTPUTS: usize = 8;
type Release<T> = unsafe extern "system" fn(*mut T);

fn check(api: &OrtApi, status: OrtStatusPtr) -> Result<()> {
    if status.0.is_null() {
        return Ok(());
    }
    unsafe {
        // Do not forward full error text. It may contain private model paths.
        let code = (api.GetErrorCode)(status.0);
        (api.ReleaseStatus)(status.0);
        Err(state(&format!("ONNX Runtime failed ({code:?})")))
    }
}

pub(crate) struct Runtime {
    table: NonNull<OrtApi>,
    env: NonNull<OrtEnv>,
    allocator: NonNull<OrtAllocator>,
    _dll: Library,
}
// The table and default allocator are shared by ORT. OrtEnv is process-wide.
// Each session and every associated value retain the library through destruction.
unsafe impl Send for Runtime {}
unsafe impl Sync for Runtime {}
impl Drop for Runtime {
    fn drop(&mut self) {
        unsafe { (self.api().ReleaseEnv)(self.env.as_ptr()) }
    }
}
impl Runtime {
    pub fn load() -> Result<Arc<Self>> {
        let path = std::env::current_exe()
            .map_err(|_| state("Cannot locate the application"))?
            .with_file_name("onnxruntime.dll");
        let dll = Library::bundled(&path).ok_or_else(|| state("Missing bundled ONNX Runtime"))?;
        unsafe {
            let base = dll
                .proc::<unsafe extern "system" fn() -> *const OrtApiBase>(c"OrtGetApiBase")
                .and_then(|get| get().as_ref())
                .ok_or_else(|| state("Missing ONNX interface"))?;
            let version = (base.GetVersionString)();
            if version.is_null() || CStr::from_ptr(version) != c"1.31.1" {
                return Err(state("Install Studio's matching ONNX Runtime 1.31.1"));
            }
            let table = NonNull::new((base.GetApi)(ORT_API_VERSION).cast_mut())
                .ok_or_else(|| state("ONNX API version mismatch"))?;
            let api = table.as_ref();
            let mut allocator = ptr::null_mut();
            check(api, (api.GetAllocatorWithDefaultOptions)(&mut allocator))?;
            let allocator =
                NonNull::new(allocator).ok_or_else(|| state("Missing ONNX allocator"))?;
            let mut env = ptr::null_mut();
            check(
                api,
                (api.CreateEnv)(
                    OrtLoggingLevel::ORT_LOGGING_LEVEL_WARNING,
                    c"AccessRelay".as_ptr(),
                    &mut env,
                ),
            )?;
            let env = NonNull::new(env).ok_or_else(|| state("Missing ONNX environment"))?;
            Ok(Arc::new(Self {
                table,
                env,
                allocator,
                _dll: dll,
            }))
        }
    }
    fn api(&self) -> &OrtApi {
        unsafe { self.table.as_ref() }
    }
    fn create<T>(
        self: &Arc<Self>,
        release: Release<T>,
        create: impl FnOnce(*mut *mut T) -> OrtStatusPtr,
    ) -> Result<Owned<T>> {
        let mut raw = ptr::null_mut();
        check(self.api(), create(&mut raw))?;
        self.owned(raw, release)
    }
    fn owned<T>(self: &Arc<Self>, raw: *mut T, release: Release<T>) -> Result<Owned<T>> {
        Ok(Owned {
            runtime: self.clone(),
            value: NonNull::new(raw).ok_or_else(|| state("Null ONNX resource"))?,
            release,
        })
    }
    fn string(
        &self,
        create: impl FnOnce(*mut OrtAllocator, *mut *mut c_char) -> OrtStatusPtr,
    ) -> Result<CString> {
        let api = self.api();
        let mut value = ptr::null_mut();
        let allocator = self.allocator.as_ptr();
        check(api, create(allocator, &mut value))?;
        if value.is_null() {
            return Err(invalid("model name or metadata"));
        }
        unsafe {
            let text = CStr::from_ptr(value);
            let copy = (text.to_bytes().len() <= 4 * 1024 * 1024).then(|| text.to_owned());
            check(api, (api.AllocatorFree)(allocator, value.cast()))?;
            copy.ok_or_else(|| invalid("model metadata size"))
        }
    }
    fn tensor(self: &Arc<Self>, shape: &[i64]) -> Result<Owned<OrtValue>> {
        let _ = count(shape, false)?;
        let api = self.api();
        self.create(api.ReleaseValue, |p| unsafe {
            (api.CreateTensorAsOrtValue)(
                self.allocator.as_ptr(),
                shape.as_ptr(),
                shape.len(),
                FLOAT,
                p,
            )
        })
    }
    fn options(self: &Arc<Self>, cuda: bool, release: bool) -> Result<Owned<OrtSessionOptions>> {
        let api = self.api();
        unsafe {
            let o = self.create(api.ReleaseSessionOptions, |p| (api.CreateSessionOptions)(p))?;
            let session = o.ptr();
            let threads = if cuda {
                2
            } else {
                std::thread::available_parallelism().map_or(1, |n| n.get().min(4)) as i32
            };
            check(
                api,
                (api.SetSessionGraphOptimizationLevel)(
                    session,
                    GraphOptimizationLevel::ORT_ENABLE_ALL,
                ),
            )?;
            check(
                api,
                (api.SetSessionExecutionMode)(session, ExecutionMode::ORT_SEQUENTIAL),
            )?;
            check(api, (api.SetIntraOpNumThreads)(session, threads))?;
            check(api, (api.SetInterOpNumThreads)(session, 1))?;
            for key in [
                c"session.intra_op.allow_spinning",
                c"session.inter_op.allow_spinning",
            ] {
                check(
                    api,
                    (api.AddSessionConfigEntry)(session, key.as_ptr(), c"0".as_ptr()),
                )?;
            }
            if cuda {
                let gpu = self.create(api.ReleaseCUDAProviderOptions, |p| {
                    (api.CreateCUDAProviderOptions)(p)
                })?;
                let keys = [
                    c"device_id",
                    c"gpu_mem_limit",
                    c"cudnn_conv_algo_search",
                    c"arena_extend_strategy",
                    c"do_copy_in_default_stream",
                ]
                .map(CStr::as_ptr);
                let vals = [
                    c"0",
                    if release {
                        c"2147483648"
                    } else {
                        c"1073741824"
                    },
                    c"HEURISTIC",
                    c"kSameAsRequested",
                    c"1",
                ]
                .map(CStr::as_ptr);
                check(
                    api,
                    (api.UpdateCUDAProviderOptions)(
                        gpu.ptr(),
                        keys.as_ptr(),
                        vals.as_ptr(),
                        if release { 5 } else { 3 },
                    ),
                )?;
                check(
                    api,
                    (api.SessionOptionsAppendExecutionProvider_CUDA_V2)(session, gpu.ptr()),
                )?;
                // Detection exports use mixed operators. The temporal model may never fall back to CPU.
                if release {
                    check(
                        api,
                        (api.AddSessionConfigEntry)(
                            session,
                            c"session.disable_cpu_ep_fallback".as_ptr(),
                            c"1".as_ptr(),
                        ),
                    )?;
                }
            }
            Ok(o)
        }
    }
}

struct Owned<T> {
    runtime: Arc<Runtime>,
    value: NonNull<T>,
    release: Release<T>,
}
impl<T> Owned<T> {
    fn ptr(&self) -> *mut T {
        self.value.as_ptr()
    }
}
impl<T> Drop for Owned<T> {
    fn drop(&mut self) {
        unsafe { (self.release)(self.ptr()) }
    }
}
pub(crate) struct Stop(Owned<OrtRunOptions>);
// RunOptionsSetTerminate is explicitly callable concurrently with Run.
unsafe impl Send for Stop {}
unsafe impl Sync for Stop {}
impl Stop {
    pub fn terminate(&self) {
        let api = self.0.runtime.api();
        let _ = check(api, unsafe { (api.RunOptionsSetTerminate)(self.0.ptr()) });
    }
}
fn count(shape: &[i64], empty: bool) -> Result<usize> {
    if shape.len() > 8 {
        return Err(invalid("model tensor rank"));
    }
    shape.iter().try_fold(1usize, |n, &d| {
        usize::try_from(d)
            .ok()
            .filter(|&v| (empty || v > 0) && v <= MAX_FLOATS)
            .and_then(|v| n.checked_mul(v))
            .filter(|&v| v <= MAX_FLOATS)
            .ok_or_else(|| invalid("model tensor dimensions"))
    })
}
fn dimensions(
    api: &OrtApi,
    desc: *const OrtTensorTypeAndShapeInfo,
    dims: &mut Vec<i64>,
) -> Result<()> {
    if desc.is_null() {
        return Err(invalid("model tensor type"));
    }
    let mut kind = ONNXTensorElementDataType::ONNX_TENSOR_ELEMENT_DATA_TYPE_UNDEFINED;
    let mut rank = 0;
    unsafe {
        check(api, (api.GetTensorElementType)(desc, &mut kind))?;
        check(api, (api.GetDimensionsCount)(desc, &mut rank))?;
        if rank > 8 || kind != FLOAT {
            return Err(invalid("model tensor type or rank"));
        }
        dims.resize(rank, 0);
        if rank > 0 {
            check(api, (api.GetDimensions)(desc, dims.as_mut_ptr(), rank))?;
        }
    }
    Ok(())
}
pub(crate) struct Node {
    pub name: CString,
    pub shape: Vec<i64>,
}
impl Node {
    fn read(session: &Owned<OrtSession>, index: usize, input: bool) -> Result<Self> {
        let rt = &session.runtime;
        let api = rt.api();
        let get_name = if input {
            api.SessionGetInputName
        } else {
            api.SessionGetOutputName
        };
        let get_info = if input {
            api.SessionGetInputTypeInfo
        } else {
            api.SessionGetOutputTypeInfo
        };
        let name = rt.string(|a, p| unsafe { get_name(session.ptr(), index, a, p) })?;
        let info = rt.create(api.ReleaseTypeInfo, |p| unsafe {
            get_info(session.ptr(), index, p)
        })?;
        let mut desc = ptr::null();
        check(api, unsafe {
            (api.CastTypeInfoToTensorInfo)(info.ptr(), &mut desc)
        })?;
        let mut shape = Vec::with_capacity(8);
        dimensions(api, desc, &mut shape)?;
        if name.as_bytes().is_empty() || shape.iter().any(|&d| d < -1 || d > MAX_FLOATS as i64) {
            return Err(invalid("model signature"));
        }
        Ok(Self { name, shape })
    }
}
struct Output {
    node: Node,
    dynamic: bool,
    shape: Vec<i64>,
    value: Option<Owned<OrtValue>>,
    data: *const f32,
    len: usize,
}
impl Output {
    fn new(rt: &Arc<Runtime>, node: Node) -> Result<Self> {
        let dynamic = node.shape.iter().any(|&v| v <= 0);
        let value = if dynamic {
            None
        } else {
            Some(rt.tensor(&node.shape)?)
        };
        let mut shape = Vec::with_capacity(8);
        shape.extend_from_slice(&node.shape);
        Ok(Self {
            node,
            dynamic,
            shape,
            value,
            data: ptr::null(),
            len: 0,
        })
    }
    fn finish(&mut self) -> Result<()> {
        let value = self
            .value
            .as_ref()
            .ok_or_else(|| invalid("missing model output"))?;
        let rt = &value.runtime;
        let api = rt.api();
        if self.dynamic {
            let desc = rt.create(api.ReleaseTensorTypeAndShapeInfo, |p| unsafe {
                (api.GetTensorTypeAndShape)(value.ptr(), p)
            })?;
            dimensions(api, desc.ptr(), &mut self.shape)?;
            if self.shape.len() != self.node.shape.len()
                || self
                    .shape
                    .iter()
                    .zip(&self.node.shape)
                    .any(|(&x, &d)| d >= 0 && d != x)
            {
                return Err(invalid("runtime output shape"));
            }
        }
        self.len = count(&self.shape, true)?;
        self.data = if self.len == 0 {
            NonNull::<f32>::dangling().as_ptr()
        } else {
            floats(value)?
        };
        Ok(())
    }
}
fn floats(value: &Owned<OrtValue>) -> Result<*mut f32> {
    let api = value.runtime.api();
    let mut data = ptr::null_mut();
    check(api, unsafe {
        (api.GetTensorMutableData)(value.ptr(), &mut data)
    })?;
    let data = data.cast::<f32>();
    if data.is_null() || !data.is_aligned() {
        return Err(invalid("runtime tensor storage"));
    }
    Ok(data)
}
struct DeviceInput {
    // The external allocation must be freed after the binding and the tensor.
    binding: Owned<OrtIoBinding>,
    _value: Owned<OrtValue>,
    _allocation: Arc<super::cuda::Memory>,
}
pub(crate) struct Runner {
    device: Option<DeviceInput>,
    input: Option<Owned<OrtValue>>,
    input_shape: Vec<i64>,
    outputs: Vec<Output>,
    pub input_node: Node,
    pub stop: Arc<Stop>,
    session: Owned<OrtSession>,
    valid: bool,
}
// Each runner moves to one worker. CPU tensors are owned by ORT. DeviceInput owns CUDA storage.
unsafe impl Send for Runner {}
impl Runner {
    pub fn open(rt: &Arc<Runtime>, path: &Path, cuda: bool, release: bool) -> Result<Self> {
        if !path.is_absolute()
            || !path.is_file()
            || !path
                .extension()
                .is_some_and(|s| s.eq_ignore_ascii_case("onnx"))
        {
            return Err(invalid("model path"));
        }
        let model = wide(path);
        if model.len() > 32768 || model[..model.len() - 1].contains(&0) {
            return Err(invalid("model path"));
        }
        let api = rt.api();
        let options = rt.options(cuda, release)?;
        let session = rt.create(api.ReleaseSession, |p| unsafe {
            (api.CreateSession)(rt.env.as_ptr(), model.as_ptr(), options.ptr(), p)
        })?;
        let (mut ni, mut no) = (0, 0);
        check(api, unsafe {
            (api.SessionGetInputCount)(session.ptr(), &mut ni)
        })?;
        check(api, unsafe {
            (api.SessionGetOutputCount)(session.ptr(), &mut no)
        })?;
        if ni != 1 || !(1..=OUTPUTS).contains(&no) {
            return Err(invalid("model input or output count"));
        }
        let input_node = Node::read(&session, 0, true)?;
        let mut outputs = Vec::with_capacity(no);
        for index in 0..no {
            outputs.push(Output::new(rt, Node::read(&session, index, false)?)?);
        }
        let stop = Arc::new(Stop(rt.create(api.ReleaseRunOptions, |p| unsafe {
            (api.CreateRunOptions)(p)
        })?));
        Ok(Self {
            session,
            stop,
            input_node,
            input: None,
            device: None,
            input_shape: Vec::with_capacity(8),
            outputs,
            valid: false,
        })
    }
    pub fn replacement(&self, path: &Path, cuda: bool) -> Result<Self> {
        let mut next = Self::open(&self.session.runtime, path, cuda, false)?;
        // Reuse the same cancellation options. There is one inference owner
        // for this lane, including while a replacement is warmed.
        next.stop = self.stop.clone();
        Ok(next)
    }
    pub fn output_count(&self) -> usize {
        self.outputs.len()
    }
    pub fn node(&self, index: usize) -> &Node {
        &self.outputs[index].node
    }
    pub fn metadata(&self, key: &CStr) -> Result<String> {
        let rt = &self.session.runtime;
        let api = rt.api();
        let meta = rt.create(api.ReleaseModelMetadata, |p| unsafe {
            (api.SessionGetModelMetadata)(self.session.ptr(), p)
        })?;
        rt.string(|a, p| unsafe {
            (api.ModelMetadataLookupCustomMetadataMap)(meta.ptr(), a, key.as_ptr(), p)
        })?
        .into_string()
        .map_err(|_| invalid("metadata UTF-8"))
    }
    pub fn prepare(&mut self, shape: &[i64]) -> Result<&mut [f32]> {
        self.valid = false;
        if self.device.is_some() {
            return Err(invalid("CPU input on a CUDA-bound model"));
        }
        let n = count(shape, false)?;
        if self.input.is_none() || self.input_shape != shape {
            let expected = &self.input_node.shape;
            if expected.len() != shape.len()
                || expected.iter().zip(shape).any(|(&d, &v)| d >= 0 && v != d)
            {
                return Err(invalid("model input shape"));
            }
            let value = self.session.runtime.tensor(shape)?;
            self.input = Some(value);
            self.input_shape.clear();
            self.input_shape.extend_from_slice(shape);
            // The allocator doesn't initialize tensors. Initialize before forming a slice.
            unsafe {
                floats(self.input.as_ref().unwrap())?.write_bytes(0, n);
            }
        }
        let p = floats(self.input.as_ref().unwrap())?;
        Ok(unsafe { std::slice::from_raw_parts_mut(p, n) })
    }
    pub(super) fn bind_gpu(&mut self, shape: &[i64], memory: Arc<super::cuda::Memory>) -> Result<()> {
        if self.device.is_some()
            || self.input.is_some()
            || self.input_node.shape != shape
            || count(shape, false)? * 4 != memory.bytes
            || self.outputs.len() != 1
        {
            return Err(invalid("device input binding"));
        }
        let output = self.outputs[0]
            .value
            .as_ref()
            .ok_or_else(|| invalid("dynamic temporal output"))?;
        let rt = &self.session.runtime;
        let api = rt.api();
        unsafe {
            let location = rt.create(api.ReleaseMemoryInfo, |p| {
                (api.CreateMemoryInfo)(
                    c"Cuda".as_ptr(),
                    OrtAllocatorType::OrtDeviceAllocator,
                    0,
                    OrtMemType::OrtMemTypeDefault,
                    p,
                )
            })?;
            let value = rt.create(api.ReleaseValue, |p| {
                (api.CreateTensorWithDataAsOrtValue)(
                    location.ptr(),
                    memory.input as *mut _,
                    memory.bytes,
                    shape.as_ptr(),
                    shape.len(),
                    FLOAT,
                    p,
                )
            })?;
            let binding = rt.create(api.ReleaseIoBinding, |p| {
                (api.CreateIoBinding)(self.session.ptr(), p)
            })?;
            check(
                api,
                (api.BindInput)(binding.ptr(), self.input_node.name.as_ptr(), value.ptr()),
            )?;
            check(
                api,
                (api.BindOutput)(
                    binding.ptr(),
                    self.outputs[0].node.name.as_ptr(),
                    output.ptr(),
                ),
            )?;
            self.device = Some(DeviceInput {
                binding,
                _value: value,
                _allocation: memory,
            });
        }
        Ok(())
    }
    pub fn run(&mut self) -> Result<()> {
        if let Some(device) = &self.device {
            self.valid = false;
            let api = self.session.runtime.api();
            unsafe {
                check(
                    api,
                    (api.RunWithBinding)(
                        self.session.ptr(),
                        self.stop.0.ptr(),
                        device.binding.ptr(),
                    ),
                )?;
                check(api, (api.SynchronizeBoundOutputs)(device.binding.ptr()))?;
            }
            self.outputs[0].finish()?;
            self.valid = true;
            return Ok(());
        }
        let input = self
            .input
            .as_ref()
            .ok_or_else(|| invalid("unprepared model input"))?
            .ptr();
        self.execute(input)
    }
    fn execute(&mut self, input: *const OrtValue) -> Result<()> {
        self.valid = false;
        let rt = &self.session.runtime;
        let api = rt.api();
        let mut names = [ptr::null(); OUTPUTS];
        let mut ptrs = [ptr::null_mut(); OUTPUTS];
        for (i, slot) in self.outputs.iter_mut().enumerate() {
            names[i] = slot.node.name.as_ptr();
            if slot.dynamic {
                slot.value = None;
            }
            if let Some(v) = &slot.value {
                ptrs[i] = v.ptr();
            }
        }
        let result = unsafe {
            (api.Run)(
                self.session.ptr(),
                self.stop.0.ptr(),
                &self.input_node.name.as_ptr(),
                &input,
                1,
                names.as_ptr(),
                self.outputs.len(),
                ptrs.as_mut_ptr(),
            )
        };
        // Adopt even partially returned dynamic outputs before propagating an error.
        for (slot, raw) in self.outputs.iter_mut().zip(ptrs) {
            if !raw.is_null() && slot.value.as_ref().is_none_or(|x| x.ptr() != raw) {
                slot.value = Some(rt.owned(raw, api.ReleaseValue)?);
            }
        }
        check(api, result)?;
        for slot in &mut self.outputs {
            slot.finish()?;
        }
        self.valid = true;
        Ok(())
    }
    pub fn output(&self, index: usize) -> Result<(&[i64], &[f32])> {
        let slot = self
            .outputs
            .get(index)
            .filter(|_| self.valid)
            .ok_or_else(|| invalid("model output index"))?;
        Ok((&slot.shape, unsafe {
            std::slice::from_raw_parts(slot.data, slot.len)
        }))
    }
}
