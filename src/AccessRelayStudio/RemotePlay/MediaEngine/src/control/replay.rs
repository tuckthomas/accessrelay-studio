//! The replay ABI has no handles to output devices, channels, or the live session.
use super::{
    Pad,
    input::Sample,
    scheduler::{Arbiter, Config, Delay, Prediction},
};
use crate::abi::{AR_ERR_INVALID_ARG, ffi_guard};
use std::slice;

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct ReplayInput {
    pub now: i64,
    pub action: u32,
    pub flags: u32,
    pub sample: Sample,
    pub composed: Pad,
    pub prediction: Prediction,
}
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct ReplayOutput {
    pub pad: Pad,
    pub changed: u32,
    pub token: u64,
    pub deadline: i64,
    pub anchor: i64,
    pub accepted: u64,
    pub rejected: u64,
    pub missed: u64,
    pub cancelled: u64,
}

#[cfg(test)]
fn replay(
    cfg: Config,
    events: &[ReplayInput],
    out: &mut [ReplayOutput],
) -> Result<(), (i32, String)> {
    replay_with(cfg, super::variation::Motion::fixed(), events, out)
}
fn replay_with(
    cfg: Config,
    motion: super::variation::Motion,
    events: &[ReplayInput],
    out: &mut [ReplayOutput],
) -> Result<(), (i32, String)> {
    let mut arb = Arbiter::configured(cfg, motion)
        .ok_or_else(|| (AR_ERR_INVALID_ARG, "invalid replay configuration".into()))?;
    let mut last = 0;
    let mut device = None;
    for (event, row) in events.iter().zip(out) {
        if event.now < last
            || event.now <= 0
            || event.now > i64::MAX - cfg.frequency * 60
            || event.flags & !7 != 0
        {
            return Err((AR_ERR_INVALID_ARG, "invalid monotonic event".into()));
        }
        last = event.now;
        let changed = match event.action {
            0 => {
                if device
                    .replace(event.sample.device_epoch)
                    .is_some_and(|old| old != event.sample.device_epoch)
                {
                    arb.arm(false);
                }
                arb.sample(
                    event.sample,
                    event.composed,
                    event.sample.connected == 1 && event.flags & 1 != 0,
                    event.flags & 2 != 0,
                    event.now,
                    Delay::default(),
                );
                true
            }
            1 => arb.submit(event.prediction, event.now, Delay::default()),
            2 => arb.advance(event.now),
            3 => {
                arb.submitted(event.composed, event.now, event.flags & 4 != 0);
                false
            }
            4 => {
                arb.arm(false);
                false
            }
            5 => {
                arb.arm(true);
                false
            }
            _ => return Err((AR_ERR_INVALID_ARG, "unknown replay event".into())),
        };
        *row = ReplayOutput {
            pad: arb.output(),
            changed: changed as u32,
            token: arb.token(),
            deadline: arb.deadline().unwrap_or(0),
            anchor: arb.anchor().unwrap_or(0),
            accepted: arb.accepted,
            rejected: arb.rejected,
            missed: arb.missed,
            cancelled: arb.cancelled,
        };
    }
    Ok(())
}

/// # Safety
/// The three buffers must be initialized, disjoint, aligned and valid for the indicated sizes.
/// The output slice is owned by the caller and cannot be accessed concurrently.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ar_controller_replay_v2(
    config: *const Config,
    config_size: usize,
    input: *const ReplayInput,
    input_size: usize,
    output: *mut ReplayOutput,
    output_size: usize,
    count: usize,
    variation: *const u8,
    length: usize,
    seed: u64,
) -> i32 {
    ffi_guard(|| {
        if config.is_null()
            || input.is_null()
            || output.is_null()
            || !config.is_aligned()
            || !input.is_aligned()
            || !output.is_aligned()
            || !(1..=1_000_000).contains(&count)
            || config_size != size_of::<Config>()
            || input_size != size_of::<ReplayInput>()
            || output_size != size_of::<ReplayOutput>()
        {
            return Err((AR_ERR_INVALID_ARG, "invalid replay layout".into()));
        }
        unsafe {
            let motion = super::variation::Motion::read(&*config, variation, length, seed)
                .ok_or_else(|| (AR_ERR_INVALID_ARG, "invalid stroke settings".into()))?;
            replay_with(
                *config,
                motion,
                slice::from_raw_parts(input, count),
                slice::from_raw_parts_mut(output, count),
            )
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    pub(super) fn sequence() -> [ReplayInput; 6] {
        let pad = Pad {
            buttons: 0x4000,
            ..Default::default()
        };
        let sample = Sample {
            at: 10,
            connected: 1,
            ..Default::default()
        };
        let neutral = ReplayInput {
            now: 10,
            flags: 1,
            sample,
            ..Default::default()
        };
        let down = ReplayInput {
            now: 20,
            composed: pad,
            sample: Sample {
                at: 20,
                pad,
                ..sample
            },
            ..neutral
        };
        let prediction = Prediction {
            generation: 1,
            token: 1,
            sequence: 1,
            capture: 21,
            completed: 22,
            release_ms: 15.0,
            confidence: 1.0,
            flags: 1,
            ..Default::default()
        };
        [
            ReplayInput {
                now: 1,
                action: 5,
                ..Default::default()
            },
            neutral,
            down,
            ReplayInput {
                now: 22,
                action: 1,
                prediction,
                ..Default::default()
            },
            ReplayInput {
                now: 36,
                action: 2,
                ..Default::default()
            },
            ReplayInput {
                now: 37,
                sample: Sample {
                    at: 37,
                    ..down.sample
                },
                ..down
            },
        ]
    }
    #[test]
    fn one_release_and_latch_until_up() {
        let mut out = [ReplayOutput::default(); 6];
        replay(
            Config {
                frequency: 1000,
                ..Default::default()
            },
            &sequence(),
            &mut out,
        )
        .unwrap();
        assert_eq!(out[3].deadline, 36);
        assert_eq!(out[4].changed, 1);
        assert!(out[4].pad.neutral() && out[5].pad.neutral());
        assert_eq!(out[5].token, 0);
    }
    #[test]
    fn late_wake_does_not_release_and_stale_prediction_is_ignored() {
        let mut events = sequence();
        let mut out = [ReplayOutput::default(); 6];
        events[4].now = 43;
        events[5].now = 44;
        let cfg = Config {
            frequency: 1000,
            ..Default::default()
        };
        replay(cfg, &events, &mut out).unwrap();
        assert_eq!(out[4].missed, 1);
        assert_eq!(out[4].pad.buttons, 0x4000);
        events[3].prediction.generation = 2;
        replay(cfg, &events, &mut out).unwrap();
        assert_eq!(out[3].rejected, 1);
        assert_eq!(out[3].deadline, 0);
    }
}

#[cfg(test)]
mod ownership {
    use super::*;
    use super::tests::sequence;

    #[test]
    fn stop_failed_handoff_and_device_replacement_retire_the_pending_wake() {
        let cfg = Config { frequency: 1000, ..Default::default() };
        for action in [4, 3, 0] {
            let mut events = sequence();
            events[4] = ReplayInput {
                now: 24,
                action,
                flags: u32::from(action == 0),
                sample: Sample { at: 24, connected: 1, device_epoch: 2, ..Default::default() },
                ..Default::default()
            };
            events[5] = ReplayInput { now: 36, action: 2, ..Default::default() };
            let mut rows = [ReplayOutput::default(); 6];
            replay(cfg, &events, &mut rows).unwrap();
            assert_eq!(rows[3].deadline, 36);
            for row in &rows[4..] {
                assert!(row.pad.neutral());
                assert_eq!((row.token, row.deadline, row.cancelled), (0, 0, 1));
            }
            assert_eq!((rows[5].changed, rows[5].missed), (0, 0));
        }
    }

    #[test]
    fn physical_release_cannot_restart_a_cancelled_stick_transition() {
        let cfg = Config {
            frequency: 1000,
            kind: 1,
            curve: 1,
            duration_ms: 40.,
            ..Default::default()
        };
        // Test a pending down ramp and the first report of the stroke itself.
        for wake in [24, 41] {
            let mut events = sequence();
            events[2].sample.at = 19; // Edge precedes the first output poll.
            events[3].prediction.release_ms = 40.;
            events[4].now = wake;
            events[5] = ReplayInput {
                now: wake + 1,
                sample: Sample {
                    at: wake + 1,
                    connected: 1,
                    ..Default::default()
                },
                flags: 1,
                ..Default::default()
            };
            let mut rows = [ReplayOutput::default(); 6];
            replay(cfg, &events, &mut rows).unwrap();
            assert_eq!((rows[2].pad.ry, rows[2].deadline), (0, 22));
            assert_eq!((rows[3].accepted, rows[3].anchor), (1, 61));
            assert!(rows[4].pad.ry < 0);
            let released = rows[5];
            assert!(released.pad.neutral());
            assert_eq!(
                (released.token, released.deadline, released.cancelled),
                (0, 0, 1)
            );
        }
    }

    #[test]
    fn invalid_clock_order_event_and_flags_cannot_enter_the_scheduler() {
        let mut rows = [ReplayOutput::default(); 6];
        for bad in [
            ReplayInput { now: 19, ..Default::default() },
            ReplayInput { now: 22, flags: 8, ..Default::default() },
            ReplayInput { now: 22, action: 6, ..Default::default() },
            ReplayInput { now: i64::MAX, ..Default::default() },
        ] {
            let mut events = sequence();
            events[3] = bad;
            let error = replay(Config::default(), &events, &mut rows).unwrap_err();
            assert_eq!(error.0, AR_ERR_INVALID_ARG);
        }
    }
}

#[cfg(test)]
mod accessibility {
    use super::*;
    use crate::control::{
        LT,
        input::{CoPilot, Manual, Navigation, Owner, Settings, SwitchAction},
    };

    const A: u16 = 0x1000;
    const B: u16 = 0x2000;
    const X: u16 = 0x4000;

    fn sample(at: i64, pad: Pad) -> Sample {
        Sample { at, pad, connected: 1, device_epoch: 1, ..Default::default() }
    }

    #[test]
    fn sticky_and_smoothing_reset_on_suppression_and_reconnect() {
        let cfg = Settings {
            sticky: u32::from(A) | LT,
            reserved: u32::from(X),
            smoothing_ms: [100.0; 2],
            ..Default::default()
        };
        let mut manual = Manual::default();
        let neutral = Pad::default();
        let held = Pad { buttons: A | X, lt: 30, rx: i16::MAX, ..neutral };
        assert_eq!(manual.sample(sample(1, neutral), &cfg, 1000, false), Some(neutral));
        let pressed = manual.sample(sample(11, held), &cfg, 1000, false).unwrap();
        assert_eq!((pressed.buttons, pressed.lt), (A, 255));
        assert!((1..i16::MAX).contains(&pressed.rx));
        let centered = Pad { rx: 100, ..neutral };
        let latched = Pad { buttons: A, lt: 255, ..neutral };
        assert_eq!(manual.sample(sample(15, centered), &cfg, 1000, false), Some(latched));
        // While the menu owns input, gameplay and old smoothing history must disappear.
        assert_eq!(manual.sample(sample(20, held), &cfg, 1000, true), None);
        assert_eq!(manual.sample(sample(24, held), &cfg, 1000, false), None);
        assert_eq!(manual.sample(sample(28, neutral), &cfg, 1000, false), Some(neutral));
        let pressed_again = manual.sample(sample(38, held), &cfg, 1000, false).unwrap();
        assert_eq!(pressed_again, pressed);
        for (at, pad, expected) in [(42, held, None), (46, neutral, Some(neutral))] {
            let next = Sample { device_epoch: 2, ..sample(at, pad) };
            assert_eq!(manual.sample(next, &cfg, 1000, false), expected);
        }
    }

    #[test]
    fn navigation_requires_fresh_edges_and_bounds_history_per_generation() {
        let mut nav = Navigation::new(Some(8), u32::from(A), 50).unwrap();
        let first = nav.generation;
        let press = |nav: &mut Navigation, ms, buttons| {
            nav.sample(sample(ms, Pad { buttons, ..Default::default() }), ms);
        };
        press(&mut nav, 1, A); // Held while entering navigation.
        press(&mut nav, 2, 0);
        press(&mut nav, 5, 8);
        press(&mut nav, 6, 0);
        press(&mut nav, 10, 8); // A bounce on Step cannot debounce Activate.
        press(&mut nav, 11, 0);
        press(&mut nav, 12, A);
        press(&mut nav, 14, 0);
        press(&mut nav, 60, A | 8); // Ambiguous simultaneous edge.
        assert_eq!(nav.events.len(), 2);
        assert_eq!(nav.events[0].action, SwitchAction::Step);
        assert_eq!(nav.events[1].action, SwitchAction::Activate);
        nav.reset();
        press(&mut nav, 61, A);
        assert!(nav.generation > first && nav.events.is_empty());
        for i in 0..35 {
            press(&mut nav, 99 + 50 * i, 0);
            press(&mut nav, 100 + 50 * i, A);
        }
        assert_eq!(nav.events.len(), 32);
        assert_eq!((nav.events[0].sequence, nav.events[31].sequence), (4, 35));
        assert!(nav.events.iter().all(|e| e.generation == nav.generation));
    }

    #[test]
    fn copilot_retains_shared_buttons_and_obeys_axis_and_trigger_ownership() {
        let merge = CoPilot {
            primary_only: B,
            companion_only: X,
            left: Owner::Strongest,
            right: Owner::Companion,
            triggers: Owner::Strongest,
        };
        let primary = Pad { buttons: A | X | 1, lx: 24000, ly: -100, rx: -20000, lt: 230, rt: 50, ..Default::default() };
        let companion = Pad { buttons: A | B | 2, ly: 23000, ry: 12000, lt: 10, rt: 180, ..Default::default() };
        let together = merge.merge(Some(primary), Some(companion));
        assert_eq!(together, Pad { buttons: A, lx: 24000, ly: -100, rx: 0, ry: 12000, lt: 230, rt: 180 });
        let remaining = merge.merge(Some(primary), None);
        assert_eq!(remaining, Pad { buttons: A | 1, rx: 0, ..primary });
    }
}

#[cfg(test)]
mod movement {
    use super::*;
    use crate::{
        control::{
            LT,
            bus::Port,
            input::{Intent, MotionMode, Movement, Settings},
        },
        motion_v1::{ACTIVE, Decision, HOLD, OFFLINE, PILOT, RIGHT, TRIGGER},
    };
    use std::sync::{Arc, atomic::Ordering::Release};

    // An isolated Port supplies policy validity and cancellation state only.
    // No reader, route, policy worker or controller thread is started.
    struct Fixture {
        motion: Movement,
        arbiter: Arbiter,
        port: Arc<Port>,
    }

    impl Fixture {
        fn new(mode: MotionMode) -> Self {
            let (port, _commands) = Port::create(1).unwrap();
            port.policy_until.store(i64::MAX, Release);
            let mut arbiter = Arbiter::new(Config { frequency: 1000, ..Default::default() }).unwrap();
            arbiter.arm(true);
            let mut motion = Movement::default();
            motion.start(mode, 1);
            Self { motion, arbiter, port }
        }

        fn poll(&mut self, at: i64, mut raw: Sample) -> Pad {
            raw.at = at;
            self.motion.apply(
                raw, raw.pad, &Settings::default(), at, 1000, true, false, true, true,
                &self.arbiter, &self.port,
            )
        }

        fn publish(&mut self, capture: i64, roles: u32, flags: u32) {
            let decision = Decision {
                owner: self.motion.owner().unwrap(),
                capture,
                flags,
                x: 0.5,
                y: -1.0,
                ..Default::default()
            };
            assert!(self.motion.publish(Intent::new(&decision, roles), capture));
        }
    }

    fn connected(pad: Pad) -> Sample {
        Sample { connected: 1, pad, ..Default::default() }
    }

    #[test]
    fn movement_requires_a_new_hold_after_manual_override_or_stale_pose() {
        let mut f = Fixture::new(MotionMode::Hold {
            control: 1 << 18,
            right: false,
            allow_manual: false,
            pulses: false,
        });
        let idle = Pad { buttons: 0x1000, lt: 13, rt: 87, rx: 101, ry: -400, ..Default::default() };
        let held = Sample { held: 1, ..connected(idle) };
        assert_eq!(f.poll(2, held), idle);
        assert!(f.motion.owner().is_none());
        f.poll(3, connected(idle));
        f.poll(4, held);
        let first = f.motion.owner().unwrap();
        f.publish(6, HOLD, ACTIVE);
        assert_eq!(f.poll(7, held), Pad { lx: 16384, ly: -32767, ..idle });
        let steering = Pad { lx: -23000, ..idle };
        assert_eq!(f.poll(8, Sample { pad: steering, ..held }), steering);
        assert_eq!(f.poll(9, held), idle);
        assert!(f.motion.owner().is_none());
        f.poll(10, connected(idle));
        f.poll(11, held);
        assert_ne!(f.motion.owner(), Some(first));
        f.publish(12, HOLD, ACTIVE);
        assert_eq!(f.poll(212, held).lx, 16384);
        assert_eq!(f.poll(213, held), idle);
        assert!(f.motion.owner().is_none());
    }

    #[test]
    fn right_stick_recenter_requires_new_evidence_and_release_drops_aim() {
        let mut f = Fixture::new(MotionMode::Hold {
            control: LT,
            right: true,
            allow_manual: false,
            pulses: false,
        });
        let walk = Pad { buttons: 0x1000, lt: 200, rt: 155, lx: -21000, ly: 17000, ..Default::default() };
        let free = Pad { lt: 0, ..walk };
        let aimed = Pad { rx: 16384, ry: -32767, ..walk };
        f.poll(2, connected(free));
        assert_eq!(f.poll(3, connected(walk)), walk);
        f.publish(4, HOLD | RIGHT, ACTIVE);
        assert_eq!(f.poll(5, connected(walk)), aimed);
        let manual = Pad { ry: 26000, ..walk };
        assert_eq!(f.poll(6, connected(manual)), manual);
        assert_eq!(f.poll(7, connected(walk)), walk);
        f.publish(8, HOLD | RIGHT, ACTIVE);
        assert_eq!(f.poll(9, connected(walk)), aimed);
        assert_eq!(f.poll(10, connected(free)), free);
        assert!(f.motion.owner().is_none());
    }

    #[test]
    fn physical_takeover_stops_pilot_and_virtual_trigger_on_every_input_channel() {
        let neutral = connected(Pad::default());
        for manual in [
            connected(Pad { lx: -20000, ..Default::default() }),
            connected(Pad { ry: -20000, ..Default::default() }),
            connected(Pad { buttons: 0x2000, ..Default::default() }),
            connected(Pad { lt: 128, ..Default::default() }),
            connected(Pad { rt: 128, ..Default::default() }),
            Sample { held: 1, ..neutral },
            Sample { taps: 8, ..neutral },
        ] {
            let mut f = Fixture::new(MotionMode::Offline { wireless_remote: true });
            f.publish(5, PILOT, ACTIVE | OFFLINE);
            assert_eq!(f.poll(10, neutral).lx, 16384);
            f.publish(12, PILOT, OFFLINE | TRIGGER);
            assert!(f.poll(13, Sample::default()).neutral());
            assert!(f.motion.virtual_hold());
            assert_eq!(f.poll(15, manual), manual.pad);
            assert!(!f.motion.configured() && !f.motion.virtual_hold());
        }
    }

    #[test]
    fn stale_pilot_neutralizes_before_timeout_and_non_wireless_disconnect_stops() {
        let neutral = connected(Pad::default());
        let mut f = Fixture::new(MotionMode::Offline { wireless_remote: false });
        f.publish(5, PILOT, ACTIVE | OFFLINE);
        assert_eq!(f.poll(10, neutral).lx, 16384);
        assert!(f.poll(206, neutral).neutral() && f.motion.configured());
        assert!(f.poll(2006, neutral).neutral() && !f.motion.configured());
        f.motion.start(MotionMode::Offline { wireless_remote: false }, 2100);
        f.publish(2101, PILOT, ACTIVE | OFFLINE);
        assert_eq!(f.poll(2102, neutral).lx, 16384);
        assert!(f.poll(2103, Sample::default()).neutral() && !f.motion.configured());
    }
}
