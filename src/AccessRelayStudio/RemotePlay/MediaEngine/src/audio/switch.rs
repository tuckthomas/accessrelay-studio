//! Warm a replacement model off the capture thread. A successful handoff
//! replaces only the model and its buffered audio. The device writer stays put.
use super::{
    dsp::{REFERENCE_MS, SAMPLES_MS},
    ffi::State,
};
use crate::{
    d3d12::{qpc_frequency, qpc_now},
    speech::conversion::Model,
};
use std::{
    sync::{
        Arc,
        mpsc::{self, SyncSender},
    },
    thread::{self, JoinHandle},
};

const CAPACITY: usize = REFERENCE_MS * SAMPLES_MS;
struct Warm {
    ticket: u64,
    opening: Option<JoinHandle<Result<Model, String>>>,
    model: Option<Model>,
    deadline: i64,
    ready: Vec<f32>,
}
impl Warm {
    fn poll(&mut self) -> Result<bool, String> {
        if self.opening.as_ref().is_some_and(|t| t.is_finished()) {
            let thread = self.opening.take().ok_or("Missing profile worker.")?;
            let model = thread
                .join()
                .map_err(|_| "The profile worker stopped during startup.")??;
            self.deadline = qpc_now() + 10 * qpc_frequency();
            self.model = Some(model);
        }
        let Some(model) = &mut self.model else {
            return Ok(false);
        };
        let buffer = &mut self.ready;
        model.read(|converted| {
            let n = converted.len().min(CAPACITY);
            let excess = (buffer.len() + n).saturating_sub(CAPACITY);
            if excess != 0 {
                buffer.drain(..excess);
            }
            buffer.extend_from_slice(&converted[converted.len() - n..]);
        })?;
        if buffer.len() >= (model.prime_ms() * SAMPLES_MS).clamp(1, CAPACITY) {
            return Ok(true);
        }
        if qpc_now() >= self.deadline {
            return Err("The new voice profile did not warm up in time.".into());
        }
        Ok(false)
    }
}

/// Retiring a model can block briefly on its isolated child process. The
/// cleanup thread is only created when the first switch is requested.
pub(super) struct Switches {
    state: Arc<State>,
    warm: Option<Warm>,
    retired: Option<SyncSender<Warm>>,
    cleanup: Option<JoinHandle<()>>,
    retiring: Arc<std::sync::atomic::AtomicUsize>,
}
impl Switches {
    pub fn new(state: &Arc<State>) -> Self {
        Self {
            state: state.clone(),
            warm: None,
            retired: None,
            cleanup: None,
            retiring: Default::default(),
        }
    }
    fn launch(&mut self, ticket: u64, config: serde_json::Value) -> Result<(), String> {
        if self.retiring.load(std::sync::atomic::Ordering::Acquire) >= 3 {
            return Err("Wait for the previous profile to close before trying again.".into());
        }
        if self.cleanup.is_none() {
            let retiring = self.retiring.clone();
            let (tx, rx) = mpsc::sync_channel::<Warm>(3);
            self.cleanup = Some(
                thread::Builder::new()
                    .name("ar-voice-retire".into())
                    .spawn(move || {
                        while let Ok(mut item) = rx.recv() {
                            if let Some(thread) = item.opening.take() {
                                let _ = thread.join();
                            }
                            drop(item);
                            retiring.fetch_sub(1, std::sync::atomic::Ordering::Release);
                        }
                    })
                    .map_err(|_| "Could not start profile cleanup.")?,
            );
            self.retired = Some(tx);
        }
        let state = self.state.clone();
        let opening = thread::Builder::new()
            .name("ar-voice-warm".into())
            .spawn(move || Model::open(config, || !state.warming(ticket)))
            .map_err(|_| "Could not start the new voice profile.")?;
        self.warm = Some(Warm {
            ticket,
            opening: Some(opening),
            model: None,
            deadline: 0,
            ready: Vec::with_capacity(CAPACITY),
        });
        Ok(())
    }
    fn retire(&mut self, reason: Option<String>) {
        if let Some(warm) = self.warm.take() {
            if let Some(reason) = reason {
                self.state.reject(warm.ticket, reason);
            }
            if let Some(tx) = &self.retired {
                self.retiring
                    .fetch_add(1, std::sync::atomic::Ordering::AcqRel);
                if let Err(e) = tx.try_send(warm) {
                    self.retiring
                        .fetch_sub(1, std::sync::atomic::Ordering::Release);
                    let mut old = match e {
                        mpsc::TrySendError::Full(v) | mpsc::TrySendError::Disconnected(v) => v,
                    };
                    if let Some(thread) = old.opening.take() {
                        let _ = thread.join();
                    }
                }
            }
        }
    }
    pub fn clear(&mut self) {
        if self.warm.as_ref().is_some_and(|w| w.model.is_some()) {
            self.retire(Some(
                "The audio route changed during voice profile warm-up. Try the profile again."
                    .into(),
            ));
        }
    }
    pub fn capture(&mut self, active_full: bool, input: &[f32], end: i64) {
        if let Some(w) = &mut self.warm
            && let Some(model) = &mut w.model
        {
            let result = if active_full {
                Err("The active model is too busy to load a second profile.".into())
            } else {
                model.push(input, end)
            };
            if let Err(e) = result {
                self.retire(Some(e));
            }
        }
    }
    pub fn poll(&mut self, active: &mut Option<Model>) -> Option<Vec<f32>> {
        if self
            .warm
            .as_ref()
            .is_some_and(|w| !self.state.warming(w.ticket))
        {
            self.retire(None);
        }
        if let Some((ticket, config)) = self.state.replacement() {
            self.retire(None);
            if let Err(error) = self.launch(ticket, config) {
                self.state.reject(ticket, error);
            }
        }
        let w = self.warm.as_mut()?;
        match w.poll() {
            Ok(false) => None,
            Err(error) => {
                self.retire(Some(error));
                None
            }
            Ok(true) => {
                let mut data = None;
                if self.state.commit(w.ticket) {
                    std::mem::swap(&mut w.model, active);
                    data = Some(std::mem::take(&mut w.ready));
                }
                self.retire(None);
                data
            }
        }
    }
}
impl Drop for Switches {
    fn drop(&mut self) {
        self.retire(Some(
            "Voice stopped while the new profile was loading.".into(),
        ));
        self.retired.take();
        if let Some(t) = self.cleanup.take() {
            let _ = t.join();
        }
    }
}
