//! Diagnostic scenes save bounds, not model tensors or OCR. Reuse recorded
//! boxes on the matching picture and synthesize only the missing evidence.
use super::*;

fn pose(row: &Value) -> Person {
    let b = &row["bounds"];
    let bounds = Region {
        left: b["left"].as_f64().unwrap(),
        top: b["top"].as_f64().unwrap(),
        width: b["width"].as_f64().unwrap(),
        height: b["height"].as_f64().unwrap(),
    };
    assert!(bounds.valid());
    let keypoints = std::array::from_fn(|i| Joint {
        x: bounds.left + bounds.width * 0.5,
        y: (bounds.top + bounds.height * if i >= 15 { 1. } else { 0.5 }).min(1.),
        confidence: 0.9,
        z: 0.,
    });
    Person {
        bounds,
        confidence: 0.9,
        keypoints,
    }
}
fn joints(j: &[Joint]) -> Vec<Value> {
    j.iter()
        .map(|k| {
            assert!(k.z == 0.);
            json!({"x":k.x,"y":k.y,"confidence":k.confidence})
        })
        .collect()
}
fn person(p: &Person) -> Value {
    json!({"bounds":rect(p.bounds),"confidence":p.confidence,"keypoints":joints(&p.keypoints)})
}
fn track(t: &Tracked) -> Value {
    json!({"id":t.id,"poseIndex":t.index,"role":t.role,"relevant":t.flags&1!=0,
        "priorPose":(t.flags&2!=0).then(||person(&t.prior)),
        "separation":(t.flags&4!=0).then_some(t.separation),
        "closingSpeed":(t.flags&8!=0).then_some(t.closing)})
}

impl Replay<'_> {
    pub(super) fn models(&mut self, f: &clips::Frame<'_>) {
        let people: Vec<_> = f.people.iter().map(pose).collect();
        let raw: Vec<_> = people.iter().map(person).collect();
        let main = f
            .people
            .iter()
            .position(|p| p["role"] == 1)
            .map(|i| people[i].bounds);
        let subject = main.map(|b| Point {
            x: b.left + b.width * 0.5,
            y: (b.top + b.height).min(1.),
        });
        let r = f.request;
        let mut obs = Observation::new(Request {
            op: SCENE,
            region: Region::FULL,
            context: Context {
                flags: HAS_POSE,
                ..Default::default()
            },
            pose_capture: r.capture,
            ..r
        });
        obs.request.provider.put("Synthetic").unwrap();
        if let Some(p) = subject {
            obs.request.context.flags |= HAS_SUBJECT;
            obs.request.subject = p;
        }
        obs.people = &people;
        obs.pixels = f.pixels;
        let sample = json!({"sessionGeneration":r.generation,"shotToken":0,"captureTicks":r.capture,
            "people":raw,"analysisMs":0,"provider":"Synthetic","hands":null});
        let data = json!({"sample":sample,"region":rect(Region::FULL),"sourceWidth":r.width,"sourceHeight":r.height,
            "subject":subject.map(point),"horizontalFlicks":0,"lastRightTriggerPulse":0,
            "objects":{"state":0,"mode":0,"detections":null,"observed":false,"drives":false}});
        let old = self.scene.old.json(c"analyze", &data, Some(&obs));
        let scene = self.scene.live.observe(&obs).expect("scene rejected");
        let a = scene.reply.scene;
        assert_eq!(scene.reply.flags, ACQUIRED);
        compare(
            &old,
            &json!({
                "captureTicks":scene.reply.capture,
                "people":scene.tracks.iter().map(track).collect::<Vec<_>>(),
                "assessment":{"court":a.category.read().unwrap(),"offCourt":a.excluded,
                    "outOfReach":a.distant,"subjectId":(a.subject_id>0).then_some(a.subject_id),
                    "proposedContest":a.filtered!=0,"unfilteredContest":a.observed!=0}
            }),
            "scene",
        );
        self.coverage.scene_frames += 1;
        self.coverage.recorded_boxes += people.len();
        self.coverage.scene_tracks += scene.tracks.len();
        self.coverage.prior_poses += scene.tracks.iter().filter(|t| t.flags & 2 != 0).count();
        self.track(f, &people, &raw, main);
    }
    fn track(
        &mut self,
        f: &clips::Frame<'_>,
        people: &[Person],
        raw: &[Value],
        main: Option<Region>,
    ) {
        let r = f.request;
        let mut request = json!({"generation":r.generation,"sequence":r.sequence,
            "captureTicks":r.capture,"width":r.width,"height":r.height});
        let mut obs = Observation::new(Request { op: PLAN, ..r });
        let old = self.tracker.old.json(c"prepareTrack", &request, None);
        let plan = self
            .tracker
            .live
            .observe(&obs)
            .expect("tracker plan rejected")
            .reply;
        let read = plan.flags & READ_TEXT != 0;
        assert!(old["readText"] == read, "text scheduling mismatch");
        self.coverage.tracking_plans += 1;

        let mut line = Line::default();
        let mut text = Value::Null;
        if read {
            obs.request.context.flags |= HAS_TEXT;
            text = json!([]);
            if let Some(b) = main {
                let w = (0.5 * b.width).min(0.12);
                let h = (0.05 * b.height).min(0.025);
                line.bounds = Region {
                    left: (b.left + (b.width - w) * 0.5).clamp(0., 1. - w),
                    top: (b.top + b.height * 1.12).min(1. - h),
                    width: w,
                    height: h,
                };
                line.confidence = 0.95;
                line.text.put(self.label).unwrap();
                obs.lines = std::slice::from_ref(&line);
                text = json!([{"bounds":rect(line.bounds),"confidence":line.confidence,"text":self.label}]);
                self.coverage.synthetic_text_reads += 1;
            }
        }
        request["text"] = text;
        obs.request.op = SEARCH;
        let old = self.tracker.old.json(c"searchRegion", &request, None);
        let search = self
            .tracker
            .live
            .observe(&obs)
            .expect("search region rejected")
            .reply;
        let found = search.flags & HAS_SEARCH != 0;
        compare(
            &old,
            &json!(found.then(|| rect(search.region))),
            "search region",
        );
        self.coverage.search_regions += usize::from(found);

        request["people"] = json!(raw);
        request["executionProvider"] = json!("Synthetic");
        obs.request.op = TRACK;
        obs.request.context.flags |= HAS_POSE;
        obs.request.pose_capture = r.capture;
        obs.request.provider.put("Synthetic").unwrap();
        obs.people = people;
        obs.pixels = f.pixels;
        let old = self.tracker.old.json(c"track", &request, Some(&obs));
        let view = self.tracker.live.observe(&obs).expect("tracking rejected");
        let result = view.reply;
        let t = &result.tracking;
        let has = |flag| result.flags & flag != 0;
        assert!(matches!(t.joint_count, 0 | 17));
        let identity = has(HAS_IDENTITY).then(|| {
            json!({
                "expectedTag":t.expected.read().unwrap(),"observedTag":t.observed.read().unwrap(),
                "caseSensitive":t.case_sensitive!=0,"confidence":t.identity_confidence,
                "verifiedSequence":t.verified,"recognizedLine":t.recognized.read().unwrap()
            })
        });
        compare(
            &old,
            &json!({
                "sequence":result.sequence,"valid":has(ACQUIRED),"player":rect(result.region),
                "meter":has(HAS_METER).then(||rect(t.meter)),
                "court":view.polygon.iter().copied().map(point).collect::<Vec<_>>(),
                "confidence":t.confidence,"message":result.message.read().unwrap(),"identity":identity,
                "keypoints":(t.joint_count==17).then(||joints(&t.joints)),
                "feedback":has(HAS_FEEDBACK).then(||rect(t.feedback)),
                "meterDetected":has(METER_FOUND),"courtConfidence":t.court_confidence,
                "acquisitionComplete":has(COMPLETE),"bodyBounds":has(HAS_BODY).then(||rect(t.body)),
            }),
            "tracking",
        );
        self.coverage.tracked += usize::from(has(ACQUIRED));
        self.coverage.polygons += usize::from(!view.polygon.is_empty());
    }
}
