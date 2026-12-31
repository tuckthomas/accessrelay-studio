import unittest
from pathlib import Path
from score import distribution, read, score


def turn(start, end, text, speaker, kind="single"):
    return dict(clip="fixture", start_ms=start, end_ms=end, text=text, speaker=speaker, kind=kind)


def line(row, shown, number, **changes):
    return {**row, "id": number, "shown_ms": shown, "final": True, **changes}


class ScoreTests(unittest.TestCase):
    def test_mixed_clip_with_missed_speech(self):
        a = dict(turn(200, 900, "Switch right!", "A"), icon_on_ms=100, icon_off_ms=1050)
        b = turn(1050, 1650, "cut", "B", "no_hud")
        c = turn(3000, 63000, "", "", "game")
        predictions = [line(a, 710, 1, final=False, text="switch"),
                       line(a, 1400, 1, text="switch left"),
                       line(turn(5000, 6300, "noise", "Speaker"), 6800, 2)]
        result = score([a, b, c], predictions)
        self.assertEqual(result["wer"], 2 / 3)
        self.assertEqual(result["speaker_accuracy"]["single"]["rate"], 1)
        self.assertEqual(result["speaker_accuracy"]["overlap_no_hud"]["rate"], 0)
        self.assertEqual(result["speech_end_to_final_ms"]["p95"], 500)
        self.assertEqual(result["speech_start_to_first_interim_ms"]["p50"], 510)
        self.assertEqual(result["icon_on_minus_speech_start_ms"]["p50"], -100)
        self.assertEqual(result["icon_off_minus_speech_end_ms"]["p95"], 150)
        self.assertEqual(result["false_finals_per_minute"], 1)

    def test_attribution_does_not_use_name_for_alignment(self):
        a = turn(250, 900, "quick", "A", "overlap")
        b = turn(250, 900, "over here", "B", "overlap")
        swapped = [line(b, 1200, 2, speaker="A"), line(a, 1250, 1, speaker="B")]
        result = score([a, b], swapped)
        self.assertEqual(result["speaker_accuracy"]["overlap_no_hud"]["rate"], 0)
        self.assertIsNone(result["speaker_accuracy"]["single"]["rate"])
        self.assertIsNone(result["false_finals_per_minute"])
        self.assertEqual(distribution(range(1, 101))["p95"], 95)

    def test_invalid_input(self):
        a = turn(100, 800, "hello", "A")
        with self.assertRaises(ValueError):
            score([a], [line(a, 840, 1), line(a, 1000, 1)])
        with self.assertRaises(ValueError):
            score([a, turn(650, 1000, "", "", "game")], [])
        with self.assertRaises(ValueError):
            read(Path(__file__))


if __name__ == "__main__":
    unittest.main()
