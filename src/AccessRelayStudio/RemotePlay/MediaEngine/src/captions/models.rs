//! One ordered model consumer per caption run. Each resident child owns a
//! single in-flight request. A timeout or malformed response retires the pipe.
use super::{Chunk, Lane, Line, Run, SelfMode, lock, next_id, qpc_now, ticks};
use crate::speech::process::{Launch, Worker};
use std::{
    io::{Read, Write},
    sync::Arc,
    thread,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

const OPEN: Duration = Duration::from_secs(45);
const REQUEST: Duration = Duration::from_secs(10);
const IDLE: Duration = Duration::from_secs(300);
const MAX_TEXT: usize = 16 * 1024;

struct Resident<'a> {
    launch: &'a Launch,
    child: Option<Worker>,
    used: Instant,
}
impl<'a> Resident<'a> {
    fn new(launch: &'a Launch) -> Self {
        Self {
            launch,
            child: None,
            used: Instant::now(),
        }
    }
    fn unload(&mut self) {
        if self.used.elapsed() >= IDLE {
            self.child = None;
        }
    }
    fn open(&mut self, cancel: impl Fn() -> bool) -> Result<&mut Worker, String> {
        if self.child.is_none() {
            self.child = Some(Worker::open(self.launch, OPEN, cancel)?);
        }
        self.used = Instant::now();
        self.child
            .as_mut()
            .ok_or_else(|| "Caption worker unavailable.".into())
    }
    fn request<T: Send + 'static>(
        &mut self,
        run: &Run,
        c: &Chunk,
        split: Option<bool>,
        parse: fn(&mut dyn Read, &[i16]) -> Result<T, String>,
    ) -> Result<Option<T>, String> {
        // Loading an idle model can outlast a partial caption. Discard that
        // caption but keep the ready worker for the next queued phrase.
        let cancelled = || !run.current(c.epoch);
        let worker = self.open(cancelled)?;
        if stale(run, c) {
            return Ok(None);
        }
        let pcm = c.pcm.clone();
        let result = worker.request(REQUEST, cancelled, move |input, output| {
            send(input, &pcm, split).map_err(|_| "Cannot send caption request.")?;
            parse(output, &pcm)
        });
        self.used = Instant::now();
        if result.is_err() {
            self.child = None;
        }
        result.map(Some)
    }
}

fn send(input: &mut impl Write, pcm: &[i16], split: Option<bool>) -> std::io::Result<()> {
    if !(1..=192000).contains(&pcm.len()) {
        return Err(std::io::ErrorKind::InvalidData.into());
    }
    input.write_all(&(pcm.len() as u32).to_le_bytes())?;
    if let Some(split) = split {
        input.write_all(&[u8::from(split)])?;
    }
    // The engine and the worker are both Windows little endian. The lease
    // remains immutable through the write, including early cancellation.
    let bytes = unsafe {
        std::slice::from_raw_parts(pcm.as_ptr().cast::<u8>(), std::mem::size_of_val(pcm))
    };
    input.write_all(bytes)?;
    input.flush()
}

fn number(input: &mut dyn Read) -> Result<i32, String> {
    let mut bytes = [0u8; 4];
    input
        .read_exact(&mut bytes)
        .map_err(|_| "Incomplete caption response.")?;
    Ok(i32::from_le_bytes(bytes))
}

fn read_speech(input: &mut dyn Read, pcm: &[i16]) -> Result<String, String> {
    let len = number(input)? as usize;
    if len > MAX_TEXT {
        return Err("Invalid speech result.".into());
    }
    let mut data = vec![0; len];
    input
        .read_exact(&mut data)
        .map_err(|_| "Incomplete speech response.")?;
    Ok(clean(
        std::str::from_utf8(&data).map_err(|_| "Invalid speech encoding.")?,
        pcm,
    ))
}

fn clean(text: &str, pcm: &[i16]) -> String {
    if pcm.is_empty() || !text.chars().any(char::is_alphanumeric) {
        return String::new();
    }
    let rms = (pcm.iter().map(|&s| f64::from(s).powi(2)).sum::<f64>() / pcm.len() as f64).sqrt();
    let words = text.split_whitespace().collect::<Vec<_>>();
    let clean = words.join(" ");
    if rms < 20.0
        || rms < 130.0
            && matches!(
                clean.to_lowercase().trim_end_matches(['.', '!', '?']),
                "thank you" | "thanks for watching" | "uh" | "um" | "music" | "[music]"
            )
    {
        return String::new();
    }
    let tokens = words
        .iter()
        .map(|w| w.trim_matches(['.', '!', '?', ',']).to_lowercase())
        .collect::<Vec<_>>();
    // Keep short repeated callouts and cut a hallucinated four-cycle suffix.
    for n in 1..=8.min(words.len() / 4) {
        for i in 0..=words.len() - 4 * n {
            if tokens[i..i + 3 * n] == tokens[i + n..i + 4 * n] {
                return words[..i].join(" ");
            }
        }
    }
    clean
}

#[derive(Clone, Copy)]
struct Turn {
    first: usize,
    end: usize,
    speaker: i32,
}
struct Embedding {
    vector: Vec<f32>,
    turns: Vec<Turn>,
}

fn read_embedding(input: &mut dyn Read, pcm: &[i16]) -> Result<Embedding, String> {
    let dimension = number(input)? as usize;
    if dimension > 4096 {
        return Err("Invalid voiceprint dimension.".into());
    }
    let mut vector = Vec::with_capacity(dimension);
    for _ in 0..dimension {
        vector.push(f32::from_bits(number(input)? as u32));
    }
    let norm = vector.iter().map(|x| x * x).sum::<f32>();
    if dimension != 0 && !(0.99..=1.01).contains(&norm) {
        return Err("Invalid voiceprint.".into());
    }
    let count = number(input)? as usize;
    if count > 128 {
        return Err("Invalid speaker count.".into());
    }
    let mut turns = Vec::with_capacity(count);
    for _ in 0..count {
        let first = number(input)? as usize;
        let end = number(input)? as usize;
        let speaker = number(input)?;
        if first > pcm.len() / 16 || end > pcm.len() / 16 || speaker < 0 {
            return Err("Invalid speaker interval.".into());
        }
        if end > first {
            turns.push(Turn {
                first,
                end,
                speaker,
            });
        }
    }
    turns.sort_by_key(|turn| turn.first);
    Ok(Embedding { vector, turns })
}

fn sequential(turns: &[Turn]) -> bool {
    (2..=12).contains(&turns.len())
        && turns.iter().any(|t| t.speaker != turns[0].speaker)
        && turns.iter().all(|t| t.end >= t.first + 200)
        && turns
            .windows(2)
            .all(|pair| pair[0].end <= pair[1].first + 60)
}

fn stale(run: &Run, c: &Chunk) -> bool {
    if !run.current(c.epoch) {
        return true;
    }
    if qpc_now() - c.end <= ticks(if c.complete { 15_000 } else { 3_000 }) {
        return false;
    }
    run.dropped
        .fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    run.discard(c.id);
    true
}

struct Speech {
    text: String,
    ms: f64,
}
struct Pipeline<'a> {
    speech: Resident<'a>,
    speaker: Option<Resident<'a>>,
    partial: Option<(i64, i64, Speech)>,
}
impl Pipeline<'_> {
    fn process(&mut self, run: &Run, c: &Chunk, split: bool) -> Result<(), String> {
        if stale(run, c) {
            return Ok(());
        }
        let options = *lock(&run.options);
        if c.local && options.local == SelfMode::Suppress {
            run.discard(c.id);
            return Ok(());
        }
        let you = c.local && options.local == SelfMode::You;
        let mut names = run.names(c, options);
        if options.require_indicator && !you && names.is_empty() {
            // Allow a pending OCR vote through the configured lag. No sample
            // or frame thread waits for this attribution decision.
            let until = (c.end + ticks(options.lag as i64)).min(qpc_now() + ticks(500));
            while c.complete && qpc_now() < until && names.is_empty() && run.current(c.epoch) {
                thread::park_timeout(Duration::from_millis(20));
                names = run.names(c, options);
            }
            if names.is_empty() || !run.current(c.epoch) {
                if c.complete {
                    run.discard(c.id);
                }
                return Ok(());
            }
        }
        let mut vector = Vec::new();
        if c.complete
            && !you
            && options.recognition
            && c.voiced_ms >= 650
            && c.snr >= 8.0
            && let Some(speaker) = &mut self.speaker
        {
            match speaker.request(
                run,
                c,
                Some(split && names.len() > 1 && run.setup.vad.is_some()),
                read_embedding,
            ) {
                Err(_) if run.current(c.epoch) => run.status(
                    Lane::Speaker,
                    "Speaker recognition unavailable. Using on-screen names when present.",
                ),
                Err(_) | Ok(None) => return Ok(()),
                Ok(Some(embedding)) => {
                    run.status(Lane::Speaker, "");
                    if split && sequential(&embedding.turns) {
                        // Real overlap stays a single transcript entry. Only
                        // re-run short, sequential, non-overlapping intervals.
                        for (index, t) in embedding.turns.iter().enumerate() {
                            let sub = Chunk {
                                id: if index == 0 { c.id } else { next_id() },
                                epoch: c.epoch,
                                first: c.first + ticks(t.first as i64),
                                end: c.first + ticks(t.end as i64),
                                pcm: Arc::from(&c.pcm[16 * t.first..16 * t.end]),
                                finalized: c.finalized.clone(),
                                complete: true,
                                local: c.local,
                                voiced_ms: c.voiced_ms.min(t.end - t.first),
                                snr: c.snr,
                            };
                            self.process(run, &sub, false)?;
                        }
                        return Ok(());
                    }
                    vector = embedding.vector;
                }
            }
        }
        if stale(run, c) {
            return Ok(());
        }
        let cached = if c.complete && split {
            self.partial
                .take()
                .filter(|(id, end, _)| *id == c.id && *end == c.end)
        } else {
            None
        };
        let speech = if let Some((_, _, speech)) = cached {
            speech
        } else {
            let start = Instant::now();
            let Some(text) = self.speech.request(run, c, None, read_speech)? else {
                return Ok(());
            };
            Speech {
                text,
                ms: start.elapsed().as_secs_f64() * 1000.0,
            }
        };
        if stale(run, c) {
            return Ok(());
        }
        run.status(Lane::Speech, "");
        let line = Line {
            id: c.id,
            first: c.first,
            end: c.end,
            updated: qpc_now(),
            utc_ms: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap_or_default()
                .as_millis() as i64,
            text: speech.text.clone(),
            complete: c.complete,
            inference_ms: speech.ms,
        };
        if !c.complete {
            self.partial = Some((c.id, c.end, speech));
        }
        run.accept(c, line, &vector);
        Ok(())
    }
}

pub(super) fn worker(run: &Run) {
    let mut pipeline = Pipeline {
        speech: Resident::new(&run.setup.speech),
        speaker: run.setup.speaker.as_ref().map(Resident::new),
        partial: None,
    };
    if pipeline.speech.open(|| run.stopped()).is_err() && !run.stopped() {
        run.status(Lane::Speech, "Speech model unavailable. Waiting to retry.");
    }
    if run.setup.options.recognition
        && pipeline
            .speaker
            .as_mut()
            .is_none_or(|s| s.open(|| run.stopped()).is_err())
        && !run.stopped()
    {
        run.status(
            Lane::Speaker,
            "Using on-screen names without voice matching.",
        );
    }
    while !run.stopped() {
        let next = run.next();
        pipeline.speech.unload();
        if let Some(speaker) = &mut pipeline.speaker {
            speaker.unload();
        }
        let Some(chunk) = next else {
            continue;
        };
        if pipeline.process(run, &chunk, true).is_err() && run.current(chunk.epoch) {
            if chunk.complete {
                run.discard(chunk.id);
            }
            run.status(Lane::Speech,"Transcription failed. Check the speech model and language. Retrying on the next phrase.");
        }
    }
}

#[cfg(test)]
mod recovery;

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bounded_framing_and_phrase_guards() {
        assert_eq!(clean("thanks for watching", &[23, 25]), "");
        assert_eq!(clean("cut", &[0, 0]), "");
        assert_eq!(
            clean(
                "switch left switch left switch left switch left",
                &[234, 256]
            ),
            ""
        );
        assert_eq!(clean("go go go", &[234, 256]), "go go go");
        let mut message = Vec::new();
        send(&mut message, &[1, -1], Some(true)).unwrap();
        assert_eq!(message, [2, 0, 0, 0, 1, 1, 0, 255, 255]);
        assert!(read_speech(&mut &(-1i32).to_le_bytes()[..], &[]).is_err());
        assert!(read_speech(&mut &16_385i32.to_le_bytes()[..], &[]).is_err());
        assert!(read_embedding(&mut &4097i32.to_le_bytes()[..], &[]).is_err());
        let mut invalid = 1i32.to_le_bytes().to_vec();
        invalid.extend_from_slice(&f32::NAN.to_le_bytes());
        assert!(read_embedding(&mut invalid.as_slice(), &[]).is_err());
    }
    #[test]
    fn only_adjacent_distinct_turns_can_split() {
        let a = Turn {
            first: 0,
            end: 900,
            speaker: 0,
        };
        let b = Turn {
            first: 850,
            end: 1700,
            speaker: 1,
        };
        assert!(sequential(&[a, b]));
        assert!(!sequential(&[a, Turn { first: 820, ..b }]));
        assert!(!sequential(&[a, Turn { speaker: 0, ..b }]));
        assert!(!sequential(&[a, Turn { end: 900, ..b }]));
    }
}
