//! Optional Sherpa ONNX offline speech pack. Layouts follow the pinned
//! v2.0.4 c-api.h. No model or library paths are accepted from the pipe.
use super::{
    english::{Dictionary, normalize},
    has_packet,
};
use crate::{platform::Library, wire};
use std::{
    ffi::{CStr, CString, c_char, c_void},
    io,
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering::*},
        mpsc,
    },
    thread,
};
type Text = *const c_char;
type Ptr = *const c_void;
type Callback = unsafe extern "C" fn(*const f32, i32, f32, *mut c_void) -> i32;
type Generate =
    unsafe extern "C" fn(Ptr, Text, *const Generation, Callback, *mut c_void) -> *const Audio;
const INVALID: &str = "The English voice pack requires its original 2.0.4 runtime.";
const MAX: usize = 24000 * 30;

#[repr(C)]
#[derive(Default)]
struct Vits {
    paths: [Text; 4],
    noise: f32,
    noise_w: f32,
    length: f32,
    dictionary: Text,
}
#[repr(C)]
#[derive(Default)]
struct Matcha {
    paths: [Text; 5],
    noise: f32,
    length: f32,
    dictionary: Text,
}
#[repr(C)]
#[derive(Default)]
struct Kokoro {
    paths: [Text; 4],
    length: f32,
    dictionary: Text,
    lexicon: Text,
    language: Text,
}
#[repr(C)]
#[derive(Default)]
struct Kitten {
    model: Text,
    voices: Text,
    tokens: Text,
    data: Text,
    length: f32,
    lexicon: Text,
}
#[repr(C)]
#[derive(Default)]
struct Zipvoice {
    paths: [Text; 6],
    scales: [f32; 4],
}
#[repr(C)]
#[derive(Default)]
struct Pocket {
    flow: Text,
    main: Text,
    encoder: Text,
    decoder: Text,
    conditioner: Text,
    vocab: Text,
    scores: Text,
    cache: i32,
}
#[repr(C)]
#[derive(Default)]
struct Models {
    vits: Vits,
    threads: i32,
    debug: i32,
    provider: Text,
    matcha: Matcha,
    kokoro: Kokoro,
    kitten: Kitten,
    zipvoice: Zipvoice,
    pocket: Pocket,
    supertonic: [Text; 7],
}
#[repr(C)]
#[derive(Default)]
struct Config {
    model: Models,
    rules: Text,
    sentences: i32,
    fars: Text,
    silence: f32,
}
#[repr(C)]
#[derive(Default)]
struct Generation {
    silence: f32,
    speed: f32,
    speaker: i32,
    reference: *const f32,
    count: i32,
    rate: i32,
    text: Text,
    steps: i32,
    extra: Text,
    phones: *const i32,
    lengths: *const i32,
    phrases: i32,
    tokens: *const Text,
    token_lengths: *const i32,
    sentences: i32,
}
#[repr(C)]
struct Audio {
    data: *const f32,
    count: i32,
    rate: i32,
}
struct Model {
    handle: Ptr,
    generate: Generate,
    free: unsafe extern "C" fn(*const Audio),
    destroy: unsafe extern "C" fn(Ptr),
    dictionary: Option<Dictionary>,
    reference: Vec<f32>,
    rate: i32,
    speaker: i32,
    _library: Library,
}
impl Drop for Model {
    fn drop(&mut self) {
        unsafe {
            (self.destroy)(self.handle);
        }
    }
}
impl Model {
    fn open(rate: i32, count: i32, reference: Vec<f32>) -> Result<Self, String> {
        let app = std::env::current_exe().map_err(|_| INVALID)?;
        let folder = app.parent().ok_or(INVALID)?.join("Narration");
        if std::env::current_dir().map_err(|_| INVALID)? != folder {
            return Err(INVALID.into());
        }
        let library = Library::bundled(&folder.join("sherpa-onnx-c-api.dll")).ok_or(INVALID)?;
        let version: unsafe extern "C" fn() -> Text =
            unsafe { library.proc(c"SherpaOnnxGetVersionStr") }.ok_or(INVALID)?;
        let value = unsafe { version() };
        if value.is_null()
            || !matches!(
                unsafe { CStr::from_ptr(value) }.to_bytes(),
                b"2.0.4" | b"v2.0.4"
            )
        {
            return Err(INVALID.into());
        }
        let create: unsafe extern "C" fn(*const Config) -> Ptr =
            unsafe { library.proc(c"SherpaOnnxCreateOfflineTts") }.ok_or(INVALID)?;
        let sample_rate: unsafe extern "C" fn(Ptr) -> i32 =
            unsafe { library.proc(c"SherpaOnnxOfflineTtsSampleRate") }.ok_or(INVALID)?;
        let destroy = unsafe { library.proc(c"SherpaOnnxDestroyOfflineTts") }.ok_or(INVALID)?;
        let generate =
            unsafe { library.proc(c"SherpaOnnxOfflineTtsGenerateWithConfig") }.ok_or(INVALID)?;
        let free =
            unsafe { library.proc(c"SherpaOnnxDestroyOfflineTtsGeneratedAudio") }.ok_or(INVALID)?;
        let mut config = Config {
            sentences: 1,
            silence: 0.2,
            ..Default::default()
        };
        config.model.provider = c"cpu".as_ptr();
        config.model.threads = 2;
        let dictionary = if rate == 0 {
            config.model.kitten = Kitten {
                model: c"English/model.fp32.onnx".as_ptr(),
                voices: c"English/voices.bin".as_ptr(),
                tokens: c"English/tokens.txt".as_ptr(),
                length: 1.,
                ..Default::default()
            };
            Some(Dictionary::open()?)
        } else {
            config.model.pocket = Pocket {
                flow: c"Profiles/lm_flow.int8.onnx".as_ptr(),
                main: c"Profiles/lm_main.int8.onnx".as_ptr(),
                encoder: c"Profiles/encoder.onnx".as_ptr(),
                decoder: c"Profiles/decoder.int8.onnx".as_ptr(),
                conditioner: c"Profiles/text_conditioner.onnx".as_ptr(),
                vocab: c"Profiles/vocab.json".as_ptr(),
                scores: c"Profiles/token_scores.json".as_ptr(),
                cache: 1,
            };
            None
        };
        let handle = unsafe { create(&config) };
        if handle.is_null() {
            return Err(INVALID.into());
        }
        let model = Self {
            handle,
            generate,
            free,
            destroy,
            dictionary,
            reference,
            rate,
            speaker: if rate == 0 { count } else { 0 },
            _library: library,
        };
        if unsafe { sample_rate(handle) } != 24000 {
            return Err(INVALID.into());
        }
        Ok(model)
    }
    fn say(&self, text: &str, version: u64, current: &AtomicU64) -> Result<(), String> {
        if version != current.load(Acquire) {
            return Ok(());
        }
        let text = normalize(text);
        if text.is_empty() {
            return Err("No words to pronounce.".into());
        }
        let mut cfg = Generation {
            silence: 0.2,
            speed: 1.,
            speaker: self.speaker,
            ..Default::default()
        };
        let phones;
        let length;
        if let Some(dictionary) = &self.dictionary {
            phones = dictionary.encode(&text)?;
            length = phones.len() as i32;
            cfg.speed = 1.05;
            cfg.phones = phones.as_ptr();
            cfg.lengths = &length;
            cfg.phrases = 1;
        } else {
            cfg.reference = self.reference.as_ptr();
            cfg.count = self.reference.len() as i32;
            cfg.rate = self.rate;
            cfg.steps = 4;
            cfg.extra = cr#"{"seed":"17","temperature":"0.65","max_frames":"300"}"#.as_ptr();
        }
        let text = CString::new(text).map_err(|_| INVALID)?;
        let sink = Sink {
            version,
            current,
            written: Mutex::new(0),
        };
        // The callback is synchronous. Its backing text, phones and reference
        // stay alive until GenerateWithConfig has returned and the result drops.
        let result = unsafe {
            (self.generate)(
                self.handle,
                text.as_ptr(),
                &cfg,
                emit,
                std::ptr::from_ref(&sink).cast_mut().cast(),
            )
        };
        if result.is_null() {
            if version != current.load(Acquire) {
                return Ok(());
            }
            return Err("Narration failed.".into());
        }
        let audio = unsafe { &*result };
        let count = *sink.written.lock().map_err(|_| INVALID)?;
        let ok = if count == 0 && version == current.load(Acquire) && audio.rate == 24000 {
            (unsafe {
                emit(
                    audio.data,
                    audio.count,
                    1.,
                    std::ptr::from_ref(&sink).cast_mut().cast(),
                )
            }) != 0
        } else {
            count <= MAX
        };
        unsafe { (self.free)(result) };
        if !ok && version == current.load(Acquire) {
            return Err("Narration output unavailable.".into());
        }
        Ok(())
    }
}
struct Sink<'a> {
    version: u64,
    current: &'a AtomicU64,
    written: Mutex<usize>,
}
unsafe extern "C" fn emit(samples: *const f32, n: i32, _progress: f32, arg: *mut c_void) -> i32 {
    if arg.is_null() {
        return 0;
    }
    std::panic::catch_unwind(|| {
        let sink = unsafe { &*arg.cast::<Sink<'_>>() };
        if sink.version != sink.current.load(Acquire) {
            return 0;
        }
        if n == 0 {
            return 1;
        }
        let Ok(mut written) = sink.written.lock() else {
            return 0;
        };
        if samples.is_null() || n < 0 || n as usize > MAX.saturating_sub(*written) {
            *written = MAX + 1;
            return 0;
        }
        let source = unsafe { std::slice::from_raw_parts(samples, n as usize) };
        let mut buffer = [0i16; 2400];
        let mut output = io::stdout().lock();
        for block in source.chunks(buffer.len()) {
            if sink.version != sink.current.load(Acquire) {
                return 0;
            }
            for (&x, y) in block.iter().zip(&mut buffer) {
                *y = (x.clamp(-1., 1.) * 32767.) as i16;
            }
            if wire::number(&mut output, block.len() as i32).is_err()
                || wire::write_i16(&mut output, &buffer[..block.len()]).is_err()
                || wire::flush(&mut output).is_err()
            {
                *written = MAX + 1;
                return 0;
            }
            *written += block.len();
        }
        1
    })
    .unwrap_or(0)
}

pub(super) fn run() -> Result<(), String> {
    let mut input = io::stdin().lock();
    let rate = wire::integer(&mut input)?;
    let count = wire::integer(&mut input)?;
    let mut reference = Vec::new();
    if rate == 0 {
        if !matches!(count, 0 | 3) {
            return Err(INVALID.into());
        }
    } else {
        if !(8000..=48000).contains(&rate) || !(rate..=rate * 10).contains(&count) {
            return Err(INVALID.into());
        }
        let mut pcm = vec![0; count as usize];
        wire::read_i16(&mut input, &mut pcm)?;
        reference.extend(pcm.into_iter().map(|x| x as f32 / 32768.));
    }
    drop(input);
    let model = Model::open(rate, count, reference)?;
    let current = Arc::new(AtomicU64::new(0));
    let monitor = current.clone();
    let (send, recv) = mpsc::sync_channel::<(u64, String)>(1);
    let _reader = thread::Builder::new()
        .name("ar-narration-interrupt".into())
        .spawn(move || {
            let mut input = io::stdin().lock();
            while let Ok(true) = has_packet(&mut input) {
                let Ok(text) = wire::string(&mut input, 1024) else {
                    break;
                };
                let version = monitor.fetch_add(1, AcqRel) + 1;
                if !text.is_empty() && send.try_send((version, text)).is_err() {
                    break;
                }
            }
            monitor.fetch_add(1, AcqRel);
        })
        .map_err(|_| INVALID)?;
    let mut output = io::stdout();
    wire::number(&mut output, 24000)?;
    wire::flush(&mut output)?;
    while let Ok((version, text)) = recv.recv() {
        let result = model.say(&text, version, &current);
        wire::number(&mut output, if result.is_ok() { 0 } else { -1 })?;
        wire::flush(&mut output)?;
    }
    Ok(())
}

#[cfg(all(test, target_pointer_width = "64"))]
mod checks {
    use super::*;
    #[test]
    fn installed_sherpa_204_layout() {
        assert_eq!(size_of::<Models>(), 424);
        assert_eq!(std::mem::offset_of!(Models, kitten), 192);
        assert_eq!(std::mem::offset_of!(Models, pocket), 304);
        assert_eq!(size_of::<Config>(), 456);
        assert_eq!(std::mem::offset_of!(Generation, phones), 56);
        assert_eq!(size_of::<Generation>(), 104);
    }
}
