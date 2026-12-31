"""Score private replay annotations. Inputs and individual predictions stay local."""
import argparse
import json
import math
from pathlib import Path
import re
import unicodedata


def words(text):
    return re.findall(r"[^\W_]+", unicodedata.normalize("NFKC", text).casefold())


def distance(left, right):
    """Word-level edit distance in linear space."""
    if len(right) > len(left):
        return distance(right, left)
    row = list(range(len(right) + 1))
    for i, a in enumerate(left, 1):
        new = [i]
        for j, b in enumerate(right, 1):
            new.append(min(new[-1] + 1, row[j] + 1, row[j - 1] + (a != b)))
        row = new
    return row[-1]


def distribution(values):
    values = sorted(values)
    return {"count": len(values), **{
        f"p{q}": values[math.ceil(q * len(values) / 100) - 1] if values else None
        for q in (50, 95)}}


def group(rows, truth):
    by_clip = {}
    for row in rows:
        clip = row["clip"]
        a, b = row["start_ms"], row["end_ms"]
        if not isinstance(clip, str) or not clip or not (0 <= a < b < math.inf):
            raise ValueError("Invalid clip identifier or time span")
        if not truth or row["kind"] != "game":
            if not row["speaker"].strip() or not words(row["text"]):
                raise ValueError("Missing speaker or speech")
        if truth:
            if row["kind"] not in ("single", "overlap", "no_hud", "game"):
                raise ValueError("Unknown reference condition")
            for key in ("icon_on_ms", "icon_off_ms"):
                if key in row and not (0 <= row[key] < math.inf):
                    raise ValueError("Invalid icon timestamp")
        elif not (a <= row["shown_ms"] < math.inf) or not isinstance(row["final"], bool):
            raise ValueError("Invalid displayed prediction")
        by_clip.setdefault(clip, []).append(row)
    for lines in by_clip.values():
        lines.sort(key=lambda r: (r["start_ms"], r["end_ms"]))
    return by_clip


def match(turns, predictions):
    # One-to-one. Never match on speaker names, which would inflate attribution.
    candidates = []
    for i, t in enumerate(turns):
        for j, p in enumerate(predictions):
            intersection = min(t["end_ms"], p["end_ms"]) - max(t["start_ms"], p["start_ms"])
            if intersection <= 0:
                continue
            union = max(t["end_ms"], p["end_ms"]) - min(t["start_ms"], p["start_ms"])
            x, y = words(t["text"]), words(p["text"])
            similarity = 1 - distance(x, y) / max(len(x), len(y))
            candidates.append((-(intersection / union + similarity), i, j))
    used, pairs = set(), {}
    for _, i, j in sorted(candidates):
        if i not in pairs and j not in used:
            pairs[i] = predictions[j]
            used.add(j)
    return pairs


def score(reference, displayed):
    refs, outputs = group(reference, True), group(displayed, False)
    if not refs or outputs.keys() - refs.keys():
        raise ValueError("Missing reference annotations for one or more clips")
    errors = word_count = game_ms = false_lines = 0
    total = {"single": 0, "overlap_no_hud": 0}
    correct = dict(total)
    latency, interim, onset, offset = [], [], [], []
    for clip, rows in refs.items():
        turns = [r for r in rows if r["kind"] != "game"]
        game = [r for r in rows if r["kind"] == "game"]
        for g in game:
            if any(r is not g and min(g["end_ms"], r["end_ms"]) > max(g["start_ms"], r["start_ms"]) for r in rows):
                raise ValueError("Game-only intervals must not overlap any reference interval")
            game_ms += g["end_ms"] - g["start_ms"]
        predictions, first = [], {}
        for line in outputs.get(clip, []):
            if not line["final"]:
                key = line["id"]
                first[key] = min(first.get(key, math.inf), line["shown_ms"])
                continue
            center = (line["start_ms"] + line["end_ms"]) / 2
            if any(g["start_ms"] <= center < g["end_ms"] for g in game):
                false_lines += 1
            else:
                predictions.append(line)
        final_ids = [p["id"] for p in outputs.get(clip, []) if p["final"]]
        if len(set(final_ids)) != len(final_ids):
            raise ValueError("Multiple final lines with the same ID")
        expected = [w for r in turns for w in words(r["text"])]
        actual = [w for p in predictions for w in words(p["text"])]
        errors += distance(expected, actual)
        word_count += len(expected)
        pairs = match(turns, predictions)
        for i, r in enumerate(turns):
            kind = "single" if r["kind"] == "single" else "overlap_no_hud"
            total[kind] += 1
            if "icon_on_ms" in r:
                onset.append(r["icon_on_ms"] - r["start_ms"])
            if "icon_off_ms" in r:
                offset.append(r["icon_off_ms"] - r["end_ms"])
            if i not in pairs:
                continue
            p = pairs[i]
            if r["speaker"].strip().casefold() == p["speaker"].strip().casefold():
                correct[kind] += 1
            latency.append(p["shown_ms"] - r["end_ms"])
            if p["id"] in first:
                interim.append(first[p["id"]] - r["start_ms"])
    return {
        "clips": len(refs),
        "reference_words": word_count,
        "word_errors": errors,
        "wer": errors / word_count if word_count else None,
        "speaker_accuracy": {
            k: {"turns": n, "correct": correct[k], "rate": correct[k] / n if n else None}
            for k, n in total.items()},
        "speech_end_to_final_ms": distribution(latency),
        "speech_start_to_first_interim_ms": distribution(interim),
        "icon_on_minus_speech_start_ms": distribution(onset),
        "icon_off_minus_speech_end_ms": distribution(offset),
        "game_audio_ms": game_ms,
        "false_finals": false_lines,
        "false_finals_per_minute": false_lines * 60000 / game_ms if game_ms else None,
    }


def read(path):
    path = Path(path).resolve(strict=True)
    if any((folder / ".git").exists() for folder in path.parents):
        raise ValueError("Keep private annotations and predictions outside Git repositories")
    with path.open(encoding="utf-8-sig") as file:
        return [json.loads(line) for line in file if line.strip()]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("truth")
    parser.add_argument("predictions")
    args = parser.parse_args()
    try:
        print(json.dumps(score(read(args.truth), read(args.predictions)), indent=2, allow_nan=False))
    except (ValueError, TypeError, AttributeError, KeyError, OSError) as exc:
        parser.error(f"Check private benchmark paths, fields and timestamps ({type(exc).__name__}).")
