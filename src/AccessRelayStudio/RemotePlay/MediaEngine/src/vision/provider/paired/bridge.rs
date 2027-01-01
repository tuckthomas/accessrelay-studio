//! One pinned package, two independent sets of sessions. Only the reference
//! calls legacy JSON operations on frames. The candidate uses Studio's reader.
use super::*;
use crate::platform::Library;
use std::{
    ffi::{CStr, c_char, c_void},
    fs::{self, File},
    io::Read,
    os::windows::fs::OpenOptionsExt,
    path::Component,
    ptr,
};

fn verified(path: &Path, expected: &str, max: u64) -> (File, Vec<u8>) {
    #[link(name = "bcrypt")]
    unsafe extern "system" {
        fn BCryptHash(
            algorithm: isize,
            secret: usize,
            secret_len: u32,
            data: *const u8,
            len: u32,
            hash: *mut u8,
            capacity: u32,
        ) -> i32;
    }
    let mut file = fs::OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(path)
        .unwrap();
    let size = file.metadata().unwrap().len();
    assert!((1..=max).contains(&size) && max <= u32::MAX as u64);
    let mut bytes = Vec::with_capacity(size as usize);
    file.read_to_end(&mut bytes).unwrap();
    assert_eq!(bytes.len() as u64, size);
    let mut hash = [0; 32];
    // The predefined SHA-256 algorithm handle is available on Windows 10+.
    let status = unsafe {
        BCryptHash(
            0x41,
            0,
            0,
            bytes.as_ptr(),
            size as u32,
            hash.as_mut_ptr(),
            32,
        )
    };
    assert_eq!(status, 0);
    let hex: String = hash.iter().map(|b| format!("{b:02x}")).collect();
    assert!(
        hex.eq_ignore_ascii_case(expected),
        "verification input hash differs"
    );
    (file, bytes)
}

pub(super) fn inputs() -> Value {
    let (_, raw) = verified(&path("PROFILE"), &var("PROFILE_SHA256"), 65_536);
    let mut source: Value = serde_json::from_slice(&raw).expect("invalid synthetic input");
    assert!(source["synthetic"] == true && source["profile"].is_object());
    assert!(
        source["label"]
            .as_str()
            .is_some_and(|s| !s.trim().is_empty())
    );
    source["settings"] = settings();
    source
}

// The bridge benchmark uses the default controls. A recording can require a
// different activation mode. Supply an explicit, independently pinned synthetic
// settings fixture, never the profile or the raw settings from the archive.
fn settings() -> Value {
    if env::var_os("STUDIO_REPLAY_SETTINGS").is_none() {
        return json!({"trainingCapture":{},"shootButton":16384,"minimumConfidence":0.9,
            "maximumUncertaintyMs":5,"maximumFrameAgeMs":80,"maximumLatenessMs":5,
            "maximumShotDurationMs":5000});
    }
    let (_, raw) = verified(&path("SETTINGS"), &var("SETTINGS_SHA256"), 65_536);
    let mut source: Value = serde_json::from_slice(&raw).expect("invalid synthetic settings");
    assert!(source["synthetic"] == true && source["settings"].is_object());
    source["settings"].take()
}

#[repr(C)]
struct Image {
    width: i32,
    height: i32,
    stride: i32,
    pixels: *const u8,
    len: usize,
    mask: *const u32,
    words: usize,
    tiles: *const u8,
    tile_count: usize,
    callbacks: [usize; 3],
}
#[repr(C)]
#[derive(Default)]
struct Output {
    session: *mut c_void,
    data: *mut u8,
    len: usize,
}
const _: () = assert!(size_of::<Image>() == 88 && size_of::<Output>() == 24);
type Invoke = unsafe extern "C" fn(
    *mut c_void,
    *const c_char,
    *const u8,
    usize,
    *const Image,
    *mut Output,
) -> i32;

pub(super) struct Package {
    _dll: Library,
    _guard: File,
    invoke: Invoke,
    free: unsafe extern "C" fn(*mut u8, usize),
    close: unsafe extern "C" fn(*mut c_void),
    resolve: Resolve,
}
impl Package {
    pub(super) fn load() -> Self {
        let manifest = path("PACK").canonicalize().unwrap();
        let (_, raw) = verified(&manifest, &var("PACK_SHA256"), 16 << 20);
        let pack: Value = serde_json::from_slice(&raw).unwrap();
        let runtime = &pack["runtime"];
        assert!(runtime["factory"] == "AccessRelayNativeV2" && runtime["contractVersion"] == 38);
        let assembly = runtime["assembly"].as_str().unwrap();
        let rel = Path::new(assembly);
        assert!(
            rel.components().all(|c| matches!(c, Component::Normal(_)))
                && !assembly.contains(':')
                && rel
                    .extension()
                    .is_some_and(|s| s.eq_ignore_ascii_case("dll"))
        );
        let root = manifest.parent().unwrap();
        let dll = root.join(rel).canonicalize().unwrap();
        assert!(dll.starts_with(root));
        let digest = var("SHA256");
        let (guard, bytes) = verified(&dll, &digest, 16 << 20);
        let mut assets = pack["assets"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|a| a["path"] == assembly);
        let asset = assets.next().expect("missing companion asset");
        assert!(
            assets.next().is_none()
                && asset["kind"] == "runtime"
                && asset["bytes"] == bytes.len()
                && asset["sha256"]
                    .as_str()
                    .unwrap()
                    .eq_ignore_ascii_case(&digest)
        );
        let dll = Library::bundled(&dll).expect("loading verified companion");
        // The independently pinned DLL exports the native v2 bridge and typed resolver.
        // Both its loader reference and read lock survive all borrowed sessions.
        unsafe {
            Self {
                invoke: dll.proc(c"ar_vision_call_v2").unwrap(),
                free: dll.proc(c"ar_vision_free_v2").unwrap(),
                close: dll.proc(c"ar_vision_close_v2").unwrap(),
                resolve: dll.proc(c"ar_vision_provider_v3").unwrap(),
                _dll: dll,
                _guard: guard,
            }
        }
    }
    pub(super) fn setup(
        &self,
        dir: &Path,
        profile: &Value,
        settings: &Value,
        hz: i64,
    ) -> (Session<'_>, Value, Value) {
        fs::create_dir(dir).unwrap();
        let mut root = Session(self, ptr::null_mut()).open(
            c"$open",
            &json!({
                "profileDirectory":dir,"defaultProfileDirectory":dir,"appDirectory":dir,
                "dataDirectory":dir,"packageDirectory":dir,"ticksPerSecond":hz
            }),
        );
        let saved = root.json(c"saveProfile", &json!({"profile":profile}), None);
        let id = saved["selectedId"].as_str().unwrap();
        let mut config = json!({"id":id,"settings":settings});
        config["settings"]["pluginAssistance"] =
            root.json(c"enablePlayerAssistance", &config, None);
        let tracking =
            json!({"id":id,"settings":root.json(c"prepareAutomaticCapture",&config,None)});
        (root, config, tracking)
    }
}

pub(super) struct Session<'a>(&'a Package, *mut c_void);
impl Drop for Session<'_> {
    fn drop(&mut self) {
        if !self.1.is_null() {
            unsafe { (self.0.close)(self.1) };
        }
    }
}
struct Response<'a>(&'a Package, Output);
impl Drop for Response<'_> {
    fn drop(&mut self) {
        if !self.1.data.is_null() {
            unsafe { (self.0.free)(self.1.data, self.1.len) };
        }
        if !self.1.session.is_null() {
            unsafe { (self.0.close)(self.1.session) };
        }
    }
}
impl<'a> Session<'a> {
    fn call(&mut self, op: &CStr, input: &Value, frame: Option<&Observation<'_>>) -> Response<'a> {
        let bytes = serde_json::to_vec(input).unwrap();
        let image = frame.map(|v| {
            let r = &v.request;
            assert_eq!(v.pixels.len(), (r.stride * r.height) as usize);
            Image {
                width: r.width as i32,
                height: r.height as i32,
                stride: r.stride as i32,
                pixels: v.pixels.as_ptr(),
                len: v.pixels.len(),
                mask: ptr::null(),
                words: 0,
                tiles: ptr::null(),
                tile_count: 0,
                callbacks: [0; 3],
            }
        });
        let mut out = Response(self.0, Output::default());
        // The DLL borrows all inputs synchronously. Response owns every output
        // until it transfers the child handle or frees the JSON bytes.
        let rc = unsafe {
            (self.0.invoke)(
                self.1,
                op.as_ptr(),
                bytes.as_ptr(),
                bytes.len(),
                image.as_ref().map_or(ptr::null(), ptr::from_ref),
                &mut out.1,
            )
        };
        assert_eq!(rc, 0, "reference operation {op:?} rejected");
        out
    }
    pub(super) fn open(&mut self, op: &CStr, config: &Value) -> Self {
        let mut out = self.call(op, config, None);
        assert!(!out.1.session.is_null() && out.1.data.is_null() && out.1.len == 0);
        Self(
            self.0,
            std::mem::replace(&mut out.1.session, ptr::null_mut()),
        )
    }
    pub(super) fn json(
        &mut self,
        op: &CStr,
        input: &Value,
        frame: Option<&Observation<'_>>,
    ) -> Value {
        let out = self.call(op, input, frame);
        assert!(
            out.1.session.is_null() && !out.1.data.is_null() && (1..=64 << 20).contains(&out.1.len)
        );
        let bytes = unsafe { std::slice::from_raw_parts(out.1.data, out.1.len) };
        serde_json::from_slice(bytes).expect("invalid reference reply")
    }
    pub(super) fn provider(&mut self, config: &Value, generation: i64, kind: u32) -> Provider {
        let data = serde_json::to_vec(config).unwrap();
        // The root is exclusively borrowed for setup and belongs to this resolver.
        unsafe { Provider::open(self.0.resolve, self.1, &data, generation, kind) }
            .expect("opening Studio provider")
    }
}
