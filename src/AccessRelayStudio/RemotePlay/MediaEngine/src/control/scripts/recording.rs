use super::{CONTROLS, Pad};
use serde::Deserialize;

const AXES: [u32; 6] = [0x40000, 0x100000, 0x80000, 0x200000, 0x10000, 0x20000];
pub fn axis(key: &str) -> Option<usize> {
    [
        "LeftX",
        "LeftY",
        "RightX",
        "RightY",
        "LeftTrigger",
        "RightTrigger",
    ]
    .iter()
    .position(|v| key.eq_ignore_ascii_case(v))
}
#[derive(Clone, Copy, Default)]
pub struct Overlay {
    pub channels: u32,
    pub pad: Pad,
}
impl Overlay {
    pub fn apply(self, mut manual: Pad) -> Pad {
        let p = self.pad;
        let mask = self.channels;
        manual.buttons = (manual.buttons & !(mask as u16)) | (p.buttons & mask as u16);
        if mask & AXES[0] != 0 {
            manual.lx = p.lx;
        }
        if mask & AXES[1] != 0 {
            manual.ly = p.ly;
        }
        if mask & AXES[2] != 0 {
            manual.rx = p.rx;
        }
        if mask & AXES[3] != 0 {
            manual.ry = p.ry;
        }
        if mask & AXES[4] != 0 {
            manual.lt = p.lt;
        }
        if mask & AXES[5] != 0 {
            manual.rt = p.rt;
        }
        manual
    }
    pub fn release(&mut self, i: usize) {
        self.channels &= !AXES[i];
    }
    pub fn set(&mut self, i: usize, n: i32) -> Option<()> {
        match i {
            0 => self.pad.lx = n.try_into().ok()?,
            1 => self.pad.ly = n.try_into().ok()?,
            2 => self.pad.rx = n.try_into().ok()?,
            3 => self.pad.ry = n.try_into().ok()?,
            4 => self.pad.lt = n.try_into().ok()?,
            5 => self.pad.rt = n.try_into().ok()?,
            _ => return None,
        }
        self.channels |= AXES[i];
        Some(())
    }
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Row {
    ms: i64,
    buttons: u16,
    lt: u8,
    rt: u8,
    lx: i16,
    ly: i16,
    rx: i16,
    ry: i16,
}
impl Row {
    fn pad(&self) -> Pad {
        Pad {
            buttons: self.buttons,
            lt: self.lt,
            rt: self.rt,
            lx: self.lx,
            ly: self.ly,
            rx: self.rx,
            ry: self.ry,
        }
    }
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Recording {
    pub duration: i64,
    channels: u32,
    frames: Vec<Row>,
}
impl Recording {
    // Match InputRecorder.MaxDurationMs and the native practice recorder.
    pub(super) const MAX_DURATION_MS: i64 = 15_000;

    pub fn valid(&self) -> bool {
        self.channels != 0
            && self.channels & !CONTROLS == 0
            && (1..=Self::MAX_DURATION_MS).contains(&self.duration)
            && (1..=4096).contains(&self.frames.len())
            && self.frames[0].ms == 0
            && self.frames.windows(2).all(|p| p[0].ms < p[1].ms)
            && self.frames.iter().all(|f| {
                f.ms < self.duration
                    && (Overlay {
                        channels: self.channels,
                        pad: f.pad(),
                    })
                    .apply(Pad::default())
                        == f.pad()
            })
    }
    pub fn at(&self, elapsed: i64) -> (usize, Overlay) {
        let i = self
            .frames
            .partition_point(|r| r.ms <= elapsed)
            .saturating_sub(1);
        (
            i,
            Overlay {
                channels: self.channels,
                pad: self.frames[i].pad(),
            },
        )
    }
    pub fn parse(duration: i64, head: &str, data: &str) -> Option<Self> {
        if !(1..=Self::MAX_DURATION_MS).contains(&duration)
            || head.len() > 512
            || data.len() > 524288
        {
            return None;
        }
        let mut cols = [0_u32; 20];
        let mut len = 0;
        let mut channels = 0;
        for col in head.split(',').map(str::trim) {
            let bit = axis(col)
                .map(|i| AXES[i])
                .or_else(|| super::control(col).filter(|&id| id < 65536))?;
            if len >= cols.len() || channels & bit != 0 {
                return None;
            }
            cols[len] = bit;
            channels |= bit;
            len += 1;
        }
        let mut frames = Vec::with_capacity(data.lines().take(4096).count());
        for line in data.lines().map(str::trim).filter(|s| !s.is_empty()) {
            if frames.len() == 4096 {
                return None;
            }
            let mut cells = line.split(',').map(|x| x.trim().parse::<i32>().ok());
            let ms = i64::from(cells.next()??);
            let mut frame = Overlay::default();
            for bit in &cols[..len] {
                let v = cells.next()??;
                if let Some(i) = AXES.iter().position(|m| m == bit) {
                    frame.set(i, v)?;
                } else if v == 1 {
                    frame.pad.buttons |= *bit as u16;
                } else if v != 0 {
                    return None;
                }
            }
            if cells.next().is_some() {
                return None;
            }
            let Pad {
                buttons,
                lt,
                rt,
                lx,
                ly,
                rx,
                ry,
            } = frame.pad;
            frames.push(Row {
                ms,
                buttons,
                lt,
                rt,
                lx,
                ly,
                rx,
                ry,
            });
        }
        let result = Self {
            duration,
            channels,
            frames,
        };
        result.valid().then_some(result)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sparse_replays_replace_only_selected_columns() {
        let track = Recording::parse(
            20,
            "RightY, A, LeftTrigger",
            "0,-32768,1,4\n10,32767,0,245\n",
        )
        .unwrap();
        let p = Pad {
            buttons: 0x2000,
            rx: 3,
            lx: -164,
            ..Default::default()
        };
        let a = track.at(9).1.apply(p);
        assert_eq!((a.buttons, a.ry, a.rx, a.lt), (0x3000, -32768, 3, 4));
        let b = track.at(10).1.apply(p);
        assert_eq!((b.buttons, b.ry, b.lx, b.lt), (0x2000, 32767, -164, 245));
        for data in ["1,0", "0,0\n0,1", "0,0\n20,1", "0,2", "0,0,0"] {
            assert!(Recording::parse(20, "A", data).is_none());
        }
        assert!(Recording::parse(20, "A,a", "0,0,1").is_none());
    }
}
