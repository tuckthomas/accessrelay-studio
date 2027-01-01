use super::*;
use std::time::Instant;

fn context(c: &Value) -> (Context, Vec<Poll>) {
    let t = &c["triggerSample"];
    let p = &c["physical"];
    assert!(
        c.is_object() && c["pose"].is_null(),
        "unsupported archived prediction input"
    );
    let i = |v: &Value| if v.is_null() { 0 } else { v.as_i64().unwrap() };
    let n = |v: &Value| {
        if v.is_null() {
            0.0
        } else {
            v.as_f64().unwrap()
        }
    };
    let mut flags = 0;
    for (mask, present) in [
        (ARMED, c["armed"] == true),
        (CONNECTED, p.is_object()),
        (VIRTUAL, c["virtualTriggerHeld"] == true),
        (HAS_PTS, c["sourcePtsNs"].is_number()),
        (HAS_LEAD, c["minimumStrokeLeadMs"].is_number()),
    ] {
        if present {
            flags |= mask;
        }
    }
    let polls = &t["movementHistory"];
    assert!(polls.is_null() || polls.as_array().is_some_and(|v| v.len() <= MAX_POLLS));
    let history = polls
        .as_array()
        .into_iter()
        .flatten()
        .map(|h| Poll {
            at: i(&h["timestamp"]),
            x: i(&h["composedLeftX"]).try_into().unwrap(),
            y: i(&h["composedLeftY"]).try_into().unwrap(),
            lt: i(&h["composedLeftTrigger"]).try_into().unwrap(),
            rt: i(&h["composedRightTrigger"]).try_into().unwrap(),
            reserved: 0,
        })
        .collect();
    (
        Context {
            input: i(&c["inputTimestamp"]),
            token: i(&c["shotToken"]),
            started: i(&c["shotStartedTimestamp"]),
            held_since: i(&c["holdStartedTimestamp"]),
            anchor: i(&c["strokeAnchorTimestamp"]),
            pts_ns: i(&c["sourcePtsNs"]),
            trigger_at: i(&t["timestamp"]),
            minimum_lead_ms: n(&c["minimumStrokeLeadMs"]),
            adjustment_ms: n(&c["streamDelayAdjustmentMs"]),
            uncertainty_ms: n(&c["streamUncertaintyMs"]),
            flags,
            assigned: i(&c["assignedTriggerMask"]).try_into().unwrap(),
            buttons: i(&p["buttons"]).try_into().unwrap(),
            lt: i(&p["leftTrigger"]).try_into().unwrap(),
            rt: i(&p["rightTrigger"]).try_into().unwrap(),
            lx: i(&p["leftX"]).try_into().unwrap(),
            ly: i(&p["leftY"]).try_into().unwrap(),
            rx: i(&p["rightX"]).try_into().unwrap(),
            ry: i(&p["rightY"]).try_into().unwrap(),
            paddles: i(&c["heldPaddles"]).try_into().unwrap(),
            trigger_lx: i(&t["composedLeftX"]).try_into().unwrap(),
            trigger_ly: i(&t["composedLeftY"]).try_into().unwrap(),
            trigger_raw_lx: i(&t["leftX"]).try_into().unwrap(),
            trigger_raw_ly: i(&t["leftY"]).try_into().unwrap(),
        },
        history,
    )
}

fn focus(f: Focus) -> Value {
    json!({"region":rect(f.region),"untilTicks":f.until,
        "subject":(f.has_subject==1).then(||point(f.subject))})
}

// Live clocks can change a printed millisecond value. Text, percentages,
// units and the number of timing fields must still agree.
fn same_reason(old: &str, typed: &str) -> bool {
    fn parts(value: &str) -> impl Iterator<Item = (&str, bool)> {
        value.split_inclusive(" ms").map(|part| {
            if let Some((text, number)) = part.strip_suffix(" ms").and_then(|v| v.rsplit_once(' '))
                && number.parse::<f64>().is_ok_and(f64::is_finite)
            {
                (text, true)
            } else {
                (part, false)
            }
        })
    }
    parts(old).eq(parts(typed))
}

#[test]
fn reasons_only_allow_numeric_millisecond_deltas() {
    let a = "At 70%, 3.14 ms exceeds 2 ms.";
    assert!(same_reason(a, "At 70%, 3.18 ms exceeds 2.4 ms."));
    assert!(!same_reason(a, "At 71%, 3.18 ms exceeds 2.4 ms."));
    assert!(!same_reason(a, "At 70%, 3.18 ms meets 2.4 ms."));
    assert!(!same_reason(a, "At 70%, 3.18 ms exceeds 2.4 s."));
    assert!(!same_reason(a, "At 70%, NaN ms exceeds 2.4 ms."));
}

impl Replay<'_> {
    pub(super) fn predict(&mut self, f: &clips::Frame<'_>) {
        let r = f.request;
        let mut input = json!({"sequence":r.sequence,"captureTicks":r.capture,
            "generation":f.row["sourceGeneration"],"context":f.row["physicalContext"]});
        let (context, history) = context(&input["context"]);
        let mut obs = Observation::new(Request {
            op: PREDICT,
            context,
            pose_token: context.token,
            ..r
        });
        obs.pixels = f.pixels;
        obs.history = &history;
        let start = Instant::now();
        let old = self.predictor.old.json(c"observe", &input, Some(&obs));
        self.timing.reference_json_roundtrip_ms += start.elapsed().as_secs_f64() * 1000.;
        let start = Instant::now();
        let result = self
            .predictor
            .live
            .observe(&obs)
            .expect("prediction rejected")
            .reply;
        self.timing.studio_observe_ms += start.elapsed().as_secs_f64() * 1000.;
        let e = &result.estimate;
        let has = |flag| result.flags & flag != 0;
        compare(
            &old,
            &json!({
                "sequence":result.sequence,"captureTimestamp":result.capture,
                "captureWidth":r.width,"captureHeight":r.height,
                "acquired":has(ACQUIRED),"invalidateAttempt":has(INVALIDATE),
                "withdrawPendingForecast":has(WITHDRAW),"continueCommittedAction":has(CONTINUE),
                "canArm":has(CAN_ARM),"poseDetectionEnabled":has(POSE_ENABLED),
                "progress":e.progress,"target":e.target,"velocityPerMs":e.velocity,
                "confidence":e.confidence,"uncertaintyMs":e.uncertainty_ms,
                "maximumGapMs":e.max_gap_ms,"contextLoad":e.context_load,"samples":e.samples,
                "poseRequest":has(REQUEST_POSE).then(||focus(e.pose)),
                "sceneFocus":has(REQUEST_FOCUS).then(||focus(e.focus)),
                "region":has(ACQUIRED).then(||rect(result.region)),
                "strokeDurationMs":has(STROKE).then_some(e.stroke_ms),
                "backupAnchorTimestamp":has(BACKUP).then_some(e.backup),
                "status":e.status.read().unwrap(),
            }),
            "prediction",
        );
        self.coverage.frames += 1;
        self.coverage.active += usize::from(context.token > 0);
        self.coverage.acquired += usize::from(has(ACQUIRED));

        // Elapsed-time thresholds may affect diagnostic text or availability.
        // Compare elapsed clocks separately from the actual QPC deadlines.
        let t = &mut self.timing;
        t.reference_processing_ms += old["processingMs"].as_f64().filter(|n| *n >= 0.).unwrap();
        let reason = old["message"].as_str().unwrap();
        let message = result.message.read().unwrap();
        assert!(same_reason(reason, message), "prediction reason changed");
        t.message_ms_differences += usize::from(reason != message);
        let limit = old.get("forecastLimit").expect("missing reference limit");
        assert!(limit.is_null() || limit.is_string());
        let prior = limit.as_str().unwrap_or_default();
        let next = e.limit.read().unwrap();
        assert!(same_reason(prior, next), "prediction limit changed");
        t.limit_ms_differences += usize::from(prior != next);
        let deadline = |ms: f64| {
            r.capture
                .checked_add((ms * f.hz as f64 / 1000.).round_ties_even() as i64)
                .unwrap()
        };
        assert!(
            old.get("timeToTargetMs")
                .is_some_and(|v| v.is_number() || v.is_null())
        );
        let expected = old["timeToTargetMs"].as_f64().map(deadline);
        let actual = has(FORECAST).then(|| deadline(e.time_ms));
        t.reference_forecasts += usize::from(expected.is_some());
        t.studio_forecasts += usize::from(actual.is_some());
        if let Some(at) = actual {
            assert!(at >= r.capture && context.token > 0 && has(ACQUIRED));
        }
        match (expected, actual) {
            (Some(a), Some(b)) if a == b => {
                compare(&old["timeToTargetMs"], &json!(e.time_ms), "timeToTargetMs");
                t.matching_deadlines += 1;
            }
            (Some(_), Some(_)) => t.differing_deadlines += 1,
            (None, None) => {}
            _ => t.missing_deadlines += 1,
        }
        let saved = &f.row["signal"];
        if saved["acquired"] == true {
            t.archived_acquired += 1;
            if has(ACQUIRED) {
                t.archived_acquired_overlap += 1;
                t.archived_progress_within_001 +=
                    usize::from((saved["progress"].as_f64().unwrap() - e.progress).abs() <= 0.01);
            }
        }
        let recorded = saved["timeToTargetMs"].as_f64().map(deadline);
        t.archived_forecasts += usize::from(recorded.is_some());
        if let (Some(a), Some(b)) = (recorded, actual) {
            t.archived_forecast_overlap += 1;
            t.archived_deadlines_within_ms +=
                usize::from(a.abs_diff(b) as f64 <= f.hz as f64 / 1000.);
        }
        if !f.last {
            return;
        }

        // Fault injection follows the authentic frames, never in their place.
        assert!(matches!(self.predictor.live.observe(&obs), Err(STALE)));
        self.coverage.duplicates += 1;
        obs.request.sequence += 1;
        obs.request.capture += 1;
        obs.request.generation += 1;
        assert!(matches!(self.predictor.live.observe(&obs), Err(STALE)));
        self.coverage.stale_generation += 1;
        obs.request.generation = r.generation;
        obs.request.context.input = obs.request.capture - (f.hz as f64 * 0.101).ceil() as i64;
        assert!(obs.request.context.input > 0);
        input["sequence"] = json!(obs.request.sequence);
        input["captureTicks"] = json!(obs.request.capture);
        input["context"]["inputTimestamp"] = json!(obs.request.context.input);
        let old = self.predictor.old.json(c"observe", &input, Some(&obs));
        let expired = self
            .predictor
            .live
            .observe(&obs)
            .expect("expired input rejected at ABI")
            .reply;
        assert!(
            old["invalidateAttempt"] == true
                && old["timeToTargetMs"].is_null()
                && old["backupAnchorTimestamp"].is_null()
        );
        assert!(expired.flags & INVALIDATE != 0 && expired.flags & (FORECAST | BACKUP) == 0);
        self.coverage.stale_input += 1;
        obs.request.op = GAP;
        obs.pixels = &[];
        obs.request.sequence += 1;
        obs.request.capture += 1;
        input["sequence"] = json!(obs.request.sequence);
        input["captureTicks"] = json!(obs.request.capture);
        let old = self.predictor.old.json(c"gap", &input, None);
        let gap = self
            .predictor
            .live
            .observe(&obs)
            .expect("gap rejected")
            .reply;
        assert!(old == json!((gap.flags & BACKUP != 0).then_some(gap.estimate.backup)));
        self.coverage.gaps += 1;
    }
}
