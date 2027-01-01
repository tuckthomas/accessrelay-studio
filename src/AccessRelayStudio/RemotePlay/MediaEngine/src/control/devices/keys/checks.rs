//! Synthetic packets only. No Keyboard, window, device enumeration or listener.
use super::super::{Binding, Composition, Configuration, Reading};
use super::*;
use crate::control::{
    LT, Pad, RT,
    input::{CoPilot, Manual, Owner, Settings},
};

const KEYPAD: isize = 11;
const SWITCH: isize = 12;
const BREAK: u16 = 1;
const EXTENDED: u16 = 2;

fn buttons() -> Buttons {
    let mut state = Buttons::default();
    state.targets[0] = LT;
    state.targets[1] = 0x1000;
    state.targets[2] = RT;
    state.targets[3] = 4;
    state.targets[18] = 0x2000;
    assert!(state.select(KEYPAD, SWITCH));
    state
}

fn key(state: &mut Buttons, device: isize, key: u16, flags: u16) {
    let event = Packet {
        header: Header {
            device,
            kind: KEYBOARD,
            ..Default::default()
        },
        key,
        flags,
        ..Default::default()
    };
    state.process(&event, |_, _| {});
}

#[test]
fn assigned_keys_keep_short_taps_ignore_repeats_and_separate_both_enter_keys() {
    let mut s = buttons();
    for (id, code) in [
        (0, 0x20),
        (90, 0x20),
        (SWITCH, 0x28),
        (KEYPAD, 0x20),
        (SWITCH, 0x6a),
    ] {
        key(&mut s, id, code, 0);
    }
    assert_eq!(s.sample(), (0, 0, true, 0));
    for _ in 0..2 {
        key(&mut s, SWITCH, 0x0d, 0);
        key(&mut s, SWITCH, 0x0d, EXTENDED);
        key(&mut s, KEYPAD, 0x6a, 0);
    }
    key(&mut s, SWITCH, 0x0d, EXTENDED | BREAK);
    key(&mut s, SWITCH, 0x87, 0);
    key(&mut s, SWITCH, 0x87, BREAK);
    key(&mut s, KEYPAD, 0x6d, 0);
    key(&mut s, KEYPAD, 0x6d, BREAK);
    assert_eq!(s.sample(), (2, 6, true, RT | 0x3000));
    key(&mut s, KEYPAD, 0x6a, 0);
    assert_eq!(s.sample(), (2, 0, true, 0x1000));
    key(&mut s, KEYPAD, 0x6a, BREAK);
    key(&mut s, SWITCH, 0x0d, BREAK);
    assert_eq!(s.sample(), (0, 0, true, 0));
}

#[test]
fn editor_cancels_pending_taps_and_requires_switch_release() {
    let mut s = buttons();
    key(&mut s, SWITCH, 0x20, 0);
    key(&mut s, KEYPAD, 0x6f, 0);
    key(&mut s, KEYPAD, 0x6f, BREAK);
    s.suppress(true);
    key(&mut s, SWITCH, 0x0d, EXTENDED);
    key(&mut s, KEYPAD, 0x6b, 0);
    key(&mut s, KEYPAD, 0x6b, BREAK);
    assert_eq!(s.sample(), (0, 0, true, 0));
    s.suppress(false);
    key(&mut s, SWITCH, 0x20, 0);
    key(&mut s, SWITCH, 0x0d, EXTENDED);
    assert_eq!(s.sample(), (0, 0, true, 0));
    key(&mut s, SWITCH, 0x20, BREAK);
    key(&mut s, SWITCH, 0x20, 0);
    assert_eq!(s.sample().3, LT);
    key(&mut s, SWITCH, 0x0d, EXTENDED | BREAK);
    key(&mut s, SWITCH, 0x0d, EXTENDED);
    assert_eq!(s.sample().3, LT | RT);
}

#[test]
fn keypad_change_drops_only_its_own_edges_and_preserves_switch_blocking() {
    let mut s = buttons();
    key(&mut s, SWITCH, 0x20, 0);
    key(&mut s, KEYPAD, 0x6a, 0);
    assert!(s.select(0, SWITCH));
    assert_eq!(s.sample(), (0, 0, true, LT));
    s.suppress(true);
    s.suppress(false);
    assert!(s.select(22, SWITCH));
    key(&mut s, KEYPAD, 0x6a, 0);
    key(&mut s, SWITCH, 0x20, 0);
    assert_eq!(s.sample(), (0, 0, true, 0));
    key(&mut s, 22, 0x6a, 0);
    assert_eq!(s.sample(), (2, 2, true, 0));
}

#[test]
fn switch_reconnect_during_hold_blocks_repeated_make_until_break() {
    let mut s = buttons();
    key(&mut s, SWITCH, 0x20, 0);
    assert_eq!(s.sample().3, LT);
    assert!(!s.select(KEYPAD, SWITCH));
    assert!(s.select(KEYPAD, 0));
    assert_eq!(s.sample(), (0, 0, false, 0));
    let replacement = SWITCH + 1;
    assert!(s.select(KEYPAD, replacement));
    assert_eq!(s.sample().3, 0); // A neutral poll can precede the OS repeat.
    key(&mut s, SWITCH, 0x20, BREAK); // Stale packets must not rearm it.
    key(&mut s, replacement, 0x20, 0);
    assert_eq!(s.sample().3, 0);
    key(&mut s, replacement, 0x20, BREAK);
    key(&mut s, replacement, 0x20, 0);
    assert_eq!(s.sample().3, LT);
}

fn config() -> Configuration {
    Configuration {
        editor: 0,
        generation: 1,
        app: Default::default(),
        devices: [
            Binding {
                flags: 1,
                ..Default::default()
            },
            Binding::default(),
        ],
        owners: CoPilot::default(),
        switch_id: String::new(),
        switches: [0; 19],
    }
}

#[test]
fn consecutive_driver_taps_are_distinct_and_do_not_become_held() {
    let mut composition = Composition::default();
    let primary = Some(Reading {
        kind: 1,
        token: 7,
        ..Default::default()
    });
    let cfg = config();
    let mut poll = |at, held, pressed| {
        let frame = composition.compose(
            &cfg,
            [primary, None],
            (0, 0, false, 0),
            1,
            Some((held, pressed, false)),
            at,
        );
        (frame.raw.held, frame.raw.taps)
    };
    assert_eq!(poll(1, 0, 0), (0, 0));
    assert_eq!(poll(5, 0, 4), (0, 4));
    assert_eq!(poll(9, 0, 4), (0, 4));
    assert_eq!(poll(13, 4, 4), (4, 4));
    assert_eq!(poll(17, 4, 0), (4, 0));
    assert_eq!(poll(21, 0, 0), (0, 0));
}

#[test]
fn keypad_owns_overlapping_driver_pulses_until_one_complete_direct_press() {
    let mut state = Composition::default();
    let cfg = config();
    let primary = Some(Reading {
        kind: 1,
        token: 7,
        ..Default::default()
    });
    let mut poll = |at, key, pulse, profile| {
        let raw = state
            .compose(
                &cfg,
                [primary, None],
                (0, key, false, 0),
                1,
                Some((0, pulse, profile)),
                at,
            )
            .raw;
        (raw.held, raw.taps)
    };
    assert_eq!(poll(1, 0, 0, false), (0, 0));
    assert_eq!(poll(5, 2, 4, false), (0, 2));
    assert_eq!(poll(9, 0, 4, false), (0, 0)); // Transfer ownership only.
    assert_eq!(poll(13, 0, 4, false), (0, 4));
    assert_eq!(poll(17, 1, 0, true), (0, 1));
    assert_eq!(poll(21, 0, 4, false), (0, 4)); // Removed profile, keypad no longer maps.
}

#[test]
fn controller_replacement_cancels_sticky_state_and_requires_all_inputs_to_recenter() {
    let mut composition = Composition::default();
    let cfg = config();
    let settings = Settings {
        sticky: 0x1000,
        ..Settings::default()
    };
    let mut manual = Manual::default();
    let mut poll = |at, token, buttons, paddles, lx| {
        let primary = Reading {
            kind: 1,
            token,
            paddles,
            pad: Pad {
                buttons,
                lx,
                ..Default::default()
            },
        };
        let raw = composition
            .compose(&cfg, [Some(primary), None], (0, 0, false, 0), 1, None, at)
            .raw;
        (raw.taps, manual.sample(raw, &settings, 1000, false))
    };
    let neutral = Some(Pad::default());
    assert_eq!(poll(1, 1, 0, 0, 0).1, neutral);
    assert_eq!(poll(5, 1, 0x1000, 2, 0).1.unwrap().buttons, 0x1000);
    assert_eq!(poll(9, 2, 0x1000, 2, 0), (0, None));
    assert_eq!(poll(13, 2, 0, 2, 0), (0, None));
    assert_eq!(poll(17, 2, 0, 0, -20_000), (0, None));
    assert_eq!(poll(21, 2, 0, 0, 0), (0, neutral));
    assert_eq!(poll(25, 2, 0, 2, 0), (2, neutral));
}

// Match the authority and disconnect examples from CoPilotVerification.cs.
#[test]
fn copilot_permissions_follow_physical_owners_across_disconnect() {
    let a = Pad {
        buttons: 0x1001,
        lt: 90,
        rt: 80,
        lx: 10000,
        ly: -12000,
        rx: 22000,
        ry: 0,
    };
    let b = Pad {
        buttons: 0x3002,
        lt: 40,
        rt: 200,
        lx: 24000,
        ly: 0,
        rx: -14000,
        ry: 15000,
    };
    let both = CoPilot {
        left: Owner::Primary,
        right: Owner::Companion,
        triggers: Owner::Strongest,
        ..Default::default()
    };
    assert_eq!(
        both.merge(Some(a), Some(b)),
        Pad {
            buttons: 0x3000,
            rt: 200,
            rx: b.rx,
            ry: b.ry,
            ..a
        }
    );
    assert_eq!(both.merge(Some(a), None), Pad { rx: 0, ry: 0, ..a });
    assert_eq!(both.merge(None, Some(b)), Pad { lx: 0, ly: 0, ..b });
    assert!(both.merge(None, None).neutral());
    let owned = CoPilot {
        left: Owner::Strongest,
        right: Owner::Primary,
        triggers: Owner::Companion,
        primary_only: 0x2000,
        companion_only: 0x1000,
    };
    assert_eq!(
        owned.merge(
            Some(a),
            Some(Pad {
                buttons: 0x2000,
                ..b
            })
        ),
        Pad {
            buttons: 1,
            lt: b.lt,
            rt: b.rt,
            lx: b.lx,
            ly: b.ly,
            ..a
        }
    );
    assert_eq!(
        owned.merge(Some(a), None),
        Pad {
            buttons: 1,
            lt: 0,
            rt: 0,
            ..a
        }
    );
    assert_eq!(
        owned.merge(None, Some(b)),
        Pad {
            buttons: 0x1002,
            rx: 0,
            ry: 0,
            ..b
        }
    );
    let extreme = Pad {
        lx: i16::MIN,
        ly: i16::MIN,
        ..a
    };
    assert_eq!(owned.merge(Some(extreme), Some(b)).lx, i16::MIN);
}
