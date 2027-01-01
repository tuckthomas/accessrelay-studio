//! Keep read-only leases on verified candidates. A stream can change model
//! without reopening a path supplied by an untrusted live provider.
use super::{Result, ort::Runner};
use crate::engine::invalid;
use serde::Deserialize;
use std::{
    collections::VecDeque,
    fs::{File, OpenOptions},
    os::windows::fs::OpenOptionsExt,
    path::PathBuf,
};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Asset {
    path: PathBuf,
    size: usize,
    rank: u32,
}
pub(super) struct Backup {
    file: File,
    path: PathBuf,
    pub size: usize,
    pub rank: u32,
}
impl Backup {
    pub fn open(&self, current: &Runner, cuda: bool) -> Result<Runner> {
        self.file
            .metadata()
            .map_err(|_| invalid("model lease expired"))?;
        current.replacement(&self.path, cuda)
    }
}
pub(super) fn lock(items: Vec<Asset>, kind: &str, cuda: bool) -> Result<VecDeque<Backup>> {
    let object = kind == "objects";
    if items.len() > 3
        || !items.is_empty() && !matches!(kind, "pose" | "movement" | "objects")
        || object && (!cuda && !items.is_empty() || items.len() > 1)
    {
        return Err(invalid("model fallback list"));
    }
    let mut out = VecDeque::new();
    let mut prior = 5;
    for a in items {
        if !a.path.is_absolute()
            || !a
                .path
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("onnx"))
            || object && (a.rank != 0 || a.size != 0)
            || !object && (!(1..prior).contains(&a.rank) || !matches!(a.size, 416 | 640))
        {
            return Err(invalid("model fallback"));
        }
        prior = a.rank;
        // FILE_SHARE_READ matches the still-open managed hash verification handle.
        let file = OpenOptions::new()
            .read(true)
            .share_mode(1)
            .open(&a.path)
            .map_err(|_| invalid("model fallback is no longer accessible"))?;
        out.push_back(Backup {
            file,
            path: a.path,
            size: a.size,
            rank: a.rank,
        });
    }
    Ok(out)
}

#[derive(Default)]
pub(super) struct Pace {
    pub interval: u32,
    slow: u8,
}
impl Pace {
    pub fn sample(&mut self, elapsed: f64) {
        if self.interval > 0 && elapsed > self.interval as f64 {
            self.slow = self.slow.saturating_add(1);
        } else {
            self.slow = 0;
        }
    }
    pub fn due(&self) -> bool {
        self.slow >= 8
    }
}
#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn auto_budget_needs_eight_consecutive_overruns() {
        let mut p = Pace {
            interval: 30,
            ..Default::default()
        };
        for _ in 0..7 {
            p.sample(31.);
        }
        assert!(!p.due());
        p.sample(30.);
        for _ in 0..7 {
            p.sample(31.);
        }
        assert!(!p.due());
        p.sample(31.);
        assert!(p.due());
        p.interval = 0;
        p.sample(1000.);
        assert!(!p.due());
    }
}
