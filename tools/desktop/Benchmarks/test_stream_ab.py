import unittest
from stream_ab import compare, correlate_trace, report, schedule, summary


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
