"""Recorded decoder logs, including warmup loss, source gaps and GC ambiguity."""
import json
import math
import unittest

if __package__:
    from .recorded_decode import analyze, compare
else:
    from recorded_decode import analyze, compare


def trial(rust=False, *, process=1, omit=(), count=8):
    epoch = 2**53 + process * 10_000 + (3000 if rust else 0)
    start = epoch + 1000
    rows = []
    order = 0
    for index in range(count):
        target = epoch if index == 0 else start + (index - 1) * 16 + (100 if index > 3 else 0)
        present = index not in omit
        order += int(present)
        rows.append(dict(sequence=index, pts=2000 + index * 1000, target=target, submitted=target + 1,
                         decoded=target + 4 if present else 0, completed=target + 6 if present else 0,
                         order=order if present else 0, tier=int(rust and present), pixels=None,
                         thumbnail="A" * 64 if present and index % 60 == 0 else None))
    stop = rows[-1]["submitted"] + 9
    warm_loss = int(0 in omit)
    header = dict(backend="rust" if rust else "gstreamer", full=False, ring=False, highRes=True,
                  pixelProbe=False, primed=True, pid=process + int(rust), process_start_filetime=epoch - 1,
                  frequency=1000, processors=16, startTicks=start, endTicks=stop,
                  seconds=(stop-start) / 1000, warmupFrames=1, warmupMissing=warm_loss,
                  inputFrames=count, totalDelivered=order, delivered=order - 1 + warm_loss,
                  missing=len(omit)-warm_loss, unmatched=0, duplicates=0, cpu_pct=1.0,
                  system_cpu_pct=20.0, allocated_mib_sec=0.5, process_bytes_per_frame=200,
                  process_pause_ms=0, gen0=0, gen1=0, gen2=0, privateStart=500, privateEnd=550,
                  workingSetStart=300, workingSetEnd=400)
    return [header] + rows


def markers(header):
    start = header["startTicks"]
    identity = dict(pid=header["pid"], process_start_filetime=header["process_start_filetime"],
                    frequency=1000, process_start=start-1002)
    return {**identity, "intervals": [], "trace": dict(
        **identity, start=start, end=header["endTicks"], lost_events=0, gaps=[],
        pauses=[[start+2, start+3, start+5]])}


def run(rows, trace=None):
    return analyze(map(json.dumps, rows), rows[0]["backend"], trace)[0]


def pair(a, b, x=None, y=None):
    return ((map(json.dumps, a), x), (map(json.dumps, b), y))


class DecoderTests(unittest.TestCase):
    def test_startup_loss_never_becomes_a_timed_drop(self):
        output = run(trial(omit=(0, 3)))
        self.assertEqual((1, 1, 6), (output["warmupMissing"], output["missing"], output["delivered"]))
        self.assertEqual(6, output["milliseconds"]["decode"]["n"])
        self.assertEqual(7, output["milliseconds"]["submission_lag"]["n"])
        self.assertEqual(5, output["milliseconds"]["completion_interval"]["n"])
        self.assertEqual({"nonconsecutive_inputs": 1}, output["long_completion_intervals"])
        self.assertIsNone(output["gc"])

    def test_input_gaps_and_reversed_pts_use_the_acquisition_clock(self):
        rows = trial()
        rows[4]["pts"], rows[5]["pts"] = rows[5]["pts"], rows[4]["pts"]
        output = run(rows)
        self.assertEqual(1, output["reversed_input_pts"])
        self.assertEqual(116, output["milliseconds"]["input_interval"]["maximum"])
        self.assertEqual({"long_input_interval": 1}, output["long_completion_intervals"])

    def test_exact_ticks_and_late_endpoints(self):
        rows = trial()
        result = run(rows, markers(rows[0]))
        self.assertEqual({"observed": 34}, result["gc"]["stage_coverage"])
        self.assertEqual(3, result["gc"]["duration_ms"]["decode_both"]["p50"])
        self.assertEqual(2, result["gc"]["duration_ms"]["vision_upper_only"]["p50"])

    def test_missing_coverage_is_unknown(self):
        rows = trial()
        trace = markers(rows[0])
        trace["trace"].update(lost_events=5, pauses=[])
        self.assertEqual({"trace_gap": 34}, run(rows, trace)["gc"]["stage_coverage"])
        self.assertFalse(run(rows, trace)["gc"]["duration_ms"])
        start = rows[0]["startTicks"]
        trace["trace"].update(start=start+1, gaps=[[start+4, start+6]])
        coverage = run(rows, trace)["gc"]["stage_coverage"]
        self.assertEqual({"outside_trace": 1, "trace_gap": 2, "observed": 31}, coverage)

    def test_mixed_identity_rejected(self):
        rows = trial()
        for key in ("pid", "frequency", "process_start_filetime", "process_start"):
            trace = markers(rows[0])
            trace["trace"][key] += 1
            with self.assertRaises(ValueError, msg=key):
                run(rows, trace)

    def test_no_duplicate_or_lost_inputs(self):
        rows = trial()
        with self.assertRaises(ValueError):
            run(rows[:-1])
        with self.assertRaises(ValueError):
            run(rows + [rows[-1]])
        for key in ("pts", "order", "target", "sequence", "submitted", "decoded", "completed"):
            rows = trial()
            rows[4][key] = rows[3][key]
            with self.assertRaises(ValueError, msg=key):
                run(rows)

    def test_bad_counters_are_rejected(self):
        for key in ("missing", "warmupMissing", "delivered", "totalDelivered", "seconds", "endTicks"):
            rows = trial()
            rows[0][key] += 1
            with self.assertRaises(ValueError, msg=key):
                run(rows)
        rows = trial(omit=(3,))
        rows[4]["completed"] = 55
        with self.assertRaises(ValueError):
            run(rows)

    def test_invalid_metrics_and_booleans(self):
        for key, value in (("highRes", 1), ("frequency", True), ("pid", False),
                           ("gen1", -1), ("cpu_pct", math.nan), ("primed", False)):
            rows = trial()
            rows[0][key] = value
            with self.assertRaises(ValueError, msg=key):
                run(rows)
        rows = trial()
        rows[1]["tier"] = 1
        with self.assertRaises(ValueError):
            run(rows)

    def test_timed_thumbnails_report_missing_and_mismatched_separately(self):
        a, b = trial(count=121), trial(True, count=121, omit=(60,))
        b[121]["thumbnail"] = "F" * 64
        output = compare([pair(a, b)])["trials"][0]
        self.assertEqual(dict(scheduled=2, common=1, mismatches=1,
                              missing_gstreamer=0, missing_rust=1), output["thumbnails"])

    def test_pixel_validation(self):
        rows = trial()
        rows[0]["pixelProbe"] = True
        with self.assertRaises(ValueError):
            run(rows)
        rows[1]["pixels"] = dict(Different=3, AboveOne=2, Peak=2, Total=5)
        self.assertEqual(2, run(rows)["pixels"]["above_one"])
        rows[1]["pixels"]["Total"] = 3
        with self.assertRaises(ValueError):
            run(rows)

    def test_pairing_catches_reuse_and_changed_input(self):
        for key in ("ring", "highRes", "processors"):
            a, b = trial(), trial(True)
            b[0][key] = 8 if key == "processors" else not b[0][key]
            with self.assertRaises(ValueError, msg=key):
                compare([pair(a, b)])
        a, b = trial(), trial(True)
        with self.assertRaises(ValueError):
            compare([pair(a, b), pair(a, b)])
        with self.assertRaises(ValueError):
            compare([pair(a, b, markers(a[0]))])
        b[4]["pts"] += 100
        with self.assertRaises(ValueError):
            compare([pair(a, b)])

    def test_paired_deltas_keep_nulls_and_equal_trial_weights(self):
        a, b, c, d = trial(), trial(True), trial(process=4), trial(True, process=4)
        a[0]["cpu_pct"], b[0]["cpu_pct"] = 2, 8
        c[0]["cpu_pct"], d[0]["cpu_pct"] = 2, 1
        d[0]["system_cpu_pct"] = None
        results = compare([pair(a, b), pair(c, d)])["variation"]
        self.assertEqual(2.5, results["cpu_pct"]["paired_rust_minus_gstreamer"]["median"])
        self.assertIsNone(results["system_cpu_pct"])


if __name__ == "__main__":
    unittest.main()
