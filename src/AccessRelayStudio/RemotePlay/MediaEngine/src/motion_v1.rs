//! Win64 extension for installed, verified policies. The only borrowed storage
//! is the synchronous input. The provider owns and frees its own session.
use crate::live_v3::{INVALID, MAX_LINES, Point, Region, Request, SCENE, Text, View};
use std::ffi::c_void;

pub const VERSION: u32 = 0x00010003;
pub const HOLD: u32 = 1;
pub const PILOT: u32 = 2;
pub const SIGNAL: u32 = 4;
pub const RIGHT: u32 = 8;
pub const ALLOW_MANUAL: u32 = 16;
pub const PULSE: u32 = 32;

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Info {
    pub roles: u32,
    pub hud_count: u32,
    pub hud: [Region; 8],
    pub area: Region,
    pub identity: Text<96>,
}
impl Info {
    pub fn valid(&self, role: u32) -> bool {
        self.roles & 7 == role
            && self.roles & !63 == 0
            && matches!(role, HOLD | PILOT | SIGNAL)
            && (role == HOLD || self.roles == role)
            && (self.roles & PULSE == 0 || self.roles & RIGHT != 0)
            && self.area.valid()
            && self.hud_count <= 8
            && (self.hud_count != 0) == (role == PILOT)
            && self.hud[..self.hud_count as usize]
                .iter()
                .all(|r| r.valid())
            && self.identity.read().is_ok_and(|s| !s.is_empty())
    }
}

#[repr(C)]
#[derive(Clone, Copy, Default, Debug)]
pub struct ActionResult {
    pub sequence: u64,
    pub at: i64,
    pub outcome: u32, // Completed, cancelled, unavailable, failed
    pub reserved: u32,
}
#[repr(C)]
#[derive(Clone, Copy, Default, Debug)]
pub struct Owner {
    pub id: u64,
    pub since: i64,
    pub role: u32,
    pub flicks: i32, // cumulative per hold, so coalescing does not lose edges
    pub pulse: u32,
    pub reserved: u32,
    pub action: ActionResult,
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Input {
    pub frame: Request,
    pub owner: Owner,
    pub epoch: u64,
    pub revision: u64,
    pub frequency: i64,
    pub subject_id: i64,
    pub subject_index: u32, // 1-based, zero denotes unavailable.
    pub guide_mask: u32,    // Display layers only. Never a control role.
    pub hud_capture: i64,
    pub line_ends: [u32; 8], // upper exclusive indexes of the per-crop OCR lines
}

impl Input {
    /// # Safety
    /// All frame storage remains valid and immutable until observe returns.
    pub unsafe fn validate(&self, info: &Info) -> Result<View<'_>, i32> {
        let o = self.owner;
        let q = &self.frame;
        if !info.valid(o.role)
            || o.id == 0
            || o.since <= 0
            || o.since > q.capture
            || self.frequency <= 0
            || self.frequency > 10_000_000_000
            || self.epoch == 0
            || self.revision == 0
            || q.op != SCENE
            || o.reserved != 0
            || o.action.reserved != 0
            || o.action.outcome > 3
            || o.action.at < 0
            || (o.action.sequence == 0) != (o.action.at == 0)
            || o.action.at > q.capture
            || self.guide_mask > 255
            || (self.guide_mask != 0 && o.role != PILOT)
            || self.subject_index as usize > q.people.len
            || self.hud_capture < 0
            || self.hud_capture > q.capture
            || (self.hud_capture != 0 && (o.role != PILOT || self.hud_capture < o.since))
            || q.lines.len > MAX_LINES
            || (self.hud_capture == 0 && q.lines.len != 0)
        {
            return Err(INVALID);
        }
        let mut last = 0;
        for n in &self.line_ends[..info.hud_count as usize] {
            if *n < last || *n as usize > q.lines.len {
                return Err(INVALID);
            }
            last = *n;
        }
        if last as usize != q.lines.len {
            return Err(INVALID);
        }
        unsafe { q.view() }
    }
}

pub const ACTIVE: u32 = 1;
pub const OFFLINE: u32 = 2;
pub const STOP: u32 = 4;
pub const TRIGGER: u32 = 8;
pub const SPRINT: u32 = 16;
pub const FOLLOW_LT: u32 = 32;
pub const REPEAT: u32 = 64;
pub const HAS_TARGET: u32 = 128;
pub const HAS_SIGNAL: u32 = 256;
pub const PROGRESS: u32 = 512;
pub const CANCEL_ACTION: u32 = 1024;

#[repr(C)]
#[derive(Clone, Copy, Default, PartialEq, Eq, Debug)]
pub struct Action {
    pub sequence: u64,
    pub index: u32, // 1-based index of a verified precompiled action
    pub direction: i32,
}
#[repr(C)]
#[derive(Clone, Copy, Default, Debug)]
pub struct GuidePoint {
    pub x: f32,
    pub y: f32,
}
#[repr(C)]
#[derive(Clone, Copy, Default, Debug)]
pub struct GuidePath {
    pub end: u16, // exclusive end in GuideDrawing.points
    pub style: u16,
}
pub const GUIDE_PRIMARY: u16 = 0;
pub const GUIDE_SECONDARY: u16 = 1;
pub const GUIDE_ACCENT: u16 = 2;
pub const GUIDE_ESTIMATED: u16 = 4;
pub const GUIDE_FILL: u16 = 8;
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct GuideDrawing {
    pub count: u32,
    pub paths: [GuidePath; 16],
    pub points: [GuidePoint; 128],
}
impl Default for GuideDrawing {
    fn default() -> Self {
        Self {
            count: 0,
            paths: [GuidePath::default(); 16],
            points: [GuidePoint::default(); 128],
        }
    }
}
impl GuideDrawing {
    pub fn valid(&self) -> bool {
        let Some(paths) = self.paths.get(..self.count as usize) else {
            return false;
        };
        let mut start = 0;
        for path in paths {
            let end = usize::from(path.end);
            if path.style & !15 != 0
                || path.style & 3 > GUIDE_ACCENT
                || end < start + if path.style & GUIDE_FILL != 0 { 3 } else { 2 }
                || end > self.points.len()
            {
                return false;
            }
            start = end;
        }
        // Allow offscreen endpoints. Studio clips to the fitted picture.
        self.points[..start]
            .iter()
            .all(|p| (-4.0..=5.0).contains(&p.x) && (-4.0..=5.0).contains(&p.y))
    }
}

// Independent read-only entry point. Its input contains no action, owner,
// pose or controller records and its only output is a display list.
pub const GUIDE_VERSION: u32 = 0x00010001;
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct GuideInput {
    pub pixels: crate::live_v3::Span<u8>,
    pub capture: i64,
    pub now: i64,
    pub frequency: i64,
    pub width: u32,
    pub height: u32,
    pub stride: u32,
    pub mask: u32,
}
impl GuideInput {
    /// # Safety
    /// The host owns the immutable BGRA slice until the call returns.
    pub unsafe fn bgra(&self) -> Result<&[u8], i32> {
        let (w, h) = (self.width as usize, self.height as usize);
        if !(1..=16384).contains(&w)
            || !(1..=16384).contains(&h)
            || w * h > 3840 * 2160
            || self.stride as usize != 4 * w
            || self.pixels.ptr.is_null()
            || self.pixels.len != 4 * w * h
            || (self.pixels.ptr as usize)
                .checked_add(self.pixels.len)
                .is_none()
            || self.capture <= 0
            || !(1..=10_000_000_000).contains(&self.frequency)
            || self.now < self.capture
            || self.now - self.capture > self.frequency * 3 / 10
            || !(1..=255).contains(&self.mask)
        {
            return Err(INVALID);
        }
        Ok(unsafe { std::slice::from_raw_parts(self.pixels.ptr, self.pixels.len) })
    }
}
pub type GuideOpen = unsafe extern "C" fn(*mut *mut c_void) -> i32;
pub type GuideMeasure =
    unsafe extern "C" fn(*mut c_void, *const GuideInput, *mut GuideDrawing) -> i32;
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct GuideApi {
    pub version: u32,
    pub input_size: u32,
    pub output_size: u32,
    pub layer_count: u32,
    pub identity: Text<96>,
    pub layers: [Text<64>; 8],
    pub open: Option<GuideOpen>,
    pub measure: Option<GuideMeasure>,
    pub close: Option<Close>,
}
pub type ResolveGuides = unsafe extern "C" fn(u32, usize, *mut GuideApi) -> i32;

/// Opaque, versioned storage event. Only the owning managed package decodes it.
/// Never a controller command or an allocation crossing the ABI.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct Record {
    pub count: u32,
    pub bytes: [u8; 1024],
}
impl Default for Record {
    fn default() -> Self {
        Self {
            count: 0,
            bytes: [0; 1024],
        }
    }
}
/// Optional package-owned status for the UI. No controller or history consumer
/// interprets these bytes. An empty record means there are no extra fields.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct DisplayRecord {
    pub count: u32,
    pub bytes: [u8; 64],
}
impl Default for DisplayRecord {
    fn default() -> Self {
        Self {
            count: 0,
            bytes: [0; 64],
        }
    }
}
#[repr(C)]
#[derive(Clone, Copy, Default, Debug)]
pub struct Decision {
    pub generation: i64,
    pub epoch: u64,
    pub revision: u64,
    pub owner: u64,
    pub sequence: i64,
    pub capture: i64,
    pub flags: u32,
    pub pulse: u32,
    pub x: f64,
    pub y: f64,
    pub right_x: i16,
    pub right_y: i16,
    pub left_trigger: u32,
    pub limit: f64,
    pub neutral: f64,
    pub press_ms: u32,
    pub rest_ms: u32,
    pub button: u32,
    pub tap_ms: u32,
    pub action: Action,
    pub target: Point,
    pub signal: f64,
    pub signal_at: i64,
    pub message: Text<512>,
    pub goal: Text<128>,
    pub progress: [u32; 4],
    pub guides: GuideDrawing,
    pub event: Record,
    pub display: DisplayRecord,
}
impl Decision {
    pub fn stamp(&mut self, q: &Input) {
        self.generation = q.frame.generation;
        self.epoch = q.epoch;
        self.revision = q.revision;
        self.owner = q.owner.id;
        self.sequence = q.frame.sequence;
        self.capture = q.frame.capture;
    }
    pub fn valid(&self, q: &Input, info: &Info) -> bool {
        let a = self.action;
        let allowed = match q.owner.role {
            HOLD => ACTIVE | STOP | FOLLOW_LT | HAS_TARGET,
            PILOT => {
                ACTIVE
                    | OFFLINE
                    | STOP
                    | TRIGGER
                    | SPRINT
                    | REPEAT
                    | HAS_TARGET
                    | PROGRESS
                    | CANCEL_ACTION
            }
            SIGNAL => HAS_SIGNAL | STOP | HAS_TARGET,
            _ => return false,
        };
        self.generation == q.frame.generation
            && self.epoch == q.epoch
            && self.revision == q.revision
            && self.owner == q.owner.id
            && self.sequence == q.frame.sequence
            && self.capture == q.frame.capture
            && self.flags & !allowed == 0
            && self.x.is_finite()
            && self.y.is_finite()
            && self.signal.is_finite()
            && self.signal.abs() <= 1_000_000.
            && self.left_trigger <= 255
            && self.press_ms <= 60_000
            && self.rest_ms <= 60_000
            && self.tap_ms <= 10_000
            && (0.0..=2.).contains(&self.limit)
            && (0.0..=2.).contains(&self.neutral)
            && self.button & !0xf3ff == 0
            && self.button.count_ones() <= 1
            && (q.owner.role == PILOT || (self.button == 0 && a == Action::default()))
            && (a.sequence == 0) == (a.index == 0)
            && a.index <= 128
            && (-1..=1).contains(&a.direction)
            && (self.pulse == 0 || info.roles & PULSE != 0)
            && (self.flags & HAS_SIGNAL == 0
                || self.signal_at > 0 && self.signal_at <= q.frame.capture)
            && (self.flags & HAS_TARGET == 0 || self.target.valid())
            && self.message.read().is_ok()
            && self.goal.read().is_ok()
            && self.event.count as usize <= self.event.bytes.len()
            && (self.event.count == 0 || q.owner.role == PILOT)
            && self.display.count as usize <= self.display.bytes.len()
            && (self.display.count == 0 || q.owner.role == PILOT)
            && (self.guides.count == 0 || q.guide_mask != 0 && self.guides.valid())
    }
}

pub type Open = unsafe extern "C" fn(*const u8, usize, *mut Info, *mut *mut c_void) -> i32;
pub type Observe = unsafe extern "C" fn(*mut c_void, *const Input, *mut Decision) -> i32;
pub type Close = unsafe extern "C" fn(*mut c_void);
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Api {
    pub version: u32,
    pub request_size: u32,
    pub response_size: u32,
    pub info_size: u32,
    pub open: Option<Open>,
    pub observe: Option<Observe>,
    pub close: Option<Close>,
}
pub type Resolve = unsafe extern "C" fn(u32, usize, *mut Api) -> i32;

#[cfg(test)]
mod display_cases {
    use super::*;
    #[test]
    fn display_is_optional_bounded_and_specific_to_the_pilot() {
        assert_eq!(size_of::<DisplayRecord>(), 68);
        let mut q = Input::default();
        let mut d = Decision::default();
        let info = Info::default();
        for role in [HOLD, SIGNAL, PILOT] {
            q.owner.role = role;
            d.display.count = 0;
            assert!(d.valid(&q, &info));
            d.display.count = 64;
            assert_eq!(d.valid(&q, &info), role == PILOT);
            d.display.count = 65;
            assert!(!d.valid(&q, &info));
        }
    }
}
