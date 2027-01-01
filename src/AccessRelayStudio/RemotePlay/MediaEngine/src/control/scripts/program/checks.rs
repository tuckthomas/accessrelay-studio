//! Exercise the production scheduler and restricted Lua 5.4 coroutine in
//! process. All controller samples and scripts are synthetic.
use super::super::{Pad, RESET, STOP_EXTERNAL, Sample, Scripts, Tick};
use serde_json::{Value, json};
use std::time::Instant;

const A: u32 = 0x1000;

fn profile(source: &str) -> Scripts {
    let config = json!({
        "enabled":true,
        "bindings":[{"control":A,"kind":6,"consume":true,"index":0}],
        "scripts":[{"source":source,"tuning":{},"signals":[],"constants":[]}],
        "plans":[],"recordings":[],"signals":[],"action":["fixture","pulse"]
    });
    let mut scripts = Scripts::decode(&serde_json::to_vec(&config).unwrap()).unwrap();
    scripts.tick(sample(0, 0));
    scripts
}

fn sample(ms: i64, buttons: u16) -> Tick {
    let pad = Pad {
        buttons,
        lx: 271,
        ..Default::default()
    };
    Tick {
        ms,
        input: Sample {
            connected: 1,
            at: ms * 10_000,
            pad,
            ..Default::default()
        },
        manual: pad,
        ..Default::default()
    }
}

#[test]
fn instruction_budget_renews_each_wait_and_a_faulted_coroutine_can_restart() {
    let mut scripts = profile(
        r#"
        if state.get('attempt') == 0 then
            state.set('attempt', 1)
            local n = 0
            for i=1,32 do
                for j=1,500 do n = n + 1 end
                output.axis_raw('RightY', n)
                wait(0)
            end
            for j=1,5000 do n = n + 1 end
            wait(4)
        end
        output.axis_raw('RightY', 73)
        wait(4)
    "#,
    );
    for ms in 1..=32 {
        let row = scripts.tick(sample(ms, if ms == 1 { A as u16 } else { 0 }));
        assert_eq!((row.control, row.failed), (A, 0));
        assert_eq!(row.pad.ry, (ms * 500) as i16);
    }
    let row = scripts.tick(sample(33, 0));
    assert_eq!((row.control, row.failed), (0, A));
    assert_eq!(row.pad, sample(33, 0).manual);
    let next = scripts.tick(sample(34, A as u16));
    assert_eq!((next.control, next.failed, next.pad.ry), (A, 0, 73));
    assert_eq!(scripts.tick(sample(38, 0)).completed, A);
}

#[test]
fn external_cancel_on_the_wake_tick_suppresses_delayed_side_effects() {
    let mut scripts = profile(
        r#"
        state.set('n',state.get('n') + 1)
        output.axis_raw('RightX',state.get('n'))
        action.trigger('fixture','pulse')
        wait_until(1000)
        shot.review_last()
        action.sound('00112233-4455-6677-8899-aabbccddeeff')
    "#,
    );
    let start = |ms| Tick {
        external: A,
        ..sample(ms, 0)
    };
    let first = scripts.tick(start(1));
    assert!(first.external && first.virtual_hold);
    assert_eq!(first.pad.rx, 1);
    let before = scripts.tick(sample(1000, 0));
    assert!(before.virtual_hold && before.external);
    assert_eq!((before.lua_us, before.gc_us), (0, 0));
    let stopped = scripts.tick(Tick {
        flags: STOP_EXTERNAL,
        ..sample(1001, 0)
    });
    assert_eq!(
        (stopped.control, stopped.completed, stopped.failed),
        (0, 0, 0)
    );
    assert!(!stopped.review && !stopped.virtual_hold && stopped.sounds.ids().is_empty());
    assert_eq!(stopped.pad, sample(1001, 0).manual);
    assert_eq!(scripts.tick(start(1002)).pad.rx, 2);
    let reset = scripts.tick(Tick {
        flags: RESET,
        ..sample(1003, 0)
    });
    assert!(!reset.virtual_hold && reset.sounds.ids().is_empty());
    assert_eq!(scripts.tick(start(1004)).pad.rx, 1);
    let done = scripts.tick(sample(2004, 0));
    assert_eq!((done.completed, done.sounds.ids().len()), (A, 1));
    assert!(done.review && !done.virtual_hold);
}

#[test]
fn absolute_wait_at_the_run_limit_fails_before_resuming() {
    let mut scripts = profile("output.button('X',true) wait_until(60000) shot.review_last()");
    assert_eq!(scripts.tick(sample(1, A as u16)).pad.buttons, 0x4000);
    assert_eq!(scripts.tick(sample(60_000, 0)).control, A);
    let row = scripts.tick(sample(60_001, 0));
    assert_eq!((row.failed, row.control), (A, 0));
    assert!(!row.review);
    assert_eq!(row.pad, sample(60_001, 0).manual);
    assert_eq!((row.lua_us, row.gc_us), (0, 0));
}

#[test]
fn restricted_state_and_memory_limits_do_not_leave_held_output() {
    let mut scripts = profile(
        r#"
        if collectgarbage or coroutine or package or loadfile or _G or pcall then
            action.unavailable()
        end
        for i=1,64 do state.set('key'..i,i) end
        state.set('key64',99)
        output.axis_raw('LeftX',state.get('key64'))
        wait(1)
        state.set('key65',1)
        wait(4)
    "#,
    );
    assert_eq!(scripts.tick(sample(1, A as u16)).pad.lx, 99);
    let row = scripts.tick(sample(2, 0));
    assert_eq!((row.failed, row.control, row.pad.lx), (A, 0, 271));

    // Finite string doubling crosses the live 8 MiB per-program allocation
    // limit in far fewer than 4,000 instructions. The next trigger is small.
    let mut scripts = profile(
        r#"
        if input.down('B') then
            action.trigger('fixture','pulse')
            output.button('X',true)
            local s = '12345678'
            for i=1,21 do s = s..s end
            wait(1)
        end
        output.axis_raw('LeftX',42)
        wait(4)
    "#,
    );
    let failed = scripts.tick(sample(1, A as u16 | 0x2000));
    assert_eq!((failed.failed, failed.control), (A, 0));
    assert_eq!(failed.pad, sample(1, 0x2000).manual);
    assert!(!failed.virtual_hold);
    scripts.tick(sample(2, 0));
    let recovered = scripts.tick(sample(3, A as u16));
    assert_eq!((recovered.failed, recovered.pad.lx), (0, 42));
}

fn distribution(mut ns: Vec<u64>) -> Value {
    if ns.is_empty() {
        return Value::Null;
    }
    ns.sort_unstable();
    let percentile = |p: usize| ns[(p * ns.len()).div_ceil(100) - 1];
    json!({
        "samples": ns.len(), "totalNs": ns.iter().sum::<u64>(),
        "p50Ns": percentile(50), "p95Ns": percentile(95),
        "p99Ns": percentile(99), "maxNs": ns.last().unwrap()
    })
}

fn measure(workload: &str, source: &str, period: usize) {
    const WARM: usize = 128;
    const SAMPLES: usize = 4096;
    let mut scripts = profile(source);
    let mut resumes = Vec::with_capacity(SAMPLES);
    let mut steps = Vec::with_capacity(SAMPLES);
    let mut awake = Vec::with_capacity(SAMPLES);
    let mut waiting = Vec::with_capacity(SAMPLES);
    let mut cycles = 0;
    let mut after_warmup = 0;
    let mut sampled_peak = 0;
    for i in 0..WARM + SAMPLES {
        let tick = sample(4 * (i as i64 + 1), if i == 0 { A as u16 } else { 0 });
        let begin = Instant::now();
        let row = scripts.tick(tick);
        let wall_ns = begin.elapsed().as_nanos() as u64;
        assert_eq!((row.control, row.failed), (A, 0), "{workload} tick {i}");
        let p = &mut scripts.scripts[0];
        let timing = p.last_resume.take();
        assert_eq!(timing.is_some(), i % period == 0);
        if i < WARM {
            if i + 1 == WARM {
                after_warmup = p.lua.used_memory();
                sampled_peak = after_warmup;
            }
            continue;
        }
        if let Some((resume, step, completed)) = timing {
            assert_eq!(row.lua_us, resume.as_micros() as u32);
            assert_eq!(row.gc_us, step.as_micros() as u32);
            resumes.push(resume.as_nanos() as u64);
            steps.push(step.as_nanos() as u64);
            awake.push(wall_ns);
            cycles += usize::from(completed);
        } else {
            assert_eq!((row.lua_us, row.gc_us), (0, 0));
            waiting.push(wall_ns);
        }
        if (i + 1) % 64 == 0 {
            sampled_peak = sampled_peak.max(p.lua.used_memory());
        }
    }
    assert_eq!(steps.len(), SAMPLES / period);
    // These are inclusive wall-clock durations. Hook + resume can include
    // automatic Lua GC. Only explicit incremental collector calls are timed
    // separately. There is no CLR, controller thread or worker queue here.
    println!(
        "{}",
        json!({
            "benchmark":"rust-lua-vm", "workload":workload, "debug":cfg!(debug_assertions),
            "warmupTicks":WARM, "measuredTicks":SAMPLES, "syntheticTickMs":4,
            "hookAndResume":distribution(resumes), "explicitGcStep":distribution(steps),
            "activeTick":distribution(awake), "waitingTick":distribution(waiting),
            "explicitStepsCompletingCycle":cycles, "luaHeapBytesAfterWarmup":after_warmup,
            "luaHeapBytesSampledPeak":sampled_peak, "heapSampleIntervalTicks":64,
            "luaHeapBytesAtEnd":scripts.scripts[0].lua.used_memory()
        })
    );
}

#[test]
#[ignore = "offline Lua timing, run a release test binary alone with --nocapture --test-threads=1"]
fn measure_lua_vm_pauses() {
    measure(
        "state",
        r#"
        while true do
            local n=state.get('n')+1
            state.set('n',n)
            output.axis_raw('RightY',n)
            wait(4)
        end
    "#,
        1,
    );
    measure(
        "temporaryTables",
        r#"
        while true do
            local rows={}
            for j=1,64 do rows[j]={j,j+1,j+2,j+3} end
            output.axis_raw('RightY',rows[64][4])
            wait(4)
        end
    "#,
        1,
    );
    measure(
        "cooperativeWait",
        "while true do output.button('X',true) wait(16) end",
        4,
    );
}
