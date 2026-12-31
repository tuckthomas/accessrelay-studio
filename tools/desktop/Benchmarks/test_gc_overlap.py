import random
import unittest
from gc_overlap import correlate


def interval(start, end, stage="decode"):
    return dict(start=start, end=end, stage=stage)


def overlaps(intervals, pauses, frequency=1000):
    """At the default 1000 Hz, one tick is one millisecond."""
    return [row["gc_overlap_ms"] for row in correlate(intervals, pauses, frequency)]


class Tests(unittest.TestCase):
    def test_edge_contact(self):
        stage = [interval(10, 20)]
        self.assertEqual(overlaps(stage, [(0, 10), (20, 30)]), [0])
        self.assertEqual(overlaps(stage, [(0, 11)]), [1])
        self.assertEqual(overlaps(stage, [(19, 30)]), [1])

    def test_empty_ranges(self):
        self.assertEqual(overlaps([interval(10, 20)], [(15, 15)]), [0])
        row, = correlate([interval(15, 15)], [(10, 20)], 1000)
        self.assertEqual((row["duration_ms"], row["gc_overlap_ms"]), (0, 0))

    def test_containment(self):
        self.assertEqual(overlaps([interval(0, 100)], [(40, 50)]), [10])
        self.assertEqual(overlaps([interval(40, 50)], [(0, 100)]), [10])
        self.assertEqual(overlaps([interval(40, 50)], [(40, 50)]), [10])

    def test_partial_overlap(self):
        stage = [interval(10, 20)]
        self.assertEqual(overlaps(stage, [(5, 12)]), [2])
        self.assertEqual(overlaps(stage, [(17, 25)]), [3])
        self.assertEqual(overlaps(stage, [(5, 12), (17, 25)]), [5])

    def test_unsorted_and_duplicate_pauses_count_once(self):
        # These merge to 10-45 and 60-70.
        pauses = [(60, 70), (10, 30), (10, 30), (20, 40), (40, 45), (12, 15)]
        self.assertEqual(overlaps([interval(0, 100)], pauses), [45])
        self.assertEqual(overlaps([interval(0, 100)], pauses[::-1]), [45])
        self.assertEqual(overlaps([interval(42, 65)], pauses), [8])

    def test_pause_spans_adjacent_stages(self):
        rows = correlate([interval(0, 10), interval(10, 25, "present")], [(6, 18)], 1000)
        self.assertEqual([(r["stage"], r["duration_ms"], r["gc_overlap_ms"]) for r in rows],
                         [("decode", 10, 4), ("present", 15, 8)])

    def test_large_ticks_stay_exact(self):
        # A float cannot represent neighboring ticks at this size.
        base = 2 ** 63 + 1
        stage = [interval(base, base + 166_667)]
        row, = correlate(stage, [(base + 1, base + 10_001)], 10_000_000)
        self.assertEqual((row["duration_ms"], row["gc_overlap_ms"]), (16.6667, 1))
        self.assertEqual(overlaps(stage, [(base + 3, base + 4)], 10_000_000), [0.0001])

    def test_missing_trace_differs_from_empty_trace(self):
        stage = [interval(10, 20)]
        missing, = correlate(stage, None, 1000)
        self.assertIsNone(missing["gc_overlap_ms"])
        self.assertEqual(missing["duration_ms"], 10)
        observed, = correlate(stage, [], 1000)
        self.assertIsNotNone(observed["gc_overlap_ms"])
        self.assertEqual(observed["gc_overlap_ms"], 0)
        self.assertEqual(correlate([], None, 1000), [])
        self.assertEqual(correlate([], [(0, 10)], 1000), [])

    def test_order_and_input_are_preserved(self):
        stages = [dict(interval(50, 60, "present"), frame=7), interval(0, 10), interval(5, 55)]
        copies = [dict(s) for s in stages]
        pauses = [(52, 58), (8, 9)]
        rows = correlate(iter(stages), iter(pauses), 1000)
        self.assertEqual(rows, [dict(copies[0], duration_ms=10, gc_overlap_ms=6),
                                dict(copies[1], duration_ms=10, gc_overlap_ms=1),
                                dict(copies[2], duration_ms=50, gc_overlap_ms=4)])
        self.assertEqual(stages, copies)
        self.assertEqual(pauses, [(52, 58), (8, 9)])

    def test_matches_counting_every_tick(self):
        rng = random.Random(23)

        def ranges(longest):
            starts = [rng.randrange(-20, 80) for _ in range(rng.randrange(10))]
            return [(s, s + rng.randrange(longest)) for s in starts]

        for _ in range(200):
            pauses = ranges(12)
            stages = [interval(s, e) for s, e in ranges(40)]
            paused = {tick for s, e in pauses for tick in range(s, e)}
            expected = [sum(tick in paused for tick in range(s["start"], s["end"])) for s in stages]
            self.assertEqual(overlaps(stages, pauses), expected)

    def test_invalid_input(self):
        good = interval(10, 20)
        for frequency in (0, -1, 1000.0, True, None):
            with self.subTest(frequency=frequency), self.assertRaises(ValueError):
                correlate([good], [], frequency)
        for bad in (interval(20, 10), interval(10.0, 20), interval(10, None),
                    interval(False, 20), interval(10, 20, None)):
            for pauses in ([], None):
                with self.subTest(interval=bad, pauses=pauses), self.assertRaises(ValueError):
                    correlate([good, bad], pauses, 1000)
        for pause in ((20, 10), (10.0, 20), (10, None), (10,), (10, 20, 30)):
            with self.subTest(pause=pause), self.assertRaises(ValueError):
                correlate([good], [(0, 5), pause], 1000)
        with self.assertRaises(KeyError):
            correlate([dict(start=10, end=20)], [], 1000)


if __name__ == "__main__":
    unittest.main()
