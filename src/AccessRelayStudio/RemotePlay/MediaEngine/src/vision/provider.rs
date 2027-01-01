//! A loaded extension is pinned from its verified export address. No DLL search or path reload.
use crate::live_v3::*;
use std::{ffi::c_void, ptr};

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetModuleHandleExW(flags: u32, address: *const u16, module: *mut isize) -> i32;
    fn FreeLibrary(module: isize) -> i32;
}

struct Module(isize);
impl Drop for Module {
    fn drop(&mut self) {
        unsafe {
            FreeLibrary(self.0);
        }
    }
}

/// A worker may move to a dedicated thread. It has no shared access and no concurrent calls.
pub struct Provider {
    handle: *mut c_void,
    _module: Module,
    call: Call,
    policy: Option<PolicyCall>,
    sequence: i64,
    pub keyed: bool,
    close: Close,
    generation: i64,
    capabilities: u32,
    stopped: bool,
    tracks: Vec<Tracked>,
    vertices: Vec<Point>,
}
unsafe impl Send for Provider {}
impl Drop for Provider {
    fn drop(&mut self) {
        unsafe {
            (self.close)(self.handle);
        }
    }
}

pub struct Observation<'a> {
    pub request: Request,
    pub pixels: &'a [u8],
    pub mask: &'a [u32],
    pub history: &'a [Poll],
    pub people: &'a [Person],
    pub objects: &'a [Detection],
    pub lines: &'a [Line],
}
impl<'a> Observation<'a> {
    pub fn new(request: Request) -> Self {
        Self {
            request,
            pixels: &[],
            mask: &[],
            history: &[],
            people: &[],
            objects: &[],
            lines: &[],
        }
    }
    fn borrow(&self) -> Request {
        // Always rebuild pointers from the borrowed slices, even when resubmitting a plan.
        Request {
            pixels: Span::of(self.pixels),
            mask: Span::of(self.mask),
            history: Span::of(self.history),
            people: Span::of(self.people),
            objects: Span::of(self.objects),
            lines: Span::of(self.lines),
            ..self.request
        }
    }
}
pub struct ResultView<'a> {
    pub reply: Reply,
    pub tracks: &'a [Tracked],
    pub polygon: &'a [Point],
}

impl Provider {
    /// # Safety
    /// resolve and root belong to the same trusted module. The caller keeps both alive and
    /// holds the root's exclusive setup lock until this function returns.
    pub unsafe fn open(
        resolve: Resolve,
        root: *mut c_void,
        config: &[u8],
        generation: i64,
        kind: u32,
    ) -> Result<Self, i32> {
        if root.is_null() || generation <= 0 || !(1..=4_194_304).contains(&config.len()) {
            return Err(INVALID);
        }
        let required = if kind == POLICY {
            POLICY
        } else {
            RESET
                | match kind {
                    PREDICT => PREDICT | GAP,
                    TRACK => TRACK | PLAN | SEARCH,
                    SCENE => SCENE,
                    _ => return Err(INVALID),
                }
        };
        let keyed = if kind == POLICY {
            let spec: serde_json::Value = serde_json::from_slice(config).map_err(|_| INVALID)?;
            !spec["engine"]["actionKey"]
                .as_str()
                .ok_or(INVALID)?
                .is_empty()
        } else {
            false
        };
        let mut module = 0;
        const FROM_ADDRESS: u32 = 4;
        if unsafe {
            GetModuleHandleExW(
                FROM_ADDRESS,
                resolve as *const () as *const u16,
                &mut module,
            )
        } == 0
        {
            return Err(INCOMPATIBLE);
        }
        let module = Module(module);
        let mut api = Api::default();
        let layout = Layout::CURRENT;
        if unsafe { resolve(&layout, size_of::<Layout>(), &mut api) } != 0
            || api.layout != layout
            || api.reserved != 0
            || kind == POLICY && api.policy.is_none()
            || api.capabilities & required != required
        {
            return Err(INCOMPATIBLE);
        }
        let (Some(open), Some(call), Some(close)) = (api.open, api.call, api.close) else {
            return Err(INCOMPATIBLE);
        };
        let tracks = vec![Tracked::default(); if kind == SCENE { MAX_TRACKS } else { 0 }];
        let vertices = vec![Point::default(); if kind == TRACK { MAX_POLYGON } else { 0 }];
        let mut handle = ptr::null_mut();
        let rc = unsafe {
            open(
                root,
                config.as_ptr(),
                config.len(),
                generation,
                kind,
                &mut handle,
            )
        };
        if rc != 0 {
            return Err(rc);
        }
        if handle.is_null() {
            return Err(FAULT);
        }
        Ok(Self {
            handle,
            _module: module,
            call,
            policy: api.policy,
            sequence: 0,
            keyed,
            close,
            generation,
            capabilities: required,
            stopped: false,
            tracks,
            vertices,
        })
    }
    pub fn policy(
        &mut self,
        mut q: PolicyInput,
        lines: &[Line],
        pixels: &[u8],
        record: &mut [u8],
    ) -> Result<PolicyResult, i32> {
        if self.stopped || self.capabilities != POLICY {
            return Err(INCOMPATIBLE);
        }
        if q.op == COMMIT && record.len() != MAX_RECORD || q.op != COMMIT && !record.is_empty() {
            return Err(CAPACITY);
        }
        let call = self.policy.ok_or(INCOMPATIBLE)?;
        self.sequence = self.sequence.checked_add(1).ok_or(STALE)?;
        q.sequence = self.sequence;
        q.generation = self.generation;
        if q.op == GRADE_CHANGE {
            q.preferences = Span::of(pixels);
        } else {
            q.pixels = Span::of(pixels);
        }
        q.lines = Span::of(lines);
        unsafe {
            q.view()?;
        }
        let mut out = PolicyResult::default();
        let rc = unsafe { call(self.handle, &q, &mut out, record.as_mut_ptr(), record.len()) };
        if rc != 0 {
            self.stopped = rc != STALE;
            return Err(rc);
        }
        if let Err(code) = out.validate(&q, record.len()) {
            self.stopped = true;
            return Err(code);
        }
        Ok(out)
    }
    pub fn observe(&mut self, obs: &Observation<'_>) -> Result<ResultView<'_>, i32> {
        if self.stopped {
            return Err(FAULT);
        }
        let request = obs.borrow();
        if request.generation != self.generation {
            return Err(STALE);
        }
        if request.op & self.capabilities == 0 {
            return Err(INCOMPATIBLE);
        }
        // All buffers originate from immutable live slices. No plugin sees a freed surface.
        unsafe {
            request.view()?;
        }
        let buffers = Buffers {
            tracks: self.tracks.as_mut_ptr(),
            track_capacity: self.tracks.len(),
            polygon: self.vertices.as_mut_ptr(),
            polygon_capacity: self.vertices.len(),
        };
        let mut reply = Reply::default();
        let rc = unsafe { (self.call)(self.handle, &request, &mut reply, &buffers) };
        if rc != 0 {
            self.stopped = rc != STALE;
            return Err(rc);
        }
        if let Err(code) = reply.validate(&request, &self.tracks, &self.vertices) {
            self.stopped = true;
            return Err(code);
        }
        let count = reply.count as usize;
        let vertices = reply.vertices as usize;
        Ok(ResultView {
            reply,
            tracks: &self.tracks[..count],
            polygon: &self.vertices[..vertices],
        })
    }
}

#[cfg(test)]
mod checks;

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn invalid_lengths_and_missing_evidence_fail_before_dispatch() {
        let image = [0_u8; 16];
        let mut r = Request {
            op: PREDICT,
            width: 2,
            height: 2,
            stride: 8,
            capture: 1,
            generation: 1,
            pixels: Span::of(&image),
            ..Default::default()
        };
        assert!(unsafe { r.view() }.is_ok());
        r.mask.len = 2;
        assert!(unsafe { r.view() }.is_err());
        r.mask.len = 0;
        r.pixels.len = usize::MAX;
        assert!(unsafe { r.view() }.is_err());
        r.pixels = Span::of(&image);
        r.context.minimum_lead_ms = f64::NAN;
        assert!(unsafe { r.view() }.is_err());
        r.context.minimum_lead_ms = 0.;
        r.people.len = MAX_PEOPLE + 1;
        r.context.flags |= HAS_POSE;
        r.pose_capture = 1;
        assert!(unsafe { r.view() }.is_err());
    }
    #[test]
    fn corrupt_replies_never_reach_a_scheduler() {
        let r = Request {
            op: PREDICT,
            generation: 1,
            ..Default::default()
        };
        let mut p = Reply::for_request(&r);
        p.generation += 1;
        assert_eq!(p.validate(&r, &[], &[]), Err(STALE));
        p.generation = 1;
        p.count = u32::MAX;
        assert_eq!(p.validate(&r, &[], &[]), Err(CAPACITY));
        p.count = 0;
        p.estimate.time_ms = f64::NAN;
        assert_eq!(p.validate(&r, &[], &[]), Err(INVALID));
        p.estimate.time_ms = 2.;
        p.flags = WITHDRAW | FORECAST;
        assert_eq!(p.validate(&r, &[], &[]), Err(INVALID));
    }
}
