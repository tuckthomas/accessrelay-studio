import contextlib
import copy
import io
import json
import random
import subprocess
import sys
import unittest
from pathlib import Path
from unittest import mock

import gc_markers
from gc_markers import normalize
from stream_ab import correlate_trace

CREATED = 134432895123456789
NAMES = ("pause_start", "GCRestartEEBegin", "GCRestartEEEnd")


def pause(start, restart, end):
    return [list(marker) for marker in zip(NAMES, (start, restart, end))]


def stage(start, end, name="controller_poll"):
    return dict(stage=name, start=start, end=end)


def document(markers=(), **changes):
    """One tick is one millisecond. Coverage is 1000 to 1100."""
    return {**dict(pid=42, process_start=950, process_start_filetime=CREATED, frequency=1000,
                   start=1000, end=1100, lost_events=0, gaps=[], markers=list(markers),
                   intervals=[stage(1021, 1028)]), **changes}


def evidence(markers=(), **changes):
    trace = normalize(document(markers, **changes))["trace"]
    return trace["pauses"], trace["gaps"]


class Tests(unittest.TestCase):
    def test_example_document(self):
        source = document(pause(1020, 1025, 1029))
        before = copy.deepcopy(source)
        result = normalize(source)
        identity = dict(pid=42, process_start=950, process_start_filetime=CREATED, frequency=1000)
        self.assertEqual(result, dict(identity, intervals=[stage(1021, 1028)], trace=dict(
            identity, start=1000, end=1100, lost_events=0, gaps=[], pauses=[[1020, 1025, 1029]])))
        row, = correlate_trace(result)["intervals"]
        self.assertEqual((row["gc_overlap_low_ms"], row["gc_overlap_high_ms"]), (4, 7))
        result["intervals"][0]["stage"] = "changed"
        result["trace"]["pauses"].clear()
        self.assertEqual(source, before)

    def test_output_holds_no_events_or_extra_metadata(self):
        source = document(pause(1020, 1025, 1029), user="private", trace=dict(path="private"),
                          intervals=[dict(stage(1021, 1028), sequence=7)])
        result = normalize(source)
        self.assertNotIn("private", json.dumps(result))
        self.assertNotIn("markers", result)
        self.assertEqual(result["intervals"][0]["sequence"], 7)
        self.assertEqual(set(result["trace"]), {"pid", "process_start", "process_start_filetime", "frequency",
                                                "start", "end", "lost_events", "gaps", "pauses"})

    def test_filetime_is_exact_and_optional(self):
        # Neither value survives a round trip through a float.
        for created in (CREATED, 2 ** 63 - 1):
            result = json.loads(json.dumps(normalize(document(process_start_filetime=created))))
            self.assertEqual(result["process_start_filetime"], created)
            self.assertEqual(result["trace"]["process_start_filetime"], created)
        source = document()
        del source["process_start_filetime"]
        result = normalize(source)
        self.assertNotIn("process_start_filetime", result)
        self.assertNotIn("process_start_filetime", result["trace"])

    def test_delayed_restart_keeps_both_endpoints(self):
        source = document(pause(1020, 1022, 1090), intervals=[stage(1015, 1025), stage(1050, 1060)])
        rows = correlate_trace(normalize(source))["intervals"]
        self.assertEqual([(r["gc_overlap_low_ms"], r["gc_overlap_high_ms"]) for r in rows], [(2, 5), (0, 10)])

    def test_adjacent_and_zero_length_pauses(self):
        pauses = [[1020, 1025, 1030], [1030, 1030, 1030], [1030, 1032, 1040]]
        self.assertEqual(evidence([m for p in pauses for m in pause(*p)]), (pauses, []))

    def test_pauses_can_touch_the_coverage_edges(self):
        pauses = [[1000, 1001, 1002], [1095, 1098, 1100]]
        self.assertEqual(evidence([m for p in pauses for m in pause(*p)]), (pauses, []))

    def test_complete_trace_without_markers_is_an_observed_zero(self):
        result = correlate_trace(normalize(document()))
        self.assertEqual((result["observed"], result["intervals"][0]["gc_overlap_ms"]), (1, 0))

    def test_trace_that_starts_inside_a_suspension(self):
        whole = pause(1020, 1025, 1029)
        for lead in ([["GCRestartEEEnd", 1008]], [["GCRestartEEBegin", 1005], ["GCRestartEEEnd", 1008]]):
            with self.subTest(lead=lead):
                self.assertEqual(evidence(lead + whole), ([[1020, 1025, 1029]], [[1000, 1008]]))
        # It ended on the first covered tick, so nothing inside coverage is unknown.
        self.assertEqual(evidence([["GCRestartEEEnd", 1000]]), ([], []))

    def test_trace_that_ends_inside_a_suspension(self):
        whole = pause(1020, 1025, 1029)
        for tail in ([["pause_start", 1080]], [["pause_start", 1080], ["GCRestartEEBegin", 1085]]):
            with self.subTest(tail=tail):
                self.assertEqual(evidence(whole + tail), ([[1020, 1025, 1029]], [[1080, 1100]]))
        self.assertEqual(evidence(whole + [["pause_start", 1100]]), ([[1020, 1025, 1029]], []))

    def test_lone_restart_leaves_the_whole_trace_unknown(self):
        self.assertEqual(evidence([["GCRestartEEBegin", 1050]]), ([], [[1000, 1100]]))

    def test_loss_inside_a_suspension_is_never_paired_across(self):
        later = pause(1070, 1072, 1075)
        gaps = [[1030, 1040]]
        for tail in ([["GCRestartEEEnd", 1050]], [["GCRestartEEBegin", 1045], ["GCRestartEEEnd", 1050]]):
            with self.subTest(tail=tail):
                self.assertEqual(evidence([["pause_start", 1020]] + tail + later, gaps=gaps, lost_events=1),
                                 ([[1070, 1072, 1075]], [[1020, 1050]]))
        # A new pause_start shows that the earlier suspension ended during the loss.
        self.assertEqual(evidence([["pause_start", 1020]] + later, gaps=gaps),
                         ([[1070, 1072, 1075]], [[1020, 1040]]))

    def test_markers_inside_a_loss_window_are_not_used(self):
        markers = [["pause_start", 1030], ["GCRestartEEBegin", 1035], ["GCRestartEEEnd", 1040]]
        # The window holds tick 1030 but not tick 1040.
        self.assertEqual(evidence(markers + pause(1070, 1072, 1075), gaps=[[1030, 1040]]),
                         ([[1070, 1072, 1075]], [[1000, 1040]]))

    def test_silence_next_to_a_loss_is_unknown(self):
        # Nothing shows if the process was running or suspended throughout the silent part.
        gaps = [[1040, 1060]]
        self.assertEqual(evidence(pause(1020, 1025, 1029), gaps=gaps), ([[1020, 1025, 1029]], [[1040, 1100]]))
        self.assertEqual(evidence(pause(1070, 1072, 1075), gaps=gaps), ([[1070, 1072, 1075]], [[1000, 1060]]))
        self.assertEqual(evidence([["pause_start", 1020]], gaps=gaps), ([], [[1020, 1100]]))
        self.assertEqual(evidence(gaps=gaps), ([], [[1000, 1100]]))

    def test_gaps_are_sorted_and_merged(self):
        markers = pause(1010, 1012, 1014) + pause(1070, 1072, 1075)
        source = document(markers, gaps=[[1050, 1060], [1030, 1040], [1035, 1050]], lost_events=3,
                          intervals=[stage(1020, 1030), stage(1029, 1031), stage(1060, 1071)])
        trace = normalize(source)["trace"]
        self.assertEqual((trace["gaps"], trace["lost_events"]), ([[1030, 1060]], 3))
        self.assertEqual([r["gc_overlap_low_ms"] for r in correlate_trace(normalize(source))["intervals"]],
                         [0, None, 1])

    def test_loss_without_a_location_excludes_the_whole_trace(self):
        whole = pause(1020, 1025, 1029)
        # A partial suspension must not add a gap, because one gap would make the report
        # treat the rest of the trace as observed. Lost events also explain a broken order.
        for markers in ([], whole, whole + [["pause_start", 1080]], [["GCRestartEEEnd", 1008]],
                        [["pause_start", 1010]] + whole):
            with self.subTest(markers=markers):
                source = document(markers, lost_events=2, intervals=[stage(1021, 1028), stage(1040, 1050)])
                result = normalize(source)
                self.assertEqual((result["trace"]["lost_events"], result["trace"]["gaps"]), (2, []))
                self.assertEqual(result["trace"]["pauses"], [])
                self.assertEqual(correlate_trace(result)["observed"], 0)

    def test_broken_marker_order_is_rejected(self):
        start, restart, end = NAMES
        for markers, message in (
                ([[start, 1020], [start, 1021]], r"markers\[1\].*pause_start.*cannot follow pause_start.*gap"),
                ([[start, 1020], [end, 1025]], r"markers\[1\].*GCRestartEEEnd.*cannot follow pause_start"),
                ([[start, 1020], [restart, 1025], [restart, 1026]], r"markers\[2\].*cannot follow GCRestartEEBegin"),
                ([[restart, 1020], [start, 1025]], r"markers\[1\].*cannot follow GCRestartEEBegin"),
                # .NET can log a restart after the next suspension has begun.
                ([[start, 1020], [restart, 1025], [start, 1027], [end, 1028], [restart, 1030], [end, 1031]],
                 r"markers\[2\].*cannot follow GCRestartEEBegin"),
                (pause(1020, 1025, 1029) + [[end, 1030]], r"markers\[3\].*cannot follow GCRestartEEEnd"),
                (pause(1020, 1025, 1024), r"markers\[2\].*before the previous marker")):
            with self.subTest(markers=markers), self.assertRaisesRegex(ValueError, message):
                normalize(document(markers))

    def test_invalid_markers_are_rejected(self):
        for marker, message in ((["GCStart", 1020], "GCStart"), ([["pause_start"], 1020], "unknown name"),
                                (["pause_start", 1020.0], "integer"), (["pause_start", True], "integer"),
                                (["pause_start", "1020"], "integer"), (["pause_start", None], "integer"),
                                (["pause_start", 999], "coverage"), (["pause_start", 1101], "coverage"),
                                (["pause_start"], "pair"), (["pause_start", 1020, 1], "pair"),
                                ("ab", "pair"), (None, "pair")):
            with self.subTest(marker=marker), self.assertRaisesRegex(ValueError, r"markers\[0\].*" + message):
                normalize(document([marker]))

    def test_invalid_fields_are_rejected(self):
        for key, values in dict(
                pid=(0, -1, True, 42.0, "42", None), process_start=(-1, True, 950.0, None, 1001),
                frequency=(0, -1, True, 1000.0, None), process_start_filetime=(0, True, 1.5, None, str(CREATED)),
                start=(True, 1000.0, None, 1100, 1101), end=(True, 1100.0, None, 1000),
                lost_events=(-1, True, 0.0, None), markers=(None, {}, "markers"),
                gaps=(None, {}, [[1010]], [[1010, 1010]], [[1020, 1010]], [[999, 1010]], [[1090, 1101]],
                      [[1010, True]], [[1010.0, 1020]], [None], ["ab"]),
                intervals=(None, {}, [None], [dict(stage="poll", start=1020)], [stage(1020.0, 1021)],
                           [stage(1020, True)], [stage(1021, 1020)])).items():
            for value in values:
                with self.subTest(key=key, value=value), self.assertRaisesRegex(ValueError, key):
                    normalize({**document(), key: value})

    def test_missing_fields_are_rejected(self):
        # An omitted loss count or gap list is unknown, not zero.
        for key in ("pid", "process_start", "frequency", "start", "end", "lost_events", "gaps", "markers", "intervals"):
            source = document()
            del source[key]
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, f"missing.*{key}"):
                normalize(source)
        for source in (None, [], "text"):
            with self.subTest(source=source), self.assertRaisesRegex(ValueError, "object"):
                normalize(source)

    def test_observed_overlap_matches_a_known_timeline(self):
        rng = random.Random(42)
        observed = overlapping = 0
        for _ in range(500):
            suspensions, tick = [], 0
            while tick < 60:
                begin = tick + rng.randrange(13)
                restart = begin + rng.randrange(9)
                tick = restart + rng.randrange(7)
                suspensions.append((begin, restart, tick))
            gaps = []
            for _ in range(rng.randrange(3)):
                left = rng.randrange(10, 50)
                gaps.append([left, rng.randrange(left, 50) + 1])
            markers, lost = [], 0
            for name, tick in (marker for s in suspensions for marker in zip(NAMES, s)):
                if 10 <= tick <= 50:
                    if any(a <= tick < b for a, b in gaps) and rng.random() < .7:
                        lost += 1
                    else:
                        markers.append([name, tick])
            source = dict(pid=1, process_start=0, frequency=1000, start=10, end=50, lost_events=lost, gaps=gaps,
                          markers=markers, intervals=[stage(t, t + 1) for t in range(10, 50)])
            low = {t for begin, restart, _ in suspensions for t in range(begin, restart)}
            high = {t for begin, _, end in suspensions for t in range(begin, end)}
            for row in correlate_trace(normalize(source))["intervals"]:
                if row["gc_coverage"] == "observed":
                    observed += 1
                    overlapping += row["start"] in high
                    self.assertEqual((row["gc_overlap_low_ms"], row["gc_overlap_high_ms"]),
                                     (row["start"] in low, row["start"] in high), (source, row))
                elif not gaps:
                    # Without losses only a suspension cut off by the coverage is unknown.
                    self.assertIn(row["start"], high, (source, row))
        self.assertGreater(overlapping, 1000)
        self.assertGreater(observed - overlapping, 1000)

    def test_command_prints_only_the_document(self):
        source = document(pause(1020, 1025, 1029))
        output = io.StringIO()
        with mock.patch.object(Path, "read_text", return_value=json.dumps(source)), contextlib.redirect_stdout(output):
            gc_markers.main(["input.json"])
        self.assertEqual(json.loads(output.getvalue()), normalize(source))

    def test_command_reports_errors_without_output(self):
        for text in ("{", json.dumps(document([["GCStart", 1020]])),
                     json.dumps(document(intervals=[dict(stage(1021, 1028), value=float("nan"))]))):
            output = io.StringIO()
            with self.subTest(text=text), mock.patch.object(Path, "read_text", return_value=text), \
                    contextlib.redirect_stdout(output), self.assertRaisesRegex(SystemExit, "gc_markers: "):
                gc_markers.main(["input.json"])
            self.assertEqual(output.getvalue(), "")
        script = Path(gc_markers.__file__)
        run = subprocess.run([sys.executable, "-B", str(script), str(script.with_name("no-such-input.json"))],
                             capture_output=True, text=True)
        self.assertEqual((run.returncode, run.stdout), (1, ""))
        self.assertIn("no-such-input.json", run.stderr)


if __name__ == "__main__":
    unittest.main()
