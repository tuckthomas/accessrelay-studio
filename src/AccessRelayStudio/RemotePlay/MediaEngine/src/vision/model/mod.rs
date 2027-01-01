//! The host verifies model identities and keeps each file read-locked while
//! staging. JSON is configuration only. All live tensors stay in this module.
pub(crate) mod cuda;
mod fallback;
pub(crate) mod gpu;
pub(crate) mod image;
mod objects;
pub(crate) mod ocr;
pub(crate) mod ort;
mod pose;
mod temporal;
pub(crate) mod workers;
use crate::{
    engine::{Error, invalid, state},
    live_v3::Region,
};
pub(crate) use ort::Stop;
#[cfg(test)]
pub(crate) use pose::Hand;
use serde::Deserialize;
use std::{path::PathBuf, sync::Arc};
pub(crate) use temporal::Temporal;
pub(crate) use workers::{Analysis, Display};
type Result<T> = std::result::Result<T, Error>;

fn region([left, top, width, height]: [f64; 4]) -> Result<Region> {
    let crop = Region {
        left,
        top,
        width,
        height,
    };
    if !crop.valid() {
        return Err(invalid("model region"));
    }
    Ok(crop)
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Setup {
    path: PathBuf,
    cuda: bool,
    kind: String,
    size: Option<usize>,
    #[serde(default)]
    budget_ms: u32,
    #[serde(default)]
    backups: Vec<fallback::Asset>,
    temporal: Option<temporal::Contract>,
    objects: Option<objects::Contract>,
}
#[derive(Default)]
pub(crate) struct Models {
    runtime: Option<Arc<ort::Runtime>>,
    pub temporal: Option<Temporal>,
    primary: Option<pose::Pose>,
    movement: Option<pose::Pose>,
    hands: Option<pose::Hands>,
    objects: Option<objects::Objects>,
    detector: Option<ort::Runner>,
    ocr: Option<ocr::Ocr>,
    hud_detector: Option<ort::Runner>,
    hud: Option<ocr::Ocr>,
    pub policies: workers::motion::Policies,
    cuda: [bool; 2],
    release_cuda: bool,
    objects_cuda: bool,
    ocr_cuda: bool,
}
impl Models {
    pub fn stage(&mut self, bytes: &[u8]) -> Result<()> {
        let s: Setup = serde_json::from_slice(bytes).map_err(|_| invalid("model configuration"))?;
        self.open(s)
    }
    pub fn additional(bytes: &[u8]) -> Result<Self> {
        let s: Setup =
            serde_json::from_slice(bytes).map_err(|_| invalid("analysis configuration"))?;
        if !matches!(s.kind.as_str(), "pose" | "hand" | "objects") {
            return Err(invalid("The model requires a new session"));
        }
        let mut next = Self::default();
        next.open(s)?;
        Ok(next)
    }
    fn open(&mut self, s: Setup) -> Result<()> {
        if self.runtime.is_none() {
            self.runtime = Some(ort::Runtime::load()?);
        }
        let mut backups = fallback::lock(s.backups, &s.kind, s.cuda)?;
        let open = || {
            ort::Runner::open(
                self.runtime.as_ref().unwrap(),
                &s.path,
                s.cuda,
                s.kind == "temporal",
            )
        };
        match s.kind.as_str() {
            "temporal" if self.temporal.is_none() => {
                self.temporal = Some(Temporal::new(
                    open()?,
                    s.temporal.ok_or_else(|| invalid("temporal contract"))?,
                )?);
            }
            "pose" if self.primary.is_none() => {
                let mut model = pose::Pose::new(open()?, s.size.unwrap_or(0))?;
                model.backups = backups;
                model.pace.interval = s.budget_ms;
                self.primary = Some(model);
                self.cuda[0] = s.cuda;
            }
            "movement" if self.movement.is_none() => {
                let mut model = pose::Pose::new(open()?, s.size.unwrap_or(0))?;
                model.backups = backups;
                model.pace.interval = s.budget_ms;
                self.movement = Some(model);
                self.cuda[1] = s.cuda;
            }
            "hand" if self.hands.is_none() => {
                self.hands = Some(pose::Hands::new(open()?)?);
            }
            "objects" if self.objects.is_none() => {
                let mut detector = objects::Objects::new(
                    open()?,
                    s.objects.ok_or_else(|| invalid("detector contract"))?,
                )?;
                detector.cpu_backup = backups.pop_front();
                self.objects = Some(detector);
            }
            "hudDetector" if self.hud_detector.is_none() && self.hud.is_none() => {
                self.hud_detector = Some(open()?);
            }
            "hudRecognizer" if self.hud.is_none() => {
                let recognizer = open()?;
                self.hud = Some(ocr::Ocr::new(
                    self.hud_detector
                        .take()
                        .ok_or_else(|| invalid("HUD detector"))?,
                    recognizer,
                )?);
            }
            "detector" if self.detector.is_none() && self.ocr.is_none() => {
                self.detector = Some(open()?);
            }
            "recognizer" if self.ocr.is_none() => {
                let recognizer = open()?;
                self.ocr = Some(ocr::Ocr::new(
                    self.detector
                        .take()
                        .ok_or_else(|| invalid("text detector"))?,
                    recognizer,
                )?);
            }
            _ => return Err(invalid("duplicate or unsupported model role")),
        }
        match s.kind.as_str() {
            "temporal" => self.release_cuda = s.cuda,
            "objects" => self.objects_cuda = s.cuda,
            "recognizer" => self.ocr_cuda = s.cuda,
            _ => {}
        }
        Ok(())
    }
    pub fn gpu(&self) -> bool {
        self.temporal.as_ref().is_some_and(|t| t.device())
    }
    pub fn has_ocr(&self) -> bool {
        self.ocr.is_some()
    }
    pub fn auxiliary_pixels(&self) -> bool {
        self.primary.is_some() || self.objects.is_some() || self.ocr.is_some()
    }
    pub fn validate(&self, tracking: bool, deferred: bool) -> Result<()> {
        if self.detector.is_some()
            || self.hud_detector.is_some()
            || deferred && (tracking || self.primary.is_some() || self.policies.drives())
            || !self.policies.empty() && (tracking || self.primary.is_none() && !deferred)
            || self.policies.pilot() != self.hud.is_some()
            || self.primary.is_none()
                && (self.hands.is_some() || self.movement.is_some() || self.objects.is_some())
            || tracking && (self.movement.is_some() || self.gpu())
            || self.gpu() && !self.release_cuda
        {
            return Err(state("Incomplete model set or incompatible tracking mode"));
        }
        Ok(())
    }
    // Backend selection and worker presence are explicit in every diagnostic snapshot.
    pub fn modes(&self) -> u32 {
        let flags = [
            self.temporal.is_some(),
            self.primary.is_some(),
            self.movement.is_some(),
            self.objects.is_some(),
            self.ocr.is_some(),
            self.hands.is_some(),
            self.cuda[0],
            self.cuda[1],
            self.release_cuda,
            self.objects_cuda,
            self.ocr_cuda,
            self.gpu(),
            !self.policies.empty(),
            self.policies.pilot(),
            self.policies.signal(),
        ];
        flags
            .into_iter()
            .enumerate()
            .fold(0, |v, (i, enabled)| v | (u32::from(enabled) << (i + 2)))
    }
    pub fn stops(&self) -> Vec<Arc<Stop>> {
        let mut all = Vec::with_capacity(7);
        if let Some(t) = &self.temporal {
            all.push(t.stop());
        }
        for p in [&self.primary, &self.movement].into_iter().flatten() {
            all.push(p.runner.stop.clone());
        }
        if let Some(h) = &self.hands {
            all.push(h.runner.stop.clone());
        }
        if let Some(o) = &self.objects {
            all.push(o.runner.stop.clone());
        }
        for o in [&self.ocr, &self.hud].into_iter().flatten() {
            all.push(o.detector.stop.clone());
            all.push(o.recognizer.stop.clone());
        }
        all
    }
}
