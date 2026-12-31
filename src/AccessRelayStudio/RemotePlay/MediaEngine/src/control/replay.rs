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
    fn sequence() -> [ReplayInput; 6] {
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
