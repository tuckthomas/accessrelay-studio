import unittest
from stream_ab import (compare, correlate_trace, correlate_vision, correlate_xbox_passes,
                       include_controller, report, schedule, summary)


class Tests(unittest.TestCase):
    def test_single_lifetime_gc_coverage(self):
        identity = dict(pid=18, process_start=1000, frequency=1000)
        capture = dict(identity, start=1010, end=1050, pauses=[[1020, 1040]])
        stages = [dict(stage="input", start=i, end=i + 10) for i in range(1000, 1051, 10)]
        data = dict(identity, intervals=stages, trace=capture)
        report_data = correlate_trace(data)
        self.assertEqual([x["gc_overlap_ms"] for x in report_data["intervals"]], [None, 0, 10, 10, 0, None])
        self.assertEqual(report_data["by_stage"]["input"]["overlap"]["count"], 2)
        self.assertNotIn("gc_overlap_ms", stages[0])
        missing = correlate_trace(dict(data, trace=None))
        self.assertEqual(missing["by_stage"]["input"]["unobserved"]["count"], 6)
        for key in identity:
            with self.assertRaises(ValueError):
                correlate_trace(dict(data, trace={**capture, key: 42}))

    def test_restart_markers_and_loss_windows(self):
        identity = dict(pid=18, process_start=1000, frequency=1000)
        trace = dict(identity, start=1000, end=1100, pauses=[[1015, 1020, 1030], [1015, 1020, 1030]],
                     gaps=[[1055, 1060], [1040, 1060], [1050, 1052]], lost_events=2)
        intervals = [dict(stage="output", start=i, end=i + 10) for i in range(1010, 1070, 10)]
        report_data = correlate_trace(dict(identity, intervals=intervals, trace=trace))
        rows = report_data["intervals"]
        self.assertEqual([r["gc_overlap_low_ms"] for r in rows], [5, 0, 0, None, None, 0])
        # The first 10 ms step starts 5 ms before suspension. Both endpoints
        # agree on those 5 ms. Only the next step depends on restart logging.
        self.assertEqual([r["gc_overlap_high_ms"] for r in rows], [5, 10, 0, None, None, 0])
        self.assertEqual([r["gc_overlap_ms"] for r in rows], [5, None, 0, None, None, 0])
        self.assertEqual(report_data["by_stage"]["output"]["endpoint_sensitive"]["count"], 1)
        self.assertEqual(report_data["by_stage_low"]["output"]["overlap"]["count"], 1)
        self.assertEqual(report_data["by_stage_high"]["output"]["overlap"]["count"], 2)
        self.assertEqual(report_data["excluded"], 2)
        self.assertEqual(report_data["observed"], 4)
        self.assertEqual(rows[3]["gc_coverage"], "trace_gap")
        self.assertNotIn("gc_coverage", intervals[0])

    def test_unlocated_loss_and_partial_coverage(self):
        identity = dict(pid=3, process_start=0, frequency=1000)
        trace = dict(identity, start=10, end=80, pauses=[], lost_events=1)
        steps = [dict(stage="decode", start=a, end=b) for a, b in
                 [(5, 15), (10, 30), (25, 45), (30, 30), (40, 40), (40, 80), (75, 81)]]
        data = dict(identity, intervals=steps, trace=trace)
        self.assertEqual(correlate_trace(data)["observed"], 0)
        trace["gaps"] = [[30, 40]]
        rows = correlate_trace(data)["intervals"]
        self.assertEqual([r["gc_overlap_ms"] for r in rows], [None, 0, None, None, 0, 0, None])
        for bad in (dict(gaps=[[42, 41]]), dict(gaps=[[0, 1]]), dict(lost_events=-1),
                    dict(pauses=[[15, 25, 20]]), dict(pauses=[[15, None, 24]])):
            with self.assertRaises(ValueError):
                correlate_trace(dict(data, trace={**trace, **bad}))

    def test_join_direct_frames_and_a_late_display_acknowledgement(self):
        created = 134432895123456789
        identity = dict(pid=8, process_start=1000, frequency=1000, process_start_filetime=created)
        trace = dict(identity, start=1050, end=1200, pauses=[[1122, 1125, 1130]], gaps=[[1090, 1100]])
        extra = [dict(stage="controller", start=1119, end=1124)]
        frame = dict(Sequence=18, CaptureTicks=1110, StartedTicks=1120, CompletedTicks=1135,
                     Stream=dict(DecoderInput=1095, DecoderOutput=1110, Submitted=1114,
                                 ShownDecode=1050, Shown=1080))
        window = dict(version=5, engine="rust", processId=8, processStartFileTimeUtc=created,
                      stopwatchFrequency=1000, sampleCount=1, frames=[frame], counters=dict(lostSamples=2),
                      settings=dict(private=True))
        result = correlate_vision(dict(identity, intervals=extra, trace=trace), window)
        self.assertEqual(result["vision_window"]["lost_samples"], 2)
        self.assertEqual(result["excluded"], 1)
        self.assertEqual(len(extra), 1)
        self.assertNotIn("settings", result)
        rows = {r["stage"]: r for r in result["intervals"]}
        self.assertEqual(rows["controller"]["gc_overlap_ms"], 2)
        self.assertEqual(rows["decode"]["gc_coverage"], "trace_gap")
        self.assertEqual(rows["decode_to_submit"]["duration_ms"], 4)
        displayed = rows["decode_to_display"]
        self.assertEqual((displayed["start"], displayed["end"]), (1050, 1080))
        self.assertEqual(displayed["reported_on_sequence"], 18)
        self.assertNotIn("sequence", displayed)
        self.assertEqual(rows["vision_wait"]["gc_overlap_ms"], 0)
        processing = rows["vision_processing"]
        self.assertEqual((processing["gc_overlap_low_ms"], processing["gc_overlap_high_ms"]), (3, 8))
        self.assertIsNone(processing["gc_overlap_ms"])
        for stream in (dict(frame["Stream"], DecoderOutput=1111), dict(frame["Stream"], Shown=0)):
            with self.assertRaises(ValueError):
                correlate_vision(identity, dict(window, frames=[dict(frame, Stream=stream)]))
        with self.assertRaises(ValueError):
            correlate_vision(dict(identity, trace=dict(trace, process_start_filetime=created + 1)), window)

    def test_vision_diagnostic_requires_exact_ticks_and_process_identity(self):
        identity = dict(pid=8, process_start=1000, frequency=1000, process_start_filetime=123456789)
        frame = dict(sequence=0, captureTicks=1001, startedTicks=1004, completedTicks=1011)
        window = dict(version=4, engine="managed", processId=8, processStartFileTimeUtc=123456789,
                      stopwatchFrequency=1000, sampleCount=1, frames=[frame])
        result = correlate_vision(identity, window)
        self.assertEqual(result["excluded"], 2)
        self.assertEqual(result["vision_window"]["stages"], {"vision_wait": 1, "vision_processing": 1})
        self.assertIsNone(result["vision_window"]["lost_samples"])
        self.assertEqual([r["duration_ms"] for r in result["intervals"]], [3, 7])
        for changed in (dict(processId=7), dict(processStartFileTimeUtc=123456788), dict(stopwatchFrequency=999),
                        dict(frames=[dict(frame, startedTicks=None)]), dict(frames=[dict(frame, completedTicks=1003)]),
                        dict(frames=[dict(frame, StartedTicks=1004)]), dict(frames=[frame, frame], sampleCount=2),
                        dict(sampleCount=2)):
            with self.assertRaises(ValueError):
                correlate_vision(identity, {**window, **changed})

    def test_window_or_missing_decode_timestamp_does_not_invent_a_sample(self):
        identity = dict(pid=8, process_start=1000, frequency=1000, process_start_filetime=123456789)
        frame = dict(sequence=1, captureTicks=1100, startedTicks=1101, completedTicks=1110, stream=None)
        window = dict(version=5, engine="rust", processId=8, processStartFileTimeUtc=123456789,
                      stopwatchFrequency=1000, sampleCount=1, frames=[frame], counters=dict(lostSamples=0))
        for stream in (None, dict(decoderInput=0, decoderOutput=1100, submitted=0, shownDecode=0, shown=0)):
            result = correlate_vision(identity, dict(window, frames=[dict(frame, stream=stream)]))
            self.assertEqual(result["vision_window"]["stages"], {"vision_wait": 1, "vision_processing": 1})

    def test_controller_steps_keep_identity_delivery_and_queue_loss(self):
        identity = dict(pid=8, process_start=1000, frequency=1000, process_start_filetime=134432895123456789)
        trace = dict(identity, start=1000, end=1100, pauses=[[1021, 1022, 1025]], gaps=[[1072, 1074]])
        base = dict(identity, intervals=[dict(stage="wait", start=1000, end=1010)], trace=trace)
        poll = dict(Sequence=1, Epoch=2, Sample=1020, Started=1022, Before=1025, Completed=1026, Flags=6)
        neutral = dict(Sequence=3, Epoch=3, Sample=1070, Started=1070, Before=1071, Completed=1075, Flags=3)
        def batch(session, steps, lost=0):
            return dict(stage="controller.steps", details=dict(identity, session=session, generation=1,
                                                               steps=steps, lost=lost))
        events = [dict(stage="desktop.queued"), batch(1, [poll]), batch(1, [neutral], 1),
                  batch(2, [dict(poll, Sample=1080, Started=1080, Before=1080, Completed=1082, Flags=0)])]
        merged, sessions = include_controller(base, iter(events))
        self.assertEqual(len(base["intervals"]), 1)
        self.assertEqual(merged["controller_engine"], "unspecified")
        self.assertEqual(correlate_trace(merged)["process_start_filetime"], identity["process_start_filetime"])
        with self.assertRaises(ValueError):
            correlate_trace(dict(merged, trace=dict(trace, process_start_filetime=123)))
        self.assertEqual([(s["lost"], s["sequence_gaps"]) for s in sessions], [(1, 1), (0, 0)])
        rows = correlate_trace(merged)["intervals"]
        self.assertEqual([r["stage"] for r in rows], ["wait", "controller_poll", "controller_command", "controller_poll"])
        self.assertEqual([r.get("accepted") for r in rows[1:]], [True, False, False])
        self.assertEqual([r["live"] for r in rows[1:]], [True, True, False])
        self.assertEqual(rows[1]["handoff_ms"], 1)
        self.assertEqual((rows[1]["gc_overlap_low_ms"], rows[1]["gc_overlap_high_ms"]), (1, 4))
        self.assertEqual(rows[2]["gc_coverage"], "trace_gap")
        selected, _ = include_controller(dict(base, controller_window=[1026, 1075]), events)
        self.assertEqual(len(selected["intervals"]), 2)
        self.assertEqual(selected["intervals"][-1]["sequence"], 1)

    def test_controller_trace_requires_one_engine_per_measurement(self):
        doc = dict(pid=8, process_start=1000, frequency=1000, process_start_filetime=123456789)
        step = dict(Sequence=1, Epoch=1, Sample=1010, Started=1012, Before=1014, Completed=1018, Flags=6)
        def event(engine, session=1):
            return dict(stage="controller.steps", details=dict(
                doc, generation=session, session=session, engine=engine, lost=0, steps=[step]))
        managed = event("managed")
        result, sessions = include_controller(dict(doc, controller_engine="managed"), [managed])
        self.assertEqual(sessions[0]["engine"], "managed")
        self.assertEqual(result["intervals"][0]["engine"], "managed")
        window = dict(version=4, engine="managed", processId=8, processStartFileTimeUtc=123456789,
                      stopwatchFrequency=1000, sampleCount=1,
                      frames=[dict(sequence=1, captureTicks=1001, startedTicks=1002, completedTicks=1003)])
        self.assertEqual(len(correlate_vision(result, window)["intervals"]), 3)
        with self.assertRaisesRegex(ValueError, "engines do not match"):
            correlate_vision(result, dict(window, version=5, engine="rust"))
        for events in ([managed, event("rust", 2)], [event("other")], [event(None)]):
            with self.assertRaises(ValueError):
                include_controller(doc, events)
        with self.assertRaises(ValueError):
            include_controller(dict(doc, controller_engine="rust"), [managed])

    def test_neutral_handoff_distinguishes_missing_acceptance_from_refusal(self):
        doc = dict(pid=8, process_start=1000, frequency=1000, process_start_filetime=123456789)
        def neutral(engine, flags):
            step = dict(Sequence=1, Epoch=1, Sample=1010, Started=1010, Before=1010, Completed=1011, Flags=flags)
            batch = dict(doc, generation=1, session=1, engine=engine, lost=0, steps=[step])
            merged, _ = include_controller(doc, [dict(stage="controller.steps", details=batch)])
            return merged["intervals"][0]
        self.assertIsNone(neutral("managed", 11)["accepted"])
        self.assertIs(neutral("rust", 11)["accepted"], False)
        self.assertIs(neutral("rust", 15)["accepted"], True)
        self.assertEqual(neutral("rust", 15)["stage"], "controller_neutral")
        for engine, flags in (("managed", 15), ("rust", 8), ("rust", 16)):
            with self.assertRaises(ValueError):
                neutral(engine, flags)

    def test_invalid_controller_trace_cannot_create_an_observed_zero(self):
        doc = dict(pid=8, process_start=1000, frequency=1000, process_start_filetime=123456789)
        step = dict(Sequence=1, Epoch=1, Sample=1010, Started=1012, Before=1014, Completed=1018, Flags=6)
        metadata = dict(doc, generation=1, session=2, lost=0, steps=[step])
        for override in (dict(pid=7), dict(process_start_filetime=1), dict(frequency=999),
                         dict(steps=[step,step]), dict(steps=[dict(step, Flags=4)]),
                         dict(steps=[dict(step, Before=9999)]), dict(steps=[])):
            with self.assertRaises(ValueError):
                include_controller(doc, [dict(stage="controller.steps", details={**metadata, **override})])

    @staticmethod
    def xbox_pass(decoder="rust-d3d12video", offset=0):
        times = dict(decoder=decoder, sequence=60)
        return dict(pid=11, frequency=1000, process_start_filetime=456, qpcFrequency=1000,
                    backend="gstreamer" if decoder == "d3d12h264dec" else "rust",
                    pair=1, fixture="fixture", profile="lan", workload="active",
                    startTicks=1010 + offset, endTicks=1040 + offset,
                    inputFrames=240, warmupFrames=60, decodeTiers={decoder: 61}, timedDecodeTiers={decoder: 1},
                    metrics=dict(delivered_frames=[61], vision_ms=[15]),
                    intervals=[dict(times, stage="decode", start=1012 + offset, end=1022 + offset),
                               dict(times, stage="vision_processing", start=1022 + offset, end=1027 + offset)])

    def test_xbox_passes_preserve_tiers_gaps_and_missing_frames(self):
        identity = dict(pid=11, process_start=1000, process_start_filetime=456, frequency=1000)
        trace = dict(identity, start=1011, end=1124, pauses=[[1013, 1015, 1019]], gaps=[[1022, 1024]])
        source = dict(identity, trace=trace, intervals=[dict(start=1005, end=1006, stage="unrelated")])
        rust, gst = self.xbox_pass(), self.xbox_pass("d3d12h264dec", 100)
        rows = correlate_xbox_passes(source, [rust, dict(workload="idle"), gst])
        self.assertEqual([(r["backend"], r["observed"], r["excluded"]) for r in rows],
                         [("rust", 1, 1), ("gstreamer", 1, 1)])
        self.assertEqual(rows[0]["missing_frames"], 179)
        self.assertEqual(rows[0]["timed_decode_tiers"], {"rust-d3d12video": 1})
        decode, vision = rows[0]["intervals"]
        self.assertEqual((decode["gc_overlap_low_ms"], decode["gc_overlap_high_ms"]), (2, 6))
        self.assertEqual(vision["gc_coverage"], "trace_gap")
        self.assertEqual(rows[1]["intervals"][1]["gc_coverage"], "outside_trace")
        self.assertEqual(rows[1]["intervals"][0]["gc_overlap_ms"], 0)
        self.assertEqual(len(source["intervals"]), 1)
        silent = dict(rust, decodeTiers={}, timedDecodeTiers={}, intervals=[], metrics=dict(delivered_frames=[0]))
        empty, = correlate_xbox_passes(source, [silent])
        self.assertEqual((empty["missing_frames"], empty["by_stage"]), (180, {}))

    def test_xbox_pass_rejects_mismatched_coverage_and_clock(self):
        source = dict(pid=11, process_start=1000, process_start_filetime=456, frequency=1000)
        r = self.xbox_pass()
        a, b = r["intervals"]
        for changes in (dict(pid=2), dict(frequency=100), dict(process_start_filetime=5), dict(qpcFrequency=10),
                        dict(intervals=None), dict(intervals=[a]), dict(intervals=[a, dict(b, start=1023)]),
                        dict(intervals=[a, dict(b, sequence=61)]), dict(intervals=[a, dict(b, decoder="other")]),
                        dict(intervals=[dict(a, sequence=59), dict(b, sequence=59)]), dict(endTicks=1025),
                        dict(timedDecodeTiers={}), dict(decodeTiers={"d3d12h264dec": 61}),
                        dict(metrics=dict(delivered_frames=[61], vision_ms=[15, 15]),
                             intervals=[a, b, a, b], timedDecodeTiers={"rust-d3d12video": 2})):
            with self.assertRaises(ValueError):
                correlate_xbox_passes(source, [dict(r, **changes)])
        for rows in ([], [r, r], [dict(workload="idle")]):
            with self.assertRaises(ValueError):
                correlate_xbox_passes(source, rows)

    def test_pairing_separates_fallbacks(self):
        gst = self.xbox_pass("d3d12h264dec")
        rows = [self.xbox_pass(), gst, dict(self.xbox_pass("rust-sw-mft"), pair=2), dict(gst, pair=2)]
        paired, missing = compare(rows)
        self.assertEqual(missing, 0)
        self.assertEqual([len(v) for k, v in paired.items() if k[-1] == "vision_ms"], [1, 1])
        self.assertIn("rust-sw-mft", report(rows))
        self.assertIn("rust-d3d12video", report(rows))

    def test_engine_passes_keep_reference_phase_and_instrumentation_separate(self):
        a = dict(fixture="device", pair=1, profile="lan", workload="controller-only", backend="managed",
                 metrics=dict(handoff_ms=[4, 4]), phase="steady", diagnostics=False, trace_enabled=True)
        b = dict(a, backend="rust", metrics=dict(handoff_ms=[1, 1]))
        output = report(iter([a, b]))
        self.assertIn("Rust minus Managed", output)
        self.assertIn("steady, diagnostics off, trace on", output)
        self.assertNotIn("GStreamer", output)
        for changed in (dict(phase="idle"), dict(phase="peak"), dict(diagnostics=True), dict(trace_enabled=False)):
            self.assertEqual(compare([a, dict(b, **changed)]), ({}, 2))
            both, missing = compare([a, b, dict(a, **changed), dict(b, **changed)])
            self.assertEqual((len(both), missing), (2, 0))
        without = dict(b)
        del without["trace_enabled"]
        self.assertEqual(compare([a, without]), ({}, 2))
        for bad in (dict(phase="unknown"), dict(diagnostics=1), dict(trace_enabled="false")):
            with self.assertRaises(ValueError):
                compare([a, dict(b, **bad)])
        with self.assertRaises(ValueError):
            report([a, b, dict(a, pair=2, backend="gstreamer")])

    def test_profiles(self):
        for profile, losses in zip(("lan", "single-0.1", "single-1", "burst", "jitter"), (0, 10, 100, 99, 0)):
            packets = list(schedule(profile, 10000, 23))
            self.assertEqual(packets, list(schedule(profile, 10000, 23)))
            self.assertEqual(sum(d for _, d, _ in packets), losses)
            if profile == "jitter":
                self.assertEqual({t for _, _, t in packets}, set(range(5, 21)))
            if profile.startswith("single"):
                self.assertFalse(any(a[1] and b[1] for a,b in zip(packets, packets[1:])))

    def test_one_crash_is_visible(self):
        rows = [dict(fixture="machine-1", pair=i, profile="lan", workload="active", backend=b,
                     metrics={"crashes": [int(i == 1 and b == "rust")], "soak_hours": [2]})
                for i in range(4) for b in ("rust", "gstreamer")]
        self.assertIn("Failure observed", report(rows))
        self.assertIn("Short soak", report([dict(r, metrics={"soak_hours": [1]}) for r in rows]))
        with self.assertRaises(ValueError):
            compare([dict(rows[0], fixture="")])

    def test_pairing(self):
        self.assertEqual(summary(list(range(1, 101))), (50.5, 95, 99))
        a = dict(fixture="local", pair=0, profile="lan", workload="active", backend="rust", metrics={"vision_ms":[5]})
        b = dict(a, backend="gstreamer", metrics={"vision_ms":[4]})
        self.assertEqual(compare([a, dict(b, fixture="other")]), ({}, 2))
        with self.assertRaises(ValueError):
            compare([a, a])
        self.assertIn("Regression", report([dict(r, pair=i) for r in [a,b] for i in range(3)]))
        self.assertIn("HOLD", report([]))
        with self.assertRaises(ValueError):
            summary([float("nan")])


if __name__ == "__main__":
    unittest.main()
