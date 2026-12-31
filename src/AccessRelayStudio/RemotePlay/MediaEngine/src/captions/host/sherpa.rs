//! Narrow dynamic bindings for the isolated SpeakerHost 2.0.4 CPU runtime.
//! Struct layout follows sherpa-onnx/c-api/c-api.h at tag v2.0.4. A different
//! version must be reviewed before enabling it (in particular Segment stride).
use crate::platform::Library;
use std::{
    ffi::{CStr, CString, c_char, c_void},
    fs::{File, OpenOptions},
    os::windows::fs::OpenOptionsExt,
    path::Path,
};

type Handle = *const c_void;
type Release = unsafe extern "C" fn(Handle);
struct Owned(Handle, Release);
impl Owned {
    fn new(raw: Handle, release: Release) -> Result<Self, String> {
        if raw.is_null() {
            return Err("Speaker model returned no handle.".into());
        }
        Ok(Self(raw, release))
    }
}
impl Drop for Owned {
    fn drop(&mut self) {
        unsafe {
            (self.1)(self.0);
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy)]
struct Embedding {
    model: *const c_char,
    num_threads: i32,
    debug: i32,
    provider: *const c_char,
}
#[repr(C)]
struct Pyannote {
    model: *const c_char,
    window_shift_ratio: f32,
}
#[repr(C)]
struct Segmentation {
    pyannote: Pyannote,
    num_threads: i32,
    debug: i32,
    provider: *const c_char,
}
#[repr(C)]
struct Clustering {
    num_clusters: i32,
    threshold: f32,
    compute_confidence: i32,
}
#[repr(C)]
struct Diarization {
    segmentation: Segmentation,
    embedding: Embedding,
    clustering: Clustering,
    min_duration_on: f32,
    min_duration_off: f32,
}
#[repr(C)]
struct Segment {
    start: f32,
    end: f32,
    speaker: i32,
    confidence: f32,
}

struct Api {
    create: unsafe extern "C" fn(*const Embedding) -> Handle,
    destroy: Release,
    dim: unsafe extern "C" fn(Handle) -> i32,
    stream: unsafe extern "C" fn(Handle) -> Handle,
    release_stream: Release,
    feed: unsafe extern "C" fn(Handle, i32, *const f32, i32),
    finish: unsafe extern "C" fn(Handle),
    ready: unsafe extern "C" fn(Handle, Handle) -> i32,
    compute: unsafe extern "C" fn(Handle, Handle) -> *const f32,
    release_embedding: Release,
    diarize: unsafe extern "C" fn(*const Diarization) -> Handle,
    destroy_diarizer: Release,
    rate: unsafe extern "C" fn(Handle) -> i32,
    process: unsafe extern "C" fn(Handle, *const f32, i32) -> Handle,
    destroy_result: Release,
    count: unsafe extern "C" fn(Handle) -> i32,
    sorted: unsafe extern "C" fn(Handle) -> *const Segment,
    destroy_segments: Release,
    _library: Library,
}
impl Api {
    fn load() -> Result<Self, String> {
        let exe = std::env::current_exe().map_err(|_| "Cannot locate speaker runtime.")?;
        let folder = exe
            .parent()
            .ok_or("Missing installation directory.")?
            .join("SpeakerHost");
        let lib = Library::bundled(&folder.join("sherpa-onnx-c-api.dll"))
            .ok_or("Missing speaker runtime.")?;
        macro_rules! get {
            ($name:expr) => {
                unsafe { lib.proc($name) }.ok_or("Incomplete speaker runtime.")?
            };
        }
        let version: unsafe extern "C" fn() -> *const c_char = get!(c"SherpaOnnxGetVersionStr");
        let version = unsafe { version() };
        if version.is_null()
            || !matches!(
                unsafe { CStr::from_ptr(version) }.to_bytes(),
                b"2.0.4" | b"v2.0.4"
            )
        {
            return Err("Unexpected speaker API version.".into());
        }
        Ok(Self {
            create: get!(c"SherpaOnnxCreateSpeakerEmbeddingExtractor"),
            destroy: get!(c"SherpaOnnxDestroySpeakerEmbeddingExtractor"),
            dim: get!(c"SherpaOnnxSpeakerEmbeddingExtractorDim"),
            stream: get!(c"SherpaOnnxSpeakerEmbeddingExtractorCreateStream"),
            release_stream: get!(c"SherpaOnnxDestroyOnlineStream"),
            feed: get!(c"SherpaOnnxOnlineStreamAcceptWaveform"),
            finish: get!(c"SherpaOnnxOnlineStreamInputFinished"),
            ready: get!(c"SherpaOnnxSpeakerEmbeddingExtractorIsReady"),
            compute: get!(c"SherpaOnnxSpeakerEmbeddingExtractorComputeEmbedding"),
            release_embedding: get!(c"SherpaOnnxSpeakerEmbeddingExtractorDestroyEmbedding"),
            diarize: get!(c"SherpaOnnxCreateOfflineSpeakerDiarization"),
            destroy_diarizer: get!(c"SherpaOnnxDestroyOfflineSpeakerDiarization"),
            rate: get!(c"SherpaOnnxOfflineSpeakerDiarizationGetSampleRate"),
            process: get!(c"SherpaOnnxOfflineSpeakerDiarizationProcess"),
            destroy_result: get!(c"SherpaOnnxOfflineSpeakerDiarizationDestroyResult"),
            count: get!(c"SherpaOnnxOfflineSpeakerDiarizationResultGetNumSegments"),
            sorted: get!(c"SherpaOnnxOfflineSpeakerDiarizationResultSortByStartTime"),
            destroy_segments: get!(c"SherpaOnnxOfflineSpeakerDiarizationDestroySegment"),
            _library: lib,
        })
    }
}

pub(super) struct Speaker {
    // All handles, pinned input files and strings outlive their C consumers.
    diarizer: Option<Owned>,
    extractor: Owned,
    dimension: usize,
    model: CString,
    _file: File,
    segmentation: Option<File>,
    api: Api,
}

fn lock_file(path: &Path) -> Result<File, String> {
    OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(path)
        .map_err(|_| "Cannot open speaker model.".into())
}

fn config(model: &CStr) -> Embedding {
    Embedding {
        model: model.as_ptr(),
        num_threads: 1,
        debug: 0,
        provider: c"cpu".as_ptr(),
    }
}

impl Speaker {
    pub(super) fn open(path: &str) -> Result<Self, String> {
        if !Path::new(path).is_absolute() {
            return Err("Invalid speaker model path.".into());
        }
        let file = lock_file(Path::new(path))?;
        let segmentation = Path::new("segmentation.onnx");
        let segmentation = if segmentation.exists() {
            Some(lock_file(segmentation)?)
        } else {
            None
        };
        let model = CString::new(path).map_err(|_| "Invalid speaker model path.")?;
        let api = Api::load()?;
        let extractor = Owned::new(unsafe { (api.create)(&config(&model)) }, api.destroy)?;
        let dimension = unsafe { (api.dim)(extractor.0) };
        if !(1..=4096).contains(&dimension) {
            return Err("Unexpected speaker dimension.".into());
        }
        Ok(Self {
            diarizer: None,
            extractor,
            dimension: dimension as usize,
            model,
            _file: file,
            segmentation,
            api,
        })
    }

    pub(super) fn extract(&self, samples: &[f32]) -> Result<Vec<f32>, String> {
        if samples.len() < 9600 {
            return Ok(Vec::new());
        }
        let api = &self.api;
        let model = self.extractor.0;
        // This call is synchronous. Both buffers are kept alive through compute.
        unsafe {
            let stream = Owned::new((api.stream)(model), api.release_stream)?;
            (api.feed)(stream.0, 16000, samples.as_ptr(), samples.len() as i32);
            (api.finish)(stream.0);
            if (api.ready)(model, stream.0) == 0 {
                return Ok(Vec::new());
            }
            let vector = Owned::new((api.compute)(model, stream.0).cast(), api.release_embedding)?;
            let values = std::slice::from_raw_parts(vector.0.cast::<f32>(), self.dimension);
            let norm = values.iter().map(|x| x * x).sum::<f32>().sqrt();
            if !norm.is_finite() || norm < 1e-8 {
                return Ok(Vec::new());
            }
            Ok(values.iter().map(|x| x / norm).collect())
        }
    }

    pub(super) fn turns(&mut self, samples: &[f32]) -> Result<Vec<[i32; 3]>, String> {
        if self.segmentation.is_none() {
            return Ok(Vec::new());
        }
        let api = &self.api;
        if self.diarizer.is_none() {
            let settings = Diarization {
                segmentation: Segmentation {
                    pyannote: Pyannote {
                        model: c"segmentation.onnx".as_ptr(),
                        window_shift_ratio: 0.0,
                    },
                    num_threads: 1,
                    debug: 0,
                    provider: c"cpu".as_ptr(),
                },
                embedding: config(&self.model),
                clustering: Clustering {
                    num_clusters: -1,
                    threshold: 0.75,
                    compute_confidence: 0,
                },
                min_duration_on: 0.25,
                min_duration_off: 0.2,
            };
            let diarizer = Owned::new(unsafe { (api.diarize)(&settings) }, api.destroy_diarizer)?;
            if unsafe { (api.rate)(diarizer.0) } != 16000 {
                return Err("Unexpected diarization rate.".into());
            }
            self.diarizer = Some(diarizer);
        }
        let diarizer = self.diarizer.as_ref().ok_or("Missing diarizer.")?;
        let ms =
            |s: f32| ((s * 1000.0).round_ties_even() as i32).clamp(0, (samples.len() / 16) as i32);
        unsafe {
            let result = Owned::new(
                (api.process)(diarizer.0, samples.as_ptr(), samples.len() as i32),
                api.destroy_result,
            )?;
            let n = (api.count)(result.0);
            if n == 0 {
                return Ok(Vec::new());
            }
            if !(1..=128).contains(&n) {
                return Err("Invalid speaker turn count.".into());
            }
            let sorted = Owned::new((api.sorted)(result.0).cast(), api.destroy_segments)?;
            let turns = std::slice::from_raw_parts(sorted.0.cast::<Segment>(), n as usize);
            let mut out = Vec::with_capacity(turns.len());
            for t in turns {
                if !t.start.is_finite() || !t.end.is_finite() || t.speaker < 0 {
                    return Err("Invalid speaker turn.".into());
                }
                out.push([ms(t.start), ms(t.end), t.speaker]);
            }
            Ok(out)
        }
    }
}
