//! Use the actual Studio reader with callbacks from the current test binary.
//! Only the opt-in paired replay opens a verified external provider.
use super::*;

#[path = "paired/mod.rs"]
mod paired;

#[derive(Clone, Copy)]
enum Change {
    None,
    Sequence,
    Timestamp,
    Token,
    Capacity,
    Decision,
    StaleOnce,
}

unsafe extern "C" fn open(
    root: *mut c_void,
    _: *const u8,
    _: usize,
    _: i64,
    _: u32,
    out: *mut *mut c_void,
) -> i32 {
    // Copy the setup value. Only the owned handle survives this call.
    let change = unsafe { *root.cast::<Change>() };
    unsafe { out.write(Box::into_raw(Box::new(change)).cast()) };
    0
}
unsafe extern "C" fn close(handle: *mut c_void) {
    drop(unsafe { Box::from_raw(handle.cast::<Change>()) });
}
unsafe extern "C" fn observe(
    handle: *mut c_void,
    request: *const Request,
    out: *mut Reply,
    buffers: *const Buffers,
) -> i32 {
    let change = unsafe { &mut *handle.cast::<Change>() };
    let request = unsafe { &*request };
    let mut reply = Reply::for_request(request);
    match *change {
        Change::Sequence => reply.sequence -= 1,
        Change::Timestamp => reply.capture -= 1,
        Change::Token => reply.token -= 1,
        Change::StaleOnce => {
            *change = Change::None;
            return STALE;
        }
        Change::Capacity => {
            // Misreport lengths without writing beyond the supplied buffers.
            let buffers = unsafe { &*buffers };
            if request.op == SCENE {
                reply.count = buffers.track_capacity as u32 + 1;
            } else {
                reply.vertices = buffers.polygon_capacity as u32 + 1;
            }
        }
        _ => {}
    }
    unsafe { out.write(reply) };
    0
}
unsafe extern "C" fn policy(
    handle: *mut c_void,
    input: *const PolicyInput,
    out: *mut PolicyResult,
    _: *mut u8,
    capacity: usize,
) -> i32 {
    let input = unsafe { &*input };
    let mut reply = PolicyResult {
        generation: input.generation,
        sequence: input.sequence,
        token: input.token,
        decision: input.decision,
        bytes: capacity,
        ..Default::default()
    };
    match unsafe { *handle.cast::<Change>() } {
        Change::Sequence => reply.sequence -= 1,
        Change::Token => reply.token -= 1,
        Change::Decision => reply.decision -= 1,
        Change::Capacity => reply.bytes += 1,
        _ => {}
    }
    unsafe { out.write(reply) };
    0
}
unsafe extern "C" fn resolve(_: *const Layout, _: usize, out: *mut Api) -> i32 {
    let api = Api {
        layout: Layout::CURRENT,
        capabilities: PREDICT | GAP | RESET | TRACK | SEARCH | PLAN | SCENE | POLICY,
        open: Some(open),
        call: Some(observe),
        policy: Some(policy),
        close: Some(close),
        ..Default::default()
    };
    unsafe { out.write(api) };
    0
}

const CONFIG: &[u8] = br#"{"engine":{"actionKey":"fixture"}}"#;
fn reader(kind: u32, mut change: Change) -> Provider {
    // The setup pointer is valid for open. Each handle then owns its state.
    unsafe { Provider::open(resolve, ptr::from_mut(&mut change).cast(), CONFIG, 7, kind) }.unwrap()
}
fn sample(op: u32) -> Observation<'static> {
    let mut sample = Observation::new(Request {
        op,
        generation: 7,
        sequence: 12,
        capture: 300,
        width: 1,
        height: 1,
        source_width: 1,
        source_height: 1,
        stride: 4,
        region: Region::FULL,
        pose_token: 8,
        pose_capture: 299,
        context: Context {
            flags: HAS_POSE,
            token: 8,
            ..Default::default()
        },
        ..Default::default()
    });
    sample.pixels = &[0; 4];
    sample
}

#[test]
fn bad_echo_stops_only_the_offending_handle() {
    let frame = sample(PREDICT);
    let mut other = reader(PREDICT, Change::StaleOnce);
    assert_eq!(other.observe(&frame).err(), Some(STALE));
    for change in [Change::Sequence, Change::Timestamp, Change::Token] {
        let mut damaged = reader(PREDICT, change);
        assert_eq!(damaged.observe(&frame).err(), Some(STALE));
        assert_eq!(damaged.observe(&frame).err(), Some(FAULT));
        // A provider reporting a stale input may recover. A successful call
        // with an invalid echo must fail closed even for the same generation.
        let reply = other.observe(&frame).unwrap().reply;
        assert_eq!((reply.sequence, reply.capture, reply.token), (12, 300, 8));
    }
}

#[test]
fn oversized_track_and_polygon_counts_are_rejected_before_slicing() {
    for op in [SCENE, TRACK] {
        let mut reader = reader(op, Change::Capacity);
        let frame = sample(op);
        assert_eq!(reader.observe(&frame).err(), Some(CAPACITY));
        assert_eq!(reader.observe(&frame).err(), Some(FAULT));
    }
}

#[test]
fn commit_echo_and_record_limits_are_checked_per_handle() {
    let input = PolicyInput {
        op: COMMIT,
        token: 18,
        decision: 32,
        completed: 100,
        ..Default::default()
    };
    let mut record = vec![0; MAX_RECORD];
    let mut other = reader(POLICY, Change::None);
    assert!(other.keyed);
    let short = &mut record[..MAX_RECORD - 1];
    assert_eq!(other.policy(input, &[], &[], short).err(), Some(CAPACITY));
    for (index, (change, error)) in [
        (Change::Sequence, STALE),
        (Change::Token, STALE),
        (Change::Decision, INVALID),
        (Change::Capacity, INVALID),
    ]
    .into_iter()
    .enumerate()
    {
        let mut damaged = reader(POLICY, change);
        assert_eq!(damaged.policy(input, &[], &[], &mut record).err(), Some(error));
        assert_eq!(damaged.policy(input, &[], &[], &mut record).err(), Some(INCOMPATIBLE));
        let result = other.policy(input, &[], &[], &mut record).unwrap();
        assert_eq!(result.sequence, index as i64 + 1);
        assert_eq!((result.generation, result.token, result.decision), (7, 18, 32));
        assert_eq!(result.bytes, MAX_RECORD);
    }
}

#[test]
fn missing_policy_key_and_old_layout_cannot_open_a_handle() {
    unsafe extern "C" fn old(layout: *const Layout, size: usize, out: *mut Api) -> i32 {
        unsafe {
            resolve(layout, size, out);
            (*out).layout.version -= 1;
        }
        0
    }
    let mut change = Change::None;
    let root = ptr::from_mut(&mut change).cast();
    for config in [
        b"".as_slice(),
        b"{}",
        br#"{"engine":{}}"#,
        br#"{"engine":{"actionKey":null}}"#,
    ] {
        let result = unsafe { Provider::open(resolve, root, config, 7, POLICY) };
        assert_eq!(result.err(), Some(INVALID));
    }
    let result = unsafe { Provider::open(old, root, CONFIG, 7, POLICY) };
    assert_eq!(result.err(), Some(INCOMPATIBLE));
}
