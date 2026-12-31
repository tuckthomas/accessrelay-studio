//! Private audio.cpp 0.2 ABI. All handles belong to a single, short-lived worker
//! process. The DLL and its own compute runtime are loaded from the installed
//! package, never from the inherited search path or a saved profile.
use crate::platform::Library;
use std::{
    ffi::{CStr, CString, c_char, c_void},
    path::{Component, Path},
    ptr::{null, null_mut},
};
type Ptr = *mut c_void;
type Str = *const c_char;
type Free = unsafe extern "C" fn(Ptr);
const UNAVAILABLE: i32 = 7;

#[repr(C)]
struct ModelConfig {
    family: Str,
    config: Str,
    weights: Str,
    spec: Str,
}
#[repr(C)]
struct Backend {
    backend: Str,
    device: i32,
    threads: i32,
}

macro_rules! exports{
    ($($name:ident: ($($param:ty),*) $(-> $result:ty)?),+ $(,)?)=>{
        struct Api{
            $($name:unsafe extern "C" fn($($param),*) $(->$result)?,)+
            _library:Library
        }
        impl Api{
            fn load(library:Library)->Result<Self,String>{
                // Names, argument widths and calling conventions match audiocpp.h ABI 0.2.
                $(let $name=unsafe{library.proc(CStr::from_bytes_with_nul(
                    concat!("audiocpp_",stringify!($name),"\0").as_bytes()).unwrap())}
                    .ok_or("The audio engine is missing a required export.")?;)+
                Ok(Self{$($name,)+ _library:library})
            }
        }
    }
}
exports! {
    abi_version:()->u32,
    registry_create:(Ptr,*mut Ptr)->i32,registry_free:(Ptr),
    model_load:(Ptr,Str,*const ModelConfig,Ptr,*mut Ptr)->i32,model_free:(Ptr),
    model_supports:(Ptr,Str,Str)->i32,model_option_count:(Ptr,i32)->usize,
    model_option:(Ptr,i32,usize,*mut Str,Ptr,Ptr,Ptr,Ptr,Ptr,Ptr)->i32,
    options_create:()->Ptr,options_set:(Ptr,Str,Str)->i32,options_free:(Ptr),
    session_create:(Ptr,Str,Str,*const Backend,Ptr,*mut Ptr)->i32,
    session_run:(Ptr,Ptr,*mut Ptr)->i32,session_free:(Ptr),
    request_create:()->Ptr,request_free:(Ptr),
    request_set_audio:(Ptr,*const f32,usize,i32,i32)->i32,
    request_set_voice_audio:(Ptr,*const f32,usize,i32,i32)->i32,
    request_set_option:(Ptr,Str,Str)->i32,request_set_text:(Ptr,Str,Str)->i32,
    result_free:(Ptr),result_audio:(Ptr,*mut *const f32,*mut usize,*mut i32,*mut i32)->i32,
    result_text:(Ptr,*mut Str,*mut Str)->i32,
    stream_start:(Ptr,Ptr)->i32,stream_push:(Ptr,*const f32,usize,i32,i32,i64,*mut Ptr)->i32,
    stream_next_event:(Ptr,*mut Ptr)->i32,event_as_result:(Ptr)->Ptr,event_free:(Ptr)
}

fn checked(status: i32) -> Result<(), String> {
    if status == 0 {
        Ok(())
    } else {
        Err("The audio model could not complete its request.".into())
    }
}
fn cstr(text: &str) -> Result<CString, String> {
    CString::new(text).map_err(|_| "Invalid audio model setting.".into())
}
fn installed(engine: &str, model: &str) -> Result<Library, String> {
    let app = std::env::current_exe().map_err(|_| "Missing speech host.")?;
    let root = app
        .parent()
        .ok_or("Missing application path.")?
        .join("NeuralVoice");
    let engine = Path::new(engine);
    let model = Path::new(model);
    if engine.parent().as_deref() != Some(root.join("Engine").as_path())
        || model.parent().and_then(Path::parent) != Some(root.join("Models").as_path())
        || !model.ends_with("model.gguf")
        || !model.is_file()
        || engine
            .components()
            .chain(model.components())
            .any(|p| matches!(p, Component::ParentDir))
    {
        return Err("The downloaded voice package is incomplete.".into());
    }
    Library::bundled(&engine.join("audiocpp.dll"))
        .ok_or_else(|| "Cannot load the installed audio engine.".into())
}
// Never return a DLL handle to the caller. Resources drop before the Api that owns their code.
struct Resource(Ptr, Free);
impl Drop for Resource {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { (self.1)(self.0) }
        }
    }
}
impl Resource {
    fn new(p: Ptr, free: Free) -> Result<Self, String> {
        if p.is_null() {
            Err("The audio engine could not allocate a handle.".into())
        } else {
            Ok(Self(p, free))
        }
    }
    fn out(free: Free, create: impl FnOnce(*mut Ptr) -> i32) -> Result<Self, String> {
        let mut handle = Self(null_mut(), free);
        checked(create(&mut handle.0))?;
        if handle.0.is_null() {
            return Err("The audio engine returned an empty handle.".into());
        }
        Ok(handle)
    }
}
enum Task {
    Transcribe,
    Speak(bool),
    Convert,
}
pub(crate) struct Session {
    request: Resource,
    session: Resource,
    model: Resource,
    _registry: Resource,
    _family: CString,
    _model_path: CString,
    api: Api,
}
impl Session {
    fn open(
        engine: &str,
        family: &str,
        model: &str,
        task: Task,
        cpu: bool,
    ) -> Result<Self, String> {
        let api = Api::load(installed(engine, model)?)?;
        let version = unsafe { (api.abi_version)() };
        if version >> 16 != 0 || ((version >> 8) & 255) < 2 {
            return Err("Unsupported audio engine ABI.".into());
        }
        let registry = Resource::out(api.registry_free, |out| unsafe {
            (api.registry_create)(null_mut(), out)
        })?;
        let path = cstr(model)?;
        let family = cstr(family)?;
        let cfg = ModelConfig {
            family: family.as_ptr(),
            config: null(),
            weights: null(),
            spec: if matches!(task, Task::Convert) {
                c"embedded".as_ptr()
            } else {
                null()
            },
        };
        let model = Resource::out(api.model_free, |out| unsafe {
            (api.model_load)(registry.0, path.as_ptr(), &cfg, null_mut(), out)
        })?;
        let supported = |name: &CStr| unsafe {
            (api.model_supports)(model.0, name.as_ptr(), c"offline".as_ptr()) != 0
        };
        let n = std::thread::available_parallelism()
            .map(usize::from)
            .unwrap_or(1);
        let (name, mode, threads) = match task {
            Task::Transcribe if supported(c"asr") => (c"asr", c"offline", (n / 4).clamp(1, 4)),
            Task::Speak(true) if supported(c"clon") => (c"clon", c"offline", (n / 2).clamp(1, 8)),
            Task::Speak(_) if supported(c"tts") => (c"tts", c"offline", (n / 2).clamp(1, 8)),
            Task::Convert if family.as_c_str() == c"meanvc2" => (c"vc", c"streaming", 4),
            Task::Convert => (c"vc", c"offline", 6),
            _ => return Err("The installed model does not support this task.".into()),
        };
        let backend = Backend {
            backend: if cpu { c"cpu" } else { c"vulkan" }.as_ptr(),
            device: 0,
            threads: threads as i32,
        };
        let options = if matches!(task, Task::Convert) {
            let options = Resource::new(unsafe { (api.options_create)() }, api.options_free)?;
            if family.as_c_str() == c"miocodec" {
                checked(unsafe {
                    (api.options_set)(
                        options.0,
                        c"miocodec.weight_type".as_ptr(),
                        c"native".as_ptr(),
                    )
                })?;
            }
            Some(options)
        } else {
            None
        };
        let session = Resource::out(api.session_free, |out| unsafe {
            (api.session_create)(
                model.0,
                name.as_ptr(),
                mode.as_ptr(),
                &backend,
                options.as_ref().map_or(null_mut(), |o| o.0),
                out,
            )
        })?;
        let request = Resource::new(unsafe { (api.request_create)() }, api.request_free)?;
        Ok(Self {
            request,
            session,
            model,
            _registry: registry,
            _family: family,
            _model_path: path,
            api,
        })
    }
    fn reset(&mut self) -> Result<(), String> {
        self.request = Resource::new(
            unsafe { (self.api.request_create)() },
            self.api.request_free,
        )?;
        Ok(())
    }
    fn takes(&self, key: &CStr) -> bool {
        let count = unsafe { (self.api.model_option_count)(self.model.0, 0) }.min(4096);
        (0..count).any(|index| {
            let mut name = null();
            let status = unsafe {
                (self.api.model_option)(
                    self.model.0,
                    0,
                    index,
                    &mut name,
                    null_mut(),
                    null_mut(),
                    null_mut(),
                    null_mut(),
                    null_mut(),
                    null_mut(),
                )
            };
            status == 0 && !name.is_null() && unsafe { CStr::from_ptr(name) } == key
        })
    }
    fn option(&self, key: &CStr, value: &CStr) -> Result<(), String> {
        checked(unsafe {
            (self.api.request_set_option)(self.request.0, key.as_ptr(), value.as_ptr())
        })
    }
    fn input(&self, voice: bool, samples: &[f32], rate: usize) -> Result<(), String> {
        let set = if voice {
            self.api.request_set_voice_audio
        } else {
            self.api.request_set_audio
        };
        checked(unsafe {
            set(
                self.request.0,
                samples.as_ptr(),
                samples.len(),
                rate as i32,
                1,
            )
        })
    }
    fn run(&self) -> Result<Resource, String> {
        Resource::out(self.api.result_free, |out| unsafe {
            (self.api.session_run)(self.session.0, self.request.0, out)
        })
    }
    fn audio(&self, result: Ptr, speech: bool, out: &mut Vec<f32>) -> Result<usize, String> {
        out.clear();
        if result.is_null() {
            return Ok(0);
        }
        let (mut data, mut frames, mut rate, mut channels) = (null(), 0, 0, 0);
        let status = unsafe {
            (self.api.result_audio)(result, &mut data, &mut frames, &mut rate, &mut channels)
        };
        if status == UNAVAILABLE {
            return Ok(0);
        }
        checked(status)?;
        if frames == 0 {
            return Ok(0);
        }
        let maximum = if speech {
            300 * rate.max(0) as usize
        } else {
            48000 * 20
        };
        if data.is_null()
            || frames > maximum
            || !(8000..=192000).contains(&rate)
            || !(1..=8).contains(&channels)
            || (!speech && channels != 1)
        {
            return Err("Invalid audio model output.".into());
        }
        let samples = unsafe { std::slice::from_raw_parts(data, frames * channels as usize) };
        out.extend(samples.chunks_exact(channels as usize).map(|frame| {
            let x = frame.iter().sum::<f32>() / channels as f32;
            if x.is_finite() { x.clamp(-1., 1.) } else { 0. }
        }));
        Ok(rate as usize)
    }
}

pub(crate) struct Transcriber {
    session: Session,
    language: Option<CString>,
}
impl Transcriber {
    pub(crate) fn open(
        engine: &str,
        family: &str,
        model: &str,
        language: &str,
    ) -> Result<Self, String> {
        let session = Session::open(engine, family, model, Task::Transcribe, true)?;
        let language = if !language.is_empty() && language != "auto" && session.takes(c"language") {
            Some(cstr(language)?)
        } else {
            None
        };
        Ok(Self { session, language })
    }
    pub(crate) fn read(&mut self, samples: &[f32]) -> Result<String, String> {
        if samples.is_empty() || samples.len() > 16000 * 30 {
            return Err("Invalid transcription duration.".into());
        }
        let session = &mut self.session;
        session.reset()?;
        session.input(false, samples, 16000)?;
        if let Some(language) = self.language.as_deref() {
            session.option(c"language", language)?;
        }
        let result = session.run()?;
        let (mut text, mut lang) = (null(), null());
        let status = unsafe { (session.api.result_text)(result.0, &mut text, &mut lang) };
        if status == UNAVAILABLE {
            return Ok(String::new());
        }
        checked(status)?;
        if text.is_null() {
            return Ok(String::new());
        }
        let mut len = 0;
        while len < 4096 && unsafe { *text.add(len) } != 0 {
            len += 1;
        }
        let bytes = unsafe { std::slice::from_raw_parts(text.cast::<u8>(), len) };
        Ok(String::from_utf8_lossy(bytes).trim().to_owned())
    }
}

impl Session {
    pub(crate) fn speaker(
        engine: &str,
        family: &str,
        model: &str,
        voice: bool,
        cpu: bool,
    ) -> Result<Self, String> {
        let open = |cpu| Self::open(engine, family, model, Task::Speak(voice), cpu);
        if cpu {
            open(true)
        } else {
            open(false).or_else(|_| open(true))
        }
    }
    pub(crate) fn speak(
        &mut self,
        text: &str,
        reference: Option<&[f32]>,
        transcript: Option<&str>,
        out: &mut Vec<f32>,
    ) -> Result<usize, String> {
        self.reset()?;
        let text = cstr(text)?;
        checked(unsafe { (self.api.request_set_text)(self.request.0, text.as_ptr(), null()) })?;
        if let Some(reference) = reference {
            self.input(true, reference, 16000)?;
        }
        let transcript = transcript
            .filter(|v| !v.trim().is_empty())
            .map(cstr)
            .transpose()?;
        if let Some(value) = transcript
            .as_deref()
            .filter(|_| self.takes(c"reference_text"))
        {
            self.option(c"reference_text", value)?;
        }
        let result = self.run()?;
        let rate = self.audio(result.0, true, out)?;
        if rate == 0 {
            return Err("The model returned no speech.".into());
        }
        Ok(rate)
    }
    pub(crate) fn converter(
        engine: &str,
        family: &str,
        model: &str,
        cpu: bool,
        voice: &[f32],
        rate: usize,
    ) -> Result<Self, String> {
        let session = Self::open(engine, family, model, Task::Convert, cpu)?;
        session.input(true, voice, rate)?;
        match family {
            "tone_color_vc" => session.option(c"seed", c"1234")?,
            "seed_vc" => {
                session.option(c"route", c"v1_xlsr_hift_vc")?;
                session.option(c"num_inference_steps", c"8")?;
                session.option(c"seed", c"1234")?;
            }
            "chatterbox" => {
                session.option(c"num_inference_steps", c"6")?;
                session.option(c"seed", c"1234")?;
            }
            _ => (),
        }
        Ok(session)
    }
    pub(crate) fn convert(
        &mut self,
        samples: &[f32],
        rate: usize,
        out: &mut Vec<f32>,
    ) -> Result<usize, String> {
        self.input(false, samples, rate)?;
        let result = self.run()?;
        self.audio(result.0, false, out)
    }
    pub(crate) fn start(&mut self) -> Result<(), String> {
        checked(unsafe { (self.api.stream_start)(self.session.0, self.request.0) })
    }
    pub(crate) fn stream(
        &mut self,
        samples: &[f32],
        position: i64,
        buffer: &mut Vec<f32>,
        out: &mut Vec<f32>,
    ) -> Result<(), String> {
        out.clear();
        for index in 0..128 {
            let mut event = Resource(null_mut(), self.api.event_free);
            if index == 0 {
                checked(unsafe {
                    (self.api.stream_push)(
                        self.session.0,
                        samples.as_ptr(),
                        samples.len(),
                        48000,
                        1,
                        position,
                        &mut event.0,
                    )
                })?;
                if event.0.is_null() {
                    continue;
                }
            } else {
                checked(unsafe { (self.api.stream_next_event)(self.session.0, &mut event.0) })?;
                if event.0.is_null() {
                    return Ok(());
                }
            }
            let result = unsafe { (self.api.event_as_result)(event.0) };
            let rate = self.audio(result, false, buffer)?;
            if rate == 0 {
                continue;
            }
            if rate != 16000 || out.len() + buffer.len() * 3 > 48000 {
                return Err("Invalid streaming speech length.".into());
            }
            let start = out.len();
            out.resize(start + buffer.len() * 3, 0.);
            crate::host::linear(buffer, 16000, &mut out[start..], 48000);
        }
        Err("Too many streaming speech events.".into())
    }
}
