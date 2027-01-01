//! Assemble the existing diagnostic schema on the writer only.
use super::{ms, tap::Observation};
use crate::{
    control::{Pad, scheduler::Receipt},
    live_v3::*,
    vision::model::workers::Poses,
};
use serde_json::{Value, json};
pub(super) fn pad(p: Pad) -> Value {
    json!({"buttons":p.buttons,"leftTrigger":p.lt,"rightTrigger":p.rt,"leftX":p.lx,"leftY":p.ly,"rightX":p.rx,"rightY":p.ry})
}
pub(super) fn region(r: Region) -> Value {
    json!({"left":r.left,"top":r.top,"width":r.width,"height":r.height})
}
fn joints(points: &[Joint]) -> Vec<Value> {
    points
        .iter()
        .map(|p| {
            json!({
                "x":p.x, "y":p.y, "confidence":p.confidence, "z":p.z
            })
        })
        .collect()
}
fn pose(sample: &Poses, generation: i64) -> Value {
    let people = sample.people.iter().map(|p| json!({
        "bounds":region(p.bounds), "confidence":p.confidence, "keypoints":joints(&p.keypoints)
    })).collect::<Vec<_>>();
    let hands = sample.hand.get().map(|(h, elapsed)| {
        let ball = (h.flags & 1 != 0).then(|| json!({
            "centerX":h.center_x, "centerY":h.center_y, "radius":h.radius,
            "confidence":h.confidence, "palmDistance":h.palm_distance, "fingertipDistance":h.tip_distance
        }));
        [json!({
            "side":if h.side == 2 {"right"} else {"left"}, "crop":region(h.region),
            "score":h.score, "handedness":h.handedness, "keypoints":joints(&h.joints),
            "analysisMs":elapsed, "ball":ball
        })]
    });
    json!({
        "sessionGeneration":generation, "shotToken":sample.token, "captureTicks":sample.at,
        "people":people, "analysisMs":sample.elapsed + sample.hand.get().map_or(0., |(_, ms)| *ms),
        "provider":sample.provider.read().unwrap_or(""), "hands":hands
    })
}
pub(super) fn receipt(r: Receipt) -> Value {
    json!({
        "id":r.token,"sessionGeneration":r.generation,"shotToken":r.token,"startedTimestamp":r.start,"anchorTimestamp":r.scheduled,
        "completedTimestamp":r.completed,"strokeDurationMs":r.duration_ms,"anchorFraction":r.fraction,"outcome":u32::from(r.cancelled),
        "actualStartedTimestamp":r.actual_start,"actualAnchorTimestamp":r.actual,"anchorLatenessMs":(r.actual>0).then(||ms(r.actual-r.scheduled)),
        "eligibleForFeedback":r.eligible,"usedCaptureGapTiming":r.gap,"usedTimingBackup":r.backup,"decoderRecoveryMs":r.recovery_ms,
        "forecastTargetTimestamp":(r.target>0).then_some(r.target),"streamDelayAdjustmentMs":r.adjustment_ms,"streamDelayChanging":r.changing,
        "correctionMs":r.correction_ms,"tempoCorrectionMs":r.tempo_ms,"appliedTimingJitterMs":r.applied.timing,
        "appliedTempoJitterMs":r.applied.tempo,"appliedAxisDrift":r.applied.drift,"appliedCurve":r.curve,
        "appliedContextLoad":r.applied.load,"isJitterOutlier":r.applied.outlier,"appliedEndHoldMs":r.applied.end_ms,
        "triggerSample":{"timestamp":r.press},"acceptedForLocalHandoff":r.accepted
    })
}
pub(super) fn trigger(c: Context) -> Value {
    json!({"timestamp":c.trigger_at,"leftX":c.trigger_raw_lx,"leftY":c.trigger_raw_ly,"composedLeftX":c.trigger_lx,"composedLeftY":c.trigger_ly})
}
#[derive(Default)]
pub(super) struct Evidence {
    scene: i64,
    objects: i64,
    epoch: u64,
    owner: u64,
}
impl Evidence {
    pub fn frame(&mut self, o: &Observation, queue: f64) -> Value {
        let m = o.meta;
        let c = o.context;
        let r = &o.result;
        let p = &r.estimate;
        let f = r.flags;
        let armed = c.flags & ARMED != 0;
        let signal = json!({"sequence":m.sequence,"captureTimestamp":m.capture,"acquired":f&ACQUIRED!=0,
            "region":r.region.valid().then(||region(r.region)),"progress":p.progress,"target":p.target,"velocityPerMs":p.velocity,
            "timeToTargetMs":(f&FORECAST!=0).then_some(p.time_ms),"confidence":p.confidence,"uncertaintyMs":p.uncertainty_ms,
            "message":r.message.read().unwrap_or(""),"samples":p.samples,"processingMs":o.micros as f64/1000.,
            "captureWidth":m.width,"captureHeight":m.height,"invalidateAttempt":f&INVALIDATE!=0,"continueCommittedAction":f&CONTINUE!=0,
            "withdrawPendingForecast":f&WITHDRAW!=0,"backupAnchorTimestamp":(f&BACKUP!=0).then_some(p.backup),
            "forecastLimit":p.limit.read().ok().filter(|v|!v.is_empty()),"contextLoad":p.context_load,"strokeDurationMs":(f&STROKE!=0).then_some(p.stroke_ms)});
        let physical = json!({"physical":(c.flags&CONNECTED!=0).then(||pad(Pad{buttons:c.buttons,lt:c.lt,rt:c.rt,lx:c.lx,ly:c.ly,rx:c.rx,ry:c.ry})),
            "inputTimestamp":c.input,"sessionGeneration":r.generation,"shotToken":c.token,"shotStartedTimestamp":c.started,"armed":armed,
            "triggerSample":(c.trigger_at>0).then(||trigger(c)),"holdStartedTimestamp":c.held_since,"strokeAnchorTimestamp":c.anchor,
            "minimumStrokeLeadMs":(c.flags&HAS_LEAD!=0).then_some(c.minimum_lead_ms),"streamDelayAdjustmentMs":c.adjustment_ms,
            "streamUncertaintyMs":c.uncertainty_ms,"heldPaddles":c.paddles,"assignedTriggerMask":c.assigned,"virtualTriggerHeld":c.flags&VIRTUAL!=0});
        let snapshot = o.requested.filter(|s| s.epoch == o.owner);
        let output=snapshot.map(|s|json!({
            "state":if s.status&128==0{6}else if !armed{1}else if s.deadline!=0{4}else if c.token!=0{3}else{2},
            "armed":armed,"sourceReady":s.status&128!=0,"message":p.status.read().unwrap_or(""),"sessionGeneration":s.generation,
            "shotToken":s.token,"shotStartedTimestamp":s.started,"shootHeld":c.held_since>0,"releaseDeadlineTimestamp":(s.deadline!=0).then_some(s.deadline),
            "lastConfidence":p.confidence,"lastUncertaintyMs":p.uncertainty_ms,"acceptedPredictions":s.accepted,"rejectedPredictions":s.rejected,
            "missedDeadlines":s.missed,"cancelledAttempts":s.cancelled,"capturedTicks":s.at
        }));
        let t = m.timing;
        let mut row = json!({
            "sequence":m.sequence,"captureTicks":m.capture,"compositorTicks":m.compositor,"sourceGeneration":m.epoch,"width":m.width,"height":m.height,
            "stride":m.stride(),"completedTicks":o.at,"processingMs":o.micros as f64/1000.,"signal":signal,"physicalContext":physical,
            "requestedOutput":snapshot.map(|s|pad(s.output)),"output":output,"lastAction":o.previous.filter(|p|p.accepted&&!p.cancelled).map(receipt),
            "lastAttempt":o.previous.map(receipt),"sourceFresh":o.fresh,"predictionSubmitted":o.submitted,"predictionQueued":o.queued,
            "predictionAccepted":false,"predictionAcknowledged":false,"sourcePtsNs":m.pts,"imageStatus":"pending","file":null,
            "copyMs":0.0,"queueMs":queue,"writeMs":0.0,"compressedBytes":0,
            "capturePipeline":{"backend":m.backend,"firstPacket":t.first_qpc,"marker":t.marker_qpc,"exit":t.exit_qpc,
                "decoderInput":t.input_qpc,"decoderOutput":t.output_qpc,"presentSubmitted":t.submitted_qpc,
                "presentation":(t.shown_qpc > 0).then(|| json!({"count":t.shown_count,
                    "decoderOutput":t.shown_decode_qpc,"display":t.shown_qpc}))}
        });
        if let Some(sample) = o.pose.as_deref() {
            row["physicalContext"]["pose"] = pose(sample, r.generation);
        }
        if self.epoch != m.epoch || self.owner != o.owner {
            self.epoch = m.epoch;
            self.owner = o.owner;
            self.scene = 0;
            self.objects = 0;
        }
        if let Some(s) = o
            .scene
            .as_ref()
            .filter(|s| s.poses.at > self.scene && s.poses.at <= m.capture)
        {
            self.scene = s.poses.at;
            let a = s.assessment;
            let people=s.tracks.iter().filter_map(|t|{
                let p=s.poses.people.get(t.index as usize)?;
                Some(json!({"id":t.id,"role":t.role,"relevant":t.flags&1!=0,"bounds":region(p.bounds),
                    "separation":(t.flags&4!=0).then_some(t.separation),"closingSpeed":(t.flags&8!=0).then_some(t.closing)}))
            }).collect::<Vec<_>>();
            row["scene"] = json!({"captureTicks":s.poses.at,"people":people,"assessment":{"category":a.category.read().unwrap_or(""),
                "subjectId":a.subject_id,"excluded":a.excluded,"distant":a.distant,"filtered":a.filtered,"observed":a.observed}});
        }
        if let Some(d) = o
            .objects
            .as_ref()
            .filter(|d| d.capture > self.objects && d.capture <= m.capture)
        {
            self.objects = d.capture;
            let boxes=d.items.iter().map(|v|json!({"classId":v.class_id,"label":v.label.read().unwrap_or(""),"confidence":v.confidence,"bounds":region(v.bounds)})).collect::<Vec<_>>();
            row["objects"] = json!({"captureTicks":d.capture,"sourceGeneration":m.epoch,"frameSequence":d.sequence,"objects":boxes,
                "completedTicks":d.completed,"processingMs":ms(d.completed-d.capture)});
        }
        row
    }
}

#[cfg(test)]
mod checks {
    use super::*;
    use crate::vision::model::Hand;

    #[test]
    fn physical_pose_uses_original_token_time_and_all_hand_landmarks() {
        let mut sample = Poses::default();
        sample.at = 123;
        sample.token = 7;
        sample.elapsed = 2.;
        sample.people.push(Person::default());
        assert!(pose(&sample, 21)["hands"].is_null());
        let mut hand = Hand {
            side: 2,
            flags: 1,
            region: Region::FULL,
            ..Default::default()
        };
        hand.joints[20].z = -0.125;
        hand.center_x = 0.75;
        assert!(sample.hand.set((hand, 3.)).is_ok());
        let value = pose(&sample, 21);
        assert_eq!(value["sessionGeneration"], 21);
        assert_eq!(value["captureTicks"], 123);
        assert_eq!(value["shotToken"], 7);
        assert_eq!(value["analysisMs"], 5.);
        assert_eq!(
            value["people"][0]["keypoints"].as_array().unwrap().len(),
            17
        );
        assert_eq!(value["hands"][0]["side"], "right");
        assert_eq!(value["hands"][0]["keypoints"].as_array().unwrap().len(), 21);
        assert_eq!(value["hands"][0]["keypoints"][20]["z"], -0.125);
        assert_eq!(value["hands"][0]["ball"]["centerX"], 0.75);
    }
}
