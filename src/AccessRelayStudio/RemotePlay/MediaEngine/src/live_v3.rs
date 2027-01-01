//! AccessRelay live vision ABI, revision 3. The Studio SDK owns this file.
//! Copy it verbatim into native extensions. No runtime dependency or Rust ABI crossing.
//! 64-bit little endian, C calling convention. Timestamps are QPC ticks unless named otherwise.
#![allow(dead_code)]
use std::ffi::c_void;
use std::{mem::size_of, slice, str};

pub const VERSION: u32 = 0x0003_0003;
pub const PREDICT: u32 = 1;
pub const TRACK: u32 = 2;
pub const SCENE: u32 = 4;
pub const GAP: u32 = 8;
pub const PLAN: u32 = 16;
pub const SEARCH: u32 = 32;
pub const RESET: u32 = 64;
pub const POLICY: u32 = 128;
pub const INVALID: i32 = -1;
pub const INCOMPATIBLE: i32 = -2;
pub const STALE: i32 = -3;
pub const FAULT: i32 = -4;
pub const CAPACITY: i32 = -5;
pub const MAX_PEOPLE: usize = 64;
pub const MAX_OBJECTS: usize = 256;
pub const MAX_LINES: usize = 256;
pub const MAX_POLLS: usize = 1024;
pub const MAX_POLYGON: usize = 64;
pub const MAX_TRACKS: usize = 96;

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct Span<T> {
    pub ptr: *const T,
    pub len: usize,
}
impl<T> Default for Span<T> {
    fn default() -> Self {
        Self {
            ptr: std::ptr::null(),
            len: 0,
        }
    }
}
impl<T> Span<T> {
    pub fn of(items: &[T]) -> Self {
        Self {
            ptr: items.as_ptr(),
            len: items.len(),
        }
    }
    /// # Safety
    /// The sender holds the memory immutable for the duration of the call.
    unsafe fn get(&self, max: usize) -> Result<&[T], i32> {
        if self.len > max || self.len > (isize::MAX as usize) / size_of::<T>().max(1) {
            return Err(CAPACITY);
        }
        if self.len == 0 {
            return Ok(&[]);
        }
        if self.ptr.is_null()
            || !self.ptr.is_aligned()
            || (self.ptr as usize)
                .checked_add(self.len * size_of::<T>())
                .is_none()
        {
            return Err(INVALID);
        }
        Ok(unsafe { slice::from_raw_parts(self.ptr, self.len) })
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct Text<const N: usize> {
    pub count: u32,
    pub bytes: [u8; N],
}
impl<const N: usize> Default for Text<N> {
    fn default() -> Self {
        Self {
            count: 0,
            bytes: [0; N],
        }
    }
}
impl<const N: usize> Text<N> {
    pub fn put(&mut self, s: &str) -> Result<(), i32> {
        if s.len() > N || s.as_bytes().contains(&0) {
            return Err(CAPACITY);
        }
        self.bytes[..s.len()].copy_from_slice(s.as_bytes());
        self.count = s.len() as u32;
        Ok(())
    }
    pub fn read(&self) -> Result<&str, i32> {
        let b = self.bytes.get(..self.count as usize).ok_or(CAPACITY)?;
        if b.contains(&0) {
            return Err(INVALID);
        }
        str::from_utf8(b).map_err(|_| INVALID)
    }
}
pub fn unit(v: f64) -> bool {
    (0.0..=1.0).contains(&v)
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug, PartialEq)]
pub struct Region {
    pub left: f64,
    pub top: f64,
    pub width: f64,
    pub height: f64,
}
impl Region {
    pub const FULL: Self = Self {
        left: 0.,
        top: 0.,
        width: 1.,
        height: 1.,
    };
    pub fn valid(self) -> bool {
        unit(self.left)
            && unit(self.top)
            && self.width > 0.
            && self.height > 0.
            && self.left + self.width <= 1.000001
            && self.top + self.height <= 1.000001
    }
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Point {
    pub x: f64,
    pub y: f64,
}
impl Point {
    pub fn valid(self) -> bool {
        unit(self.x) && unit(self.y)
    }
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Joint {
    pub x: f64,
    pub y: f64,
    pub confidence: f64,
    pub z: f64,
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Person {
    pub bounds: Region,
    pub confidence: f64,
    pub keypoints: [Joint; 17],
}
impl Person {
    pub fn valid(&self) -> bool {
        self.bounds.valid()
            && unit(self.confidence)
            && self.keypoints.iter().all(|j| {
                j.x.is_finite() && j.y.is_finite() && unit(j.confidence) && j.z.is_finite()
            })
    }
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Detection {
    pub bounds: Region,
    pub confidence: f64,
    pub class_id: i32,
    pub label: Text<96>,
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Line {
    pub bounds: Region,
    pub confidence: f64,
    pub text: Text<512>,
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Poll {
    pub at: i64,
    pub x: i16,
    pub y: i16,
    pub lt: u8,
    pub rt: u8,
    pub reserved: u16,
}

pub const CONNECTED: u32 = 1;
pub const ARMED: u32 = 2;
pub const VIRTUAL: u32 = 4;
pub const HAS_LEAD: u32 = 8;
pub const HAS_PTS: u32 = 16;
pub const HAS_SUBJECT: u32 = 32;
pub const HAS_TEXT: u32 = 64;
pub const HAS_POSE: u32 = 128;

#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Context {
    pub input: i64,
    pub token: i64,
    pub started: i64,
    pub held_since: i64,
    pub anchor: i64,
    pub pts_ns: i64,
    pub trigger_at: i64,
    pub minimum_lead_ms: f64,
    pub adjustment_ms: f64,
    pub uncertainty_ms: f64,
    pub flags: u32,
    pub assigned: u32,
    pub buttons: u16,
    pub lt: u8,
    pub rt: u8,
    pub lx: i16,
    pub ly: i16,
    pub rx: i16,
    pub ry: i16,
    pub paddles: u32,
    pub trigger_lx: i16,
    pub trigger_ly: i16,
    pub trigger_raw_lx: i16,
    pub trigger_raw_ly: i16,
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Request {
    pub op: u32,
    pub reserved: u32,
    pub generation: i64,
    pub sequence: i64,
    pub capture: i64,
    pub width: u32,
    pub height: u32,
    pub stride: u32,
    pub source_width: u32,
    pub source_height: u32,
    pub flicks: u32,
    pub last_pulse: i64,
    pub pixels: Span<u8>,
    pub mask: Span<u32>,
    pub history: Span<Poll>,
    pub context: Context,
    pub pose_capture: i64,
    pub pose_token: i64,
    pub pose_ms: f64,
    pub people: Span<Person>,
    pub provider: Text<96>,
    pub region: Region,
    pub subject: Point,
    // Modes: 0 disabled, 1 compare, 2 auto. States match VisionObjectState, 5 means current.
    pub object_mode: u32,
    pub object_state: u32,
    pub object_capture: i64,
    pub object_sequence: i64,
    pub model: Text<128>,
    pub objects: Span<Detection>,
    pub lines: Span<Line>,
}

pub struct View<'a> {
    pub request: &'a Request,
    pub pixels: &'a [u8],
    pub mask: &'a [u32],
    pub history: &'a [Poll],
    pub people: &'a [Person],
    pub objects: &'a [Detection],
    pub lines: &'a [Line],
}
impl Request {
    /// # Safety
    /// All nonempty inputs refer to live allocations covering their declared elements.
    /// Neither side retains any pointer or slice after the call.
    pub unsafe fn view(&self) -> Result<View<'_>, i32> {
        let c = &self.context;
        let (w, h, stride) = (
            self.width as usize,
            self.height as usize,
            self.stride as usize,
        );
        if !matches!(
            self.op,
            PREDICT | SCENE | TRACK | GAP | PLAN | SEARCH | RESET
        ) || self.generation <= 0
            || self.sequence < 0
            || self.reserved != 0
            || self.capture <= 0
            || c.flags & !255 != 0
            || c.paddles > 15
            || c.assigned & !0x003ff3ff != 0
            || c.input < 0
            || c.token < 0
            || c.started < 0
            || c.held_since < 0
            || c.trigger_at < 0
            || c.anchor < 0
            || c.flags & HAS_PTS != 0 && c.pts_ns < 0
            || !c.minimum_lead_ms.is_finite()
            || !c.adjustment_ms.is_finite()
            || !(0.0..=60000.).contains(&c.uncertainty_ms)
            || c.flags & HAS_SUBJECT != 0 && !self.subject.valid()
            || self.object_mode > 2
            || self.object_state > 5
            || self.object_state != 5 && self.objects.len != 0
            || self.object_state == 5
                && (self.object_mode == 0
                    || self.object_capture <= 0
                    || self.object_capture > self.capture
                    || self.object_sequence < 0)
            || c.flags & HAS_TEXT == 0 && self.lines.len != 0
            || c.flags & HAS_POSE == 0 && self.people.len != 0
            || c.flags & HAS_POSE != 0
                && (self.pose_token != c.token
                    || self.pose_capture <= 0
                    || self.pose_capture > self.capture
                    || !(0.0..=60000.).contains(&self.pose_ms))
            || self.op == SCENE
                && (c.flags & HAS_POSE == 0
                    || !self.region.valid()
                    || self.source_width == 0
                    || self.source_height == 0
                    || self.source_width > 16384
                    || self.source_height > 16384)
        {
            return Err(INVALID);
        }
        if !matches!(self.op, GAP | RESET)
            && (!(1..=16384).contains(&w) || !(1..=16384).contains(&h))
        {
            return Err(INVALID);
        }
        if matches!(self.op, PLAN | SEARCH | GAP | RESET) {
            if self.pixels.len != 0 || self.mask.len != 0 {
                return Err(INVALID);
            }
        } else if stride < w * 4
            || stride > 1_048_576
            || stride * h != self.pixels.len
            || self.mask.len != 0 && self.mask.len != w.div_ceil(8) * h
        {
            return Err(INVALID);
        }
        self.provider.read()?;
        self.model.read()?;
        let v = View {
            request: self,
            pixels: unsafe { self.pixels.get(1 << 30)? },
            mask: unsafe { self.mask.get(1 << 25)? },
            history: unsafe { self.history.get(MAX_POLLS)? },
            people: unsafe { self.people.get(MAX_PEOPLE)? },
            objects: unsafe { self.objects.get(MAX_OBJECTS)? },
            lines: unsafe { self.lines.get(MAX_LINES)? },
        };
        if v.history
            .iter()
            .any(|p| p.at <= 0 || p.at > c.trigger_at || p.reserved != 0)
            || v.history.windows(2).any(|p| p[0].at >= p[1].at)
            || v.people.iter().any(|p| !p.valid())
            || v.objects.iter().any(|d| {
                !d.bounds.valid()
                    || !unit(d.confidence)
                    || d.class_id < 0
                    || d.label.read().is_err()
            })
            || v.lines
                .iter()
                .any(|d| !d.bounds.valid() || !unit(d.confidence) || d.text.read().is_err())
        {
            return Err(INVALID);
        }
        Ok(v)
    }
}

pub const ACQUIRED: u32 = 1;
pub const FORECAST: u32 = 2;
pub const INVALIDATE: u32 = 4;
pub const CONTINUE: u32 = 8;
pub const WITHDRAW: u32 = 16;
pub const BACKUP: u32 = 32;
pub const CAN_ARM: u32 = 64;
pub const STROKE: u32 = 128;
pub const POSE_ENABLED: u32 = 256;
pub const REQUEST_POSE: u32 = 512;
pub const REQUEST_FOCUS: u32 = 1024;
pub const HAS_METER: u32 = 2048;
pub const HAS_FEEDBACK: u32 = 4096;
pub const HAS_BODY: u32 = 8192;
pub const COMPLETE: u32 = 16384;
pub const METER_FOUND: u32 = 32768;
pub const READ_TEXT: u32 = 65536;
pub const HAS_SEARCH: u32 = 131072;
pub const HAS_IDENTITY: u32 = 262144;

#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Focus {
    pub region: Region,
    pub until: i64,
    pub subject: Point,
    pub has_subject: u32,
    pub reserved: u32,
}
impl Focus {
    fn valid(self) -> bool {
        self.region.valid()
            && self.until > 0
            && self.has_subject <= 1
            && self.reserved == 0
            && (self.has_subject == 0 || self.subject.valid())
    }
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Estimate {
    pub progress: f64,
    pub target: f64,
    pub velocity: f64,
    pub time_ms: f64,
    pub confidence: f64,
    pub uncertainty_ms: f64,
    pub context_load: f64,
    pub stroke_ms: f64,
    pub max_gap_ms: f64,
    pub backup: i64,
    pub samples: u32,
    pub reserved: u32,
    pub pose: Focus,
    pub focus: Focus,
    pub limit: Text<512>,
    pub status: Text<512>,
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Tracking {
    pub meter: Region,
    pub body: Region,
    pub feedback: Region,
    pub confidence: f64,
    pub court_confidence: f64,
    pub identity_confidence: f64,
    pub verified: i64,
    pub expected: Text<256>,
    pub observed: Text<256>,
    pub recognized: Text<512>,
    pub case_sensitive: u32,
    pub joint_count: u32,
    pub joints: [Joint; 17],
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Tracked {
    pub id: i64,
    pub role: i32,
    pub index: i32,
    pub flags: u32,
    pub reserved: u32, // relevant, prior, separation, closing
    pub separation: f64,
    pub closing: f64,
    pub prior: Person,
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Assessment {
    pub category: Text<96>,
    pub subject_id: i64,
    pub excluded: u32,
    pub distant: u32,
    pub filtered: u32,
    pub observed: u32,
}
#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct Reply {
    pub generation: i64,
    pub sequence: i64,
    pub capture: i64,
    pub token: i64,
    pub flags: u32,
    pub reserved: u32,
    pub region: Region,
    pub estimate: Estimate,
    pub tracking: Tracking,
    pub scene: Assessment,
    pub count: u32,
    pub vertices: u32,
    pub message: Text<1024>,
}
impl Reply {
    pub fn for_request(r: &Request) -> Self {
        Self {
            generation: r.generation,
            sequence: r.sequence,
            capture: r.capture,
            token: r.context.token,
            ..Self::default()
        }
    }
    pub fn validate(&self, r: &Request, tracks: &[Tracked], polygon: &[Point]) -> Result<(), i32> {
        let f = self.flags;
        let p = &self.estimate;
        let t = &self.tracking;
        if (self.generation, self.sequence, self.capture, self.token)
            != (r.generation, r.sequence, r.capture, r.context.token)
        {
            return Err(STALE);
        }
        let allowed = match r.op {
            PREDICT => 2047,
            GAP => BACKUP,
            PLAN => READ_TEXT,
            SEARCH => HAS_SEARCH,
            TRACK => {
                ACQUIRED
                    | HAS_METER
                    | HAS_FEEDBACK
                    | HAS_BODY
                    | COMPLETE
                    | METER_FOUND
                    | HAS_IDENTITY
            }
            SCENE => ACQUIRED,
            RESET => 0,
            _ => return Err(INVALID),
        };
        if f & !allowed != 0
            || self.reserved != 0
            || p.reserved != 0
            || r.op != SCENE && self.count != 0
            || r.op != TRACK && self.vertices != 0
            || self.count as usize > tracks.len().min(MAX_TRACKS)
            || self.vertices as usize > polygon.len().min(MAX_POLYGON)
        {
            return Err(CAPACITY);
        }
        if f & HAS_SEARCH != 0 && !self.region.valid()
            || r.op != SCENE && f & ACQUIRED != 0 && !self.region.valid()
            || !p.progress.is_finite()
            || !p.target.is_finite()
            || !p.velocity.is_finite()
            || !unit(p.confidence)
            || !unit(p.context_load)
            || !(0.0..=60000.).contains(&p.time_ms)
            || !(0.0..=60000.).contains(&p.uncertainty_ms)
            || !(0.0..=60000.).contains(&p.max_gap_ms)
            || f & STROKE != 0 && !(8.0..=500.).contains(&p.stroke_ms)
            || f & BACKUP != 0 && p.backup <= 0
            || (f & (FORECAST | INVALIDATE | CONTINUE | WITHDRAW | BACKUP)).count_ones() > 1
            || f & REQUEST_POSE != 0 && !p.pose.valid()
            || f & REQUEST_FOCUS != 0 && !p.focus.valid()
            || !unit(t.confidence)
            || !unit(t.court_confidence)
            || t.joint_count > 17
            || !unit(t.identity_confidence)
            || t.case_sensitive > 1
            || f & HAS_METER != 0 && !t.meter.valid()
            || f & HAS_FEEDBACK != 0 && !t.feedback.valid()
            || f & HAS_BODY != 0 && !t.body.valid()
            || t.joints[..t.joint_count as usize].iter().any(|j| {
                !j.x.is_finite() || !j.y.is_finite() || !unit(j.confidence) || !j.z.is_finite()
            })
            // A calibrated polygon can extend beyond the visible viewport during camera motion.
            || polygon[..self.vertices as usize].iter().any(|p| !(-0.2..=1.2).contains(&p.x)||!(-0.2..=1.2).contains(&p.y))
            || tracks[..self.count as usize].iter().any(|t| {
                t.flags & !15 != 0
                    || t.reserved != 0
                    || t.flags & 2 != 0 && !t.prior.valid()
                    || t.flags & 2 == 0 && (t.index < 0 || t.index as usize >= r.people.len)
                    || !t.separation.is_finite()
                    || !t.closing.is_finite()
            })
        {
            return Err(INVALID);
        }
        self.message.read()?;
        p.limit.read()?;
        p.status.read()?;
        t.expected.read()?;
        t.observed.read()?;
        t.recognized.read()?;
        self.scene.category.read()?;
        Ok(())
    }
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct Buffers {
    pub tracks: *mut Tracked,
    pub track_capacity: usize,
    pub polygon: *mut Point,
    pub polygon_capacity: usize,
}
#[repr(C)]
#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub struct Layout {
    pub version: u32,
    pub policy_input: u32,
    pub policy_result: u32,
    pub api: u32,
    pub request: u32,
    pub reply: u32,
    pub track: u32,
    pub person: u32,
    pub point: u32,
    pub object: u32,
    pub line: u32,
    pub poll: u32,
    pub buffers: u32,
    pub pointer: u32,
}
impl Layout {
    pub const CURRENT: Self = Self {
        version: VERSION,
        policy_input: size_of::<PolicyInput>() as u32,
        policy_result: size_of::<PolicyResult>() as u32,
        api: size_of::<Api>() as u32,
        request: size_of::<Request>() as u32,
        reply: size_of::<Reply>() as u32,
        track: size_of::<Tracked>() as u32,
        person: size_of::<Person>() as u32,
        point: size_of::<Point>() as u32,
        object: size_of::<Detection>() as u32,
        line: size_of::<Line>() as u32,
        poll: size_of::<Poll>() as u32,
        buffers: size_of::<Buffers>() as u32,
        pointer: size_of::<usize>() as u32,
    };
}

pub type Open =
    unsafe extern "C" fn(*mut c_void, *const u8, usize, i64, u32, *mut *mut c_void) -> i32;
pub type Call =
    unsafe extern "C" fn(*mut c_void, *const Request, *mut Reply, *const Buffers) -> i32;
pub type Close = unsafe extern "C" fn(*mut c_void);
#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct Api {
    pub layout: Layout,
    pub capabilities: u32,
    pub reserved: u32,
    pub open: Option<Open>,
    pub call: Option<Call>,
    pub close: Option<Close>,
    pub policy: Option<PolicyCall>,
}
pub type Resolve = unsafe extern "C" fn(*const Layout, usize, *mut Api) -> i32;

// The policy handle is separate from prediction. Acknowledging a completed
// decision is the only operation that can produce a persistence document.
pub const GRADE_SEARCH: u32 = 1;
pub const GRADE_READ: u32 = 2;
pub const ENV_SEARCH: u32 = 3;
pub const ENV_READ: u32 = 4;
pub const EVALUATE: u32 = 5;
pub const REVIEW: u32 = 6;
pub const COMMIT: u32 = 7;
pub const GRADE_RESET: u32 = 8;
pub const STROKE_GRADE: u32 = 9;
pub const GRADE_CHANGE: u32 = 10;
pub const MAX_PREFERENCES: usize = 512 * 1024;
pub const MAX_RECORD: usize = 262_144;

pub const COMPLETED: u32 = 1;
pub const ELIGIBLE: u32 = 2;
pub const CAN_ADAPT: u32 = 4;
pub const CHANGING: u32 = 8;
pub const USED_GAP: u32 = 16;
pub const USED_BACKUP: u32 = 32;
pub const CURRENT: u32 = 64;
pub const ASSIGNED: u32 = 128;
pub const ACTIVE: u32 = 256;
pub const REVIEWED: u32 = 512;
pub const ACCEPTED: u32 = 1024;
pub const RECOGNIZED: u32 = 2048;

pub const GRADING: u32 = 1;
pub const OCR_NEEDED: u32 = 2;
pub const HEADING: u32 = 4;
pub const RESULT: u32 = 8;
pub const ENV_CHANGE: u32 = 16;
pub const TIMING: u32 = 32;
pub const TEMPO: u32 = 64;
pub const SESSION_ONLY: u32 = 128;
pub const STROKE_ACCEPTED: u32 = 256;

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct PolicyInput {
    pub op: u32,
    pub flags: u32,
    pub generation: i64,
    pub sequence: i64,
    pub capture: i64,
    pub cleared: i64,
    pub elapsed_ms: f64,
    pub region: Region,
    pub width: u32,
    pub height: u32,
    pub pixels: Span<u8>,
    pub lines: Span<Line>,
    pub token: i64,
    pub decision: u64,
    pub press: i64,
    pub start: i64,
    pub anchor: i64,
    pub completed: i64,
    pub actual_start: i64,
    pub actual_anchor: i64,
    pub target: i64,
    pub duration_ms: f64,
    pub fraction: f64,
    pub lateness_ms: f64,
    pub recovery_ms: f64,
    pub adjustment_ms: f64,
    pub correction_ms: f64,
    pub tempo_ms: f64,
    pub current_ms: f64,
    pub current_tempo_ms: f64,
    pub applied: f64,
    pub processing_ms: f64,
    pub timing_jitter_ms: f64,
    pub tempo_jitter_ms: f64,
    pub drift: f64,
    pub load: f64,
    pub end_ms: f64,
    pub curve: u32,
    pub outlier: u32,
    pub disposition: Text<512>,
    pub preferences: Span<u8>,
}
impl PolicyInput {
    /// # Safety
    /// The host owns immutable UTF-8 and pixel buffers for this call only.
    pub unsafe fn view(&self) -> Result<(&[u8], &[Line], &[u8]), i32> {
        if !(GRADE_SEARCH..=GRADE_CHANGE).contains(&self.op)
            || (self.op == GRADE_CHANGE) != (self.preferences.len != 0)
            || self.op == GRADE_CHANGE && (self.capture <= 0 || self.flags != 0 || self.token != 0)
            || self.flags & !4095 != 0
            || self.sequence <= 0
            || self.generation <= 0
            || self.capture < 0
            || self.cleared < 0
            || self.token < 0
            || self.width > 4096
            || self.height > 4096
            || self.outlier > 1
            || self.curve > 4
            || ![
                self.elapsed_ms,
                self.duration_ms,
                self.lateness_ms,
                self.recovery_ms,
                self.adjustment_ms,
                self.correction_ms,
                self.tempo_ms,
                self.current_ms,
                self.current_tempo_ms,
                self.applied,
                self.processing_ms,
                self.timing_jitter_ms,
                self.tempo_jitter_ms,
                self.drift,
                self.end_ms,
            ]
            .iter()
            .all(|x| x.is_finite())
            || !unit(self.load)
            || !unit(self.fraction)
            || matches!(self.op, GRADE_READ | ENV_READ)
                && (!self.region.valid() || self.capture <= 0)
            || (self.op == ENV_READ
                && (self.width == 0
                    || self.height == 0
                    || self.pixels.len != (self.width * self.height * 4) as usize))
            || self.op != ENV_READ && self.pixels.len != 0
            || !matches!(self.op, GRADE_READ | ENV_READ) && self.lines.len != 0
            || matches!(self.op, EVALUATE | REVIEW | COMMIT)
                && (self.token == 0 || self.completed <= 0)
            || self.op == COMMIT && self.decision == 0
        {
            return Err(INVALID);
        }
        self.disposition.read()?;
        let pixels = unsafe { self.pixels.get(64 << 20)? };
        let lines = unsafe { self.lines.get(MAX_LINES)? };
        for l in lines {
            if !l.bounds.valid() || !unit(l.confidence) {
                return Err(INVALID);
            }
            l.text.read()?;
        }
        let preferences = unsafe { self.preferences.get(MAX_PREFERENCES)? };
        Ok((pixels, lines, preferences))
    }
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct PolicyResult {
    pub generation: i64,
    pub sequence: i64,
    pub token: i64,
    pub decision: u64,
    pub flags: u32,
    pub confirmations: u32,
    pub region: Region,
    pub heading: Region,
    pub started: i64,
    pub window_ms: f64,
    pub interval_ms: f64,
    pub timing_ms: f64,
    pub tempo_ms: f64,
    pub control: Text<128>,
    pub option: Text<128>,
    pub message: Text<2048>,
    pub bytes: usize,
}
impl PolicyResult {
    pub fn validate(&self, q: &PolicyInput, capacity: usize) -> Result<(), i32> {
        if (self.generation, self.sequence, self.token) != (q.generation, q.sequence, q.token) {
            return Err(STALE);
        }
        let allowed = match q.op {
            GRADE_SEARCH => GRADING,
            ENV_SEARCH => OCR_NEEDED,
            GRADE_READ => HEADING | RESULT,
            ENV_READ => ENV_CHANGE,
            EVALUATE | REVIEW => TIMING | TEMPO | SESSION_ONLY,
            COMMIT | GRADE_RESET | GRADE_CHANGE => 0,
            STROKE_GRADE => STROKE_ACCEPTED,
            _ => return Err(INVALID),
        };
        if self.flags & !allowed != 0
            || self.bytes > capacity.min(MAX_RECORD)
            || q.op != COMMIT && self.bytes != 0
            || matches!(q.op, GRADE_SEARCH | ENV_SEARCH) && !self.region.valid()
            || self.flags & HEADING != 0 && !self.heading.valid()
            || self.flags & RESULT != 0 && (self.started <= 0 || self.started > q.capture)
            || self.flags & ENV_CHANGE != 0
                && (!(1..=32).contains(&self.confirmations)
                    || self.control.count == 0
                    || self.option.count == 0)
            || self.flags & (TIMING | TEMPO) != 0 && self.decision == 0
            || q.op == COMMIT && self.decision != q.decision
            || !(0.0..=60000.).contains(&self.window_ms)
            || !(0.0..=600000.).contains(&self.interval_ms)
            || !self.timing_ms.is_finite()
            || !self.tempo_ms.is_finite()
        {
            return Err(INVALID);
        }
        self.control.read()?;
        self.option.read()?;
        self.message.read()?;
        Ok(())
    }
}
pub type PolicyCall =
    unsafe extern "C" fn(*mut c_void, *const PolicyInput, *mut PolicyResult, *mut u8, usize) -> i32;
