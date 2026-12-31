//! Restricted desktop SAPI grammar. No default microphone, dictation grammar,
//! network recognizer, markup, file URL or default loudspeaker is used here.
use super::has_packet;
use crate::{
    platform::{Apartment, wide},
    wire,
};
use std::{
    io,
    ptr::{null, null_mut},
    time::{Duration, Instant},
};
use windows::{
    Win32::{
        Foundation::HGLOBAL,
        Media::{Audio::WAVEFORMATEX, Speech::*},
        System::Com::{
            CLSCTX_INPROC_SERVER, CoCreateInstance, CoTaskMemFree, IStream, STREAM_SEEK_END,
            STREAM_SEEK_SET, StructuredStorage::CreateStreamOnHGlobal,
        },
    },
    core::{GUID, IUnknown, Interface, PCWSTR, PWSTR, w},
};
const FORMAT: GUID = GUID::from_u128(0xc31adbae_527f_4ff5_a230_f62bb61ff70c);
const ERROR: &str = "Windows speech service unavailable.";
fn com<T>(result: windows::core::Result<T>) -> Result<T, String> {
    result.map_err(|_| ERROR.into())
}
fn memory(rate: u32) -> Result<(IStream, ISpStream), String> {
    let format = WAVEFORMATEX {
        wFormatTag: 1,
        nChannels: 1,
        nSamplesPerSec: rate,
        nAvgBytesPerSec: rate * 2,
        nBlockAlign: 2,
        wBitsPerSample: 16,
        cbSize: 0,
    };
    unsafe {
        let base = com(CreateStreamOnHGlobal(HGLOBAL::default(), true))?;
        let stream: ISpStream = com(CoCreateInstance(&SpStream, None, CLSCTX_INPROC_SERVER))?;
        com(stream.SetBaseStream(&base, &FORMAT, &format))?;
        Ok((base, stream))
    }
}
fn owned_string(value: PWSTR) -> Result<String, String> {
    if value.is_null() {
        return Err(ERROR.into());
    }
    unsafe {
        let text = value.to_string().map_err(|_| ERROR.into());
        CoTaskMemFree(Some(value.0.cast()));
        text
    }
}
fn token(id: &str, voice: bool) -> Result<ISpObjectToken, String> {
    unsafe {
        let category: ISpObjectTokenCategory = com(CoCreateInstance(
            &SpObjectTokenCategory,
            None,
            CLSCTX_INPROC_SERVER,
        ))?;
        com(category.SetId(
            if voice {
                SPCAT_VOICES
            } else {
                SPCAT_RECOGNIZERS
            },
            false,
        ))?;
        let all = com(category.EnumTokens(PCWSTR::null(), PCWSTR::null()))?;
        let mut count = 0;
        com(all.GetCount(&mut count))?;
        for i in 0..count.min(1024) {
            let Ok(token) = all.Item(i) else {
                continue;
            };
            let found = if voice {
                token
                    .OpenKey(w!("Attributes"))
                    .and_then(|key| key.GetStringValue(w!("Name")))
            } else {
                token.GetId()
            };
            let Some(name) = found.ok().and_then(|s| owned_string(s).ok()) else {
                continue;
            };
            if id == name
                || !voice
                    && name
                        .rsplit('\\')
                        .next()
                        .is_some_and(|key| key.eq_ignore_ascii_case(id))
            {
                return Ok(token);
            }
        }
    }
    Err("Choose an installed Windows speech engine.".into())
}
struct Recognizer {
    _grammar: ISpRecoGrammar,
    context: ISpRecoContext,
    recognizer: ISpRecognizer,
    phrases: Vec<String>,
}
impl Recognizer {
    fn open(id: &str, language: u16, phrases: Vec<String>) -> Result<Self, String> {
        unsafe {
            let recognizer: ISpRecognizer = com(CoCreateInstance(
                &SpInprocRecognizer,
                None,
                CLSCTX_INPROC_SERVER,
            ))?;
            let token = token(id, false)?;
            com(recognizer.SetRecognizer(&token))?;
            com(recognizer.SetRecoState(SPRST_INACTIVE_WITH_PURGE))?;
            let (_, stream) = memory(16000)?;
            com(recognizer.SetInput(&stream, false))?;
            let context = com(recognizer.CreateRecoContext())?;
            com(context.SetMaxAlternates(1))?;
            com(context.SetNotifyWin32Event())?;
            // SPFEI requires both reserved guard bits.
            let mask = (1u64 << SPEI_RESERVED1.0)
                | (1u64 << SPEI_RESERVED2.0)
                | (1u64 << SPEI_RECOGNITION.0)
                | (1u64 << SPEI_END_SR_STREAM.0);
            com(context.SetInterest(mask, mask))?;
            let grammar = com(context.CreateGrammar(1))?;
            com(grammar.ResetGrammar(language))?;
            let mut state = SPSTATEHANDLE(null_mut());
            let attrs = (SPRAF_TopLevel.0 | SPRAF_Dynamic.0) as u32;
            com(grammar.GetRule(w!("command"), 1, attrs, true, &mut state))?;
            for phrase in &phrases {
                let literal = wide(phrase);
                com(grammar.AddWordTransition(
                    state,
                    SPSTATEHANDLE(null_mut()),
                    PCWSTR(literal.as_ptr()),
                    w!(" "),
                    SPWT_LEXICAL_NO_SPECIAL_CHARS,
                    1.,
                    null(),
                ))?;
            }
            com(grammar.Commit(0))?;
            com(grammar.SetRuleState(w!("command"), null_mut(), SPRS_ACTIVE))?;
            com(recognizer.SetRecoState(SPRST_INACTIVE_WITH_PURGE))?;
            Ok(Self {
                _grammar: grammar,
                context,
                recognizer,
                phrases,
            })
        }
    }
    fn result(&self, result: &ISpRecoResult) -> Result<Option<(usize, f32)>, String> {
        unsafe {
            let phrase = com(result.GetPhrase())?;
            if phrase.is_null() {
                return Ok(None);
            }
            let confidence = (*phrase).Base.Rule.SREngineConfidence;
            let known = (*phrase).Base.ullGrammarID == 1 && (*phrase).Base.Rule.ulId == 1;
            CoTaskMemFree(Some(phrase.cast()));
            if !known || !(0.5..=1.).contains(&confidence) {
                return Ok(None);
            }
            let mut value = PWSTR::null();
            com(result.GetText(0, u32::MAX, false, &mut value, None))?;
            let text = owned_string(value)?.to_lowercase();
            Ok(self
                .phrases
                .iter()
                .position(|p| p.to_lowercase() == text)
                .map(|index| (index, confidence)))
        }
    }
    fn events(&self, accept: bool, best: &mut Option<(usize, f32)>) -> Result<bool, String> {
        unsafe {
            let mut finished = false;
            for _ in 0..128 {
                let mut event = SPEVENT::default();
                let mut count = 0;
                com(self.context.GetEvents(1, &mut event, &mut count))?;
                if count == 0 {
                    return Ok(finished);
                }
                let kind = event._bitfield & 0xffff;
                let param = ((event._bitfield as u32) >> 16) as i32;
                let raw = event.lParam.0 as *mut std::ffi::c_void;
                if kind == SPEI_END_SR_STREAM.0 {
                    finished = true;
                }
                if raw.is_null() {
                    continue;
                }
                // GetEvents transfers the event's owned COM reference or task allocation.
                if param == SPET_LPARAM_IS_OBJECT.0 || param == SPET_LPARAM_IS_TOKEN.0 {
                    let object = IUnknown::from_raw(raw);
                    if accept && !finished && kind == SPEI_RECOGNITION.0 && best.is_none() {
                        let result: ISpRecoResult = com(object.cast())?;
                        *best = self.result(&result)?;
                    }
                } else if param == SPET_LPARAM_IS_STRING.0 || param == SPET_LPARAM_IS_POINTER.0 {
                    CoTaskMemFree(Some(raw.cast()));
                }
            }
        }
        Err("Windows speech returned too many events.".into())
    }
    fn read(&self, pcm: &[i16]) -> Result<Option<(usize, f32)>, String> {
        let (base, stream) = memory(16000)?;
        let mut best = None;
        unsafe {
            let bytes = std::mem::size_of_val(pcm) as u32;
            let mut written = 0;
            com(base
                .Write(pcm.as_ptr().cast(), bytes, Some(&mut written))
                .ok())?;
            if written != bytes {
                return Err(ERROR.into());
            }
            com(base.Seek(0, STREAM_SEEK_SET, None))?;
            self.events(false, &mut best)?;
            com(self.recognizer.SetInput(&stream, false))?;
            com(self.recognizer.SetRecoState(SPRST_ACTIVE))?;
            let start = Instant::now();
            while !self.events(true, &mut best)? {
                if start.elapsed() >= Duration::from_secs(2) {
                    return Err("Windows recognition timed out.".into());
                }
                com(self.context.WaitForNotifyEvent(50))?;
            }
            com(self.recognizer.SetRecoState(SPRST_INACTIVE_WITH_PURGE))?;
        }
        Ok(best)
    }
}

pub(super) fn recognize() -> Result<(), String> {
    let _mta = Apartment::mta().ok_or(ERROR)?;
    let mut input = io::stdin().lock();
    let mut output = io::stdout().lock();
    let recognizer = wire::string(&mut input, 4096)?;
    let language = u16::try_from(wire::integer(&mut input)?).map_err(|_| ERROR)?;
    let count = wire::length(&mut input, 24)?;
    if count == 0 {
        return Err("No phrases configured.".into());
    }
    let mut phrases = Vec::with_capacity(count);
    for _ in 0..count {
        let phrase = wire::string(&mut input, 320)?;
        if phrase.trim().is_empty() || phrase.chars().any(char::is_control) {
            return Err("Invalid phrase.".into());
        }
        phrases.push(phrase);
    }
    let session = Recognizer::open(&recognizer, language, phrases)?;
    wire::number(&mut output, 1)?;
    wire::flush(&mut output)?;
    let mut pcm = vec![0i16; 320 * 75];
    while has_packet(&mut input)? {
        let count = wire::length(&mut input, pcm.len())?;
        if count < 960 || count % 320 != 0 {
            return Err("Invalid voice command packet.".into());
        }
        wire::read_i16(&mut input, &mut pcm[..count])?;
        let result = session.read(&pcm[..count])?;
        wire::number(&mut output, result.map_or(-1, |(index, _)| index as i32))?;
        wire::write(&mut output, &result.map_or(0., |(_, v)| v).to_le_bytes())?;
        wire::flush(&mut output)?;
    }
    Ok(())
}
pub(super) fn speak() -> Result<(), String> {
    let _mta = Apartment::mta().ok_or(ERROR)?;
    let mut input = io::stdin().lock();
    let mut output = io::BufWriter::new(io::stdout().lock());
    let id = wire::string(&mut input, 4096)?;
    let rate = wire::integer(&mut input)?;
    if !(-10..=10).contains(&rate) {
        return Err(ERROR.into());
    }
    let voice: ISpVoice = unsafe { com(CoCreateInstance(&SpVoice, None, CLSCTX_INPROC_SERVER))? };
    if let Some(name) = id.strip_prefix("windows:") {
        let selected = token(name, true)?;
        unsafe {
            com(voice.SetVoice(&selected))?;
        }
    } else if id != "windows" {
        return Err(ERROR.into());
    }
    unsafe {
        com(voice.SetRate(rate))?;
    }
    wire::number(&mut output, 24000)?;
    wire::flush(&mut output)?;
    while has_packet(&mut input)? {
        let text = wire::string(&mut input, 1024)?;
        if text.is_empty() {
            break;
        }
        let text = wide(text);
        let (base, stream) = memory(24000)?;
        let mut bytes = 0;
        unsafe {
            com(voice.SetOutput(&stream, false))?;
            com(voice.Speak(PCWSTR(text.as_ptr()), SPF_IS_NOT_XML.0 as u32, None))?;
            com(base.Seek(0, STREAM_SEEK_END, Some(&mut bytes)))?;
            com(base.Seek(0, STREAM_SEEK_SET, None))?;
        }
        if bytes == 0 || bytes > 30 * 48000 || bytes % 2 != 0 {
            return Err("Invalid Windows narration length.".into());
        }
        let mut pcm = vec![0i16; bytes as usize / 2];
        let mut count = 0;
        unsafe {
            com(base
                .Read(pcm.as_mut_ptr().cast(), bytes as u32, Some(&mut count))
                .ok())?;
        }
        if u64::from(count) != bytes {
            return Err(ERROR.into());
        }
        wire::number(&mut output, pcm.len() as i32)?;
        wire::write_i16(&mut output, &pcm)?;
        wire::number(&mut output, 0)?;
        wire::flush(&mut output)?;
    }
    Ok(())
}
