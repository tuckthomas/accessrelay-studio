"""Reproducible impairment schedules and paired AccessRelay media comparisons.

One JSON object per pass per line. Required keys: backend, pair, fixture, profile,
workload, metrics. Matching fixture strings must include hardware, adapter/driver,
game, resolution, controller profile and input trace. Put raw observations (arrays)
in metrics. Never supply zeros for unavailable measurements. Run --schema for keys.
"""
import argparse
from bisect import bisect_left, bisect_right
import csv
import json
import math
import random
from pathlib import Path
from statistics import median

PROFILES = ("lan", "single-0.1", "single-1", "burst", "jitter")
WORKLOADS = ("idle", "active", "recording", "pose", "controller-only", "direct", "window", "combined")
GROUPS = (
    ("Vision", ("vision_ms",)),
    ("Controller to screen", ("physical_to_photon_ms",)),
    ("Loss recovery", ("single_recovery_ms", "burst_recovery_ms")),
    ("Pacing", ("present_interval_ms", "dxgi_drops")),
    ("Load", ("cpu_pct", "system_cpu_pct", "gpu_pct", "delivered_frames")),
    ("Process GC", ("process_pause_ms", "process_gen0", "process_gen1", "process_gen2",
                    "process_private_mib", "process_bytes_per_frame")),
    ("Engine", ("decode_interval_ms", "predict_interval_ms", "input_interval_ms", "handoff_ms",
                "deadline_late_ms", "missed_deadlines", "queue_depth", "dropped_frames",
                "process_gen2_loh_mib", "native_allocated_mib", "engine_cpu_pct", "webview_cpu_pct",
                "speech_cpu_pct", "speaker_cpu_pct", "narration_cpu_pct", "audio_gaps")),
    ("Memory", ("working_set_mib", "vram_mib", "allocated_mib_sec")),
    ("Connection", ("first_decode_ms",)),
    ("Recording", ("vision_delta_ms", "skipped_pct")),
    ("Reliability", ("soak_hours", "crashes", "leaks", "reconnect_failures",
                     "voice_failures", "display_change_failures")),
)
METRICS = {key for _, keys in GROUPS for key in keys}


def schedule(profile, count, seed):
    """Zero-based video RTP ordinals, before retransmission. Delay each independently."""
    if count < 1 or profile not in PROFILES:
        raise ValueError("invalid impairment profile")
    rng = random.Random(seed)
    drop = set()
    if profile.startswith("single"):
        # One isolated loss in each complete block, never at either boundary.
        block = 1000 if profile == "single-0.1" else 100
        drop = {i + rng.randrange(1, block - 1) for i in range(0, count - block + 1, block)}
    elif profile == "burst":
        for i in range(0, count - 299, 300):
            start = i + rng.randrange(1, 297)
            drop.update(range(start, start + 3))
    for i in range(count):
        yield i, int(i in drop), rng.randint(5, 20) if profile == "jitter" else 0


def summary(values):
    v = sorted(values)
    if not v or any(type(x) not in (int, float) or not math.isfinite(x) for x in v):
        raise ValueError("measurements must be nonempty finite number arrays")
    return median(v), v[math.ceil(len(v) * .95) - 1], v[math.ceil(len(v) * .99) - 1]


def compare(rows):
    pairs = {}
    for r in rows:
        if r["profile"] not in PROFILES or r["workload"] not in WORKLOADS:
            raise ValueError("unknown workload/profile")
        if not isinstance(r["fixture"], str) or not r["fixture"].strip() or any(c in r["fixture"] for c in "|\r\n"):
            raise ValueError("specify a consistent single-line fixture ID")
        if type(r["pair"]) not in (int, str) or not str(r["pair"]).strip():
            raise ValueError("missing pair ID")
        key = (r["fixture"], r["profile"], r["workload"], str(r["pair"]))
        backend = r["backend"]
        if backend not in ("rust", "gstreamer") or backend in pairs.setdefault(key, {}):
            raise ValueError(f"invalid or duplicate backend {key}")
        if not r["metrics"] or not r["metrics"].keys() <= METRICS:
            raise ValueError("unknown or empty metric set")
        for k, v in r["metrics"].items():
            if not isinstance(v, list) or (k in GROUPS[-1][1] and len(v) != 1):
                raise ValueError("use arrays and one reliability total per pass")
            if k != "vision_delta_ms" and any(type(x) not in (int, float) or x < 0 for x in v):
                raise ValueError("only vision_delta_ms can be negative")
        pairs[key][backend] = {k: summary(v) for k, v in r["metrics"].items()}
    matched = {}
    missing = 0
    for (fixture, profile, work, _), pair in pairs.items():
        if len(pair) != 2:
            missing += 1
            continue
        a, b = pair["gstreamer"], pair["rust"]
        missing += len(a.keys() ^ b.keys())
        for k in a.keys() & b.keys():
            matched.setdefault((fixture, profile, work, k), []).append((a[k], b[k]))
    return matched, missing


def report(rows):
    matched, missing = compare(rows)
    lines = ["# Native player comparison", "",
             "Values are medians of per-pass p50 / p95 / p99. Deltas are paired Rust minus GStreamer.",
             f"Unpaired passes or unmatched measurements excluded: {missing}.", "",
             "| Metric | Fixture, profile, workload | Pairs | GStreamer | Rust | Paired delta | Assessment |",
             "|---|---|---:|---:|---:|---:|---|"]
    def fmt(values):
        return " / ".join(f"{v:.4g}" for v in values)
    for index, (title, keys) in enumerate(GROUPS, 1):
        for key in keys:
            datasets = [(k, v) for k, v in sorted(matched.items()) if k[-1] == key]
            if not datasets:
                lines.append(f"| {index}. {title} / {key} | — | 0 | — | — | — | Missing |")
            for (fixture, profile, work, _), trials in datasets:
                groups = list(zip(*trials))
                def per_pass(group):
                    return [median(v) for v in zip(*group)]
                a, b = map(per_pass, groups)
                delta = per_pass([[y-x for x, y in zip(left, right)] for left, right in trials])
                status = "Under 3 pairs" if len(trials) < 3 else "Review"
                # A lone crash cannot disappear into a median across runs.
                if title == "Reliability":
                    if key == "soak_hours":
                        if any(v[0] < 2 for group in groups for v in group):
                            status = "Short soak"
                    elif any(v[2] > 0 for group in groups for v in group):
                        status = "Failure observed"
                if len(trials) >= 3 and key in ("vision_ms", "single_recovery_ms", "burst_recovery_ms",
                                               "present_interval_ms", "dxgi_drops"):
                    status = "Regression" if any(x > 0 for x in delta[1:]) else "Tails match or improve"
                lines.append(f"| {index}. {title} / {key} | {fixture}, {profile}, {work} | {len(trials)} | "
                             f"{fmt(a)} | {fmt(b)} | {fmt(delta)} | {status} |")
    lines += ["", "**HOLD** until joint review of all metric groups, repeated matched workloads, two-hour soaks,",
              "physical trials, voice, reconnects, adapter changes, GPU validation, WARP and cross-vendor evidence."]
    return "\n".join(lines) + "\n"


def _trace_bounds(trace, identity):
    """Parse paired restart markers and return a coverage classifier."""
    if any(type(trace[key]) is not int or trace[key] != n for key, n in identity.items()):
        raise ValueError("GC trace belongs to another process lifetime or QPC clock")
    start, end, pauses = trace["start"], trace["end"], trace["pauses"]
    gaps, lost = trace.get("gaps", []), trace.get("lost_events", 0)
    if (type(start) is not int or type(end) is not int or end <= start
            or not isinstance(pauses, list) or not isinstance(gaps, list)
            or type(lost) is not int or lost < 0):
        raise ValueError("invalid pause coverage")
    # A loss count alone cannot locate any safe interval.
    missing = []
    for pair in gaps:
        if (not isinstance(pair, (tuple, list)) or len(pair) != 2
                or any(type(t) is not int for t in pair) or not start <= pair[0] < pair[1] <= end):
            raise ValueError("invalid missing trace range")
        missing.append(tuple(pair))
    if lost and not missing:
        missing.append((start, end))
    # Prefix maximum covers overlapping, nested and unsorted loss windows.
    starts, ends = [], []
    for left, right in sorted(missing):
        starts.append(left)
        ends.append(max(right, ends[-1]) if ends else right)

    def coverage(row):
        left, right = row["start"], row["end"]
        if left < start or right > end or left >= end:
            return "outside_trace"
        i = bisect_left(starts, right) - 1 if left < right else bisect_right(starts, left) - 1
        if i >= 0 and ends[i] > left:
            return "trace_gap"
        return "observed"

    early, late = [], []
    for pause in pauses:
        if (not isinstance(pause, (tuple, list)) or len(pause) not in (2, 3)
                or any(type(t) is not int for t in pause)):
            raise ValueError("expected [pause_start, resume] or [pause_start, restart_begin, restart_end]")
        begin, restart, resumed = pause[0], pause[1], pause[-1]
        if not begin <= restart <= resumed:
            raise ValueError("invalid pause or restart order")
        early.append((begin, restart))
        late.append((begin, resumed))
    return early, late, coverage


def _overlap_summary(rows, key):
    groups = {}
    for row in rows:
        overlap = row[key]
        if row["gc_coverage"] != "observed":
            category = "unobserved"
        elif overlap is None:
            category = "endpoint_sensitive"
        else:
            category = "overlap" if overlap else "no_overlap"
        group = groups.setdefault(row["stage"], {}).setdefault(category, [])
        group.append(row["duration_ms"])
    return {name: {key: dict(count=len(values), duration_ms=dict(
        zip(("p50", "p95", "p99"), summary(values)))) for key, values in buckets.items()}
        for name, buckets in groups.items()}


def correlate_trace(document):
    """One process and QPC timeline. Exclude gaps before both overlap passes."""
    if __package__:
        from .gc_overlap import correlate
    else:
        from gc_overlap import correlate
    identity = {key: document[key] for key in ("pid", "process_start", "frequency")}
    if any(type(n) is not int or n < 0 for n in identity.values()) or not identity["pid"]:
        raise ValueError("invalid process or clock identity")
    intervals, trace = document["intervals"], document.get("trace")
    if not isinstance(intervals, list):
        raise ValueError("intervals must be an array")
    # Validate every interval, including unobserved rows, without inferring zero.
    frequency = identity["frequency"]
    rows = correlate(intervals, None, frequency)
    if trace is not None:
        early, late, coverage = _trace_bounds(trace, identity)
    observed = []
    for row in rows:
        if row["start"] < identity["process_start"] or not row["stage"].strip():
            raise ValueError("interval outside process lifetime or missing stage")
        if any(key in row and (type(row[key]) is not int or row[key] != n) for key, n in identity.items()):
            raise ValueError("mixed process lifetimes or clocks")
        row["gc_coverage"] = "missing_trace" if trace is None else coverage(row)
        row["gc_overlap_low_ms"] = row["gc_overlap_high_ms"] = None
        if row["gc_coverage"] == "observed":
            observed.append(row)
    if observed:
        low = correlate(observed, early, frequency)
        high = low if early == late else correlate(observed, late, frequency)
        for row, a, b in zip(observed, low, high):
            row["gc_overlap_low_ms"] = a["gc_overlap_ms"]
            row["gc_overlap_high_ms"] = b["gc_overlap_ms"]
            if a["gc_overlap_ms"] == b["gc_overlap_ms"]:
                row["gc_overlap_ms"] = a["gc_overlap_ms"]
    return {**identity, "intervals": rows, "observed": len(observed), "excluded": len(rows) - len(observed),
            "by_stage": _overlap_summary(rows, "gc_overlap_ms"),
            "by_stage_low": _overlap_summary(rows, "gc_overlap_low_ms"),
            "by_stage_high": _overlap_summary(rows, "gc_overlap_high_ms")}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--seed", type=int, default=20261225)
    parser.add_argument("--packets", type=int, default=10000)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--profiles", type=Path)
    action.add_argument("--compare", type=Path)
    action.add_argument("--correlate", type=Path)
    action.add_argument("--schema", action="store_true")
    args = parser.parse_args()
    if args.profiles:
        args.profiles.mkdir(exist_ok=True, parents=True)
        for p in PROFILES:
            with (args.profiles / f"{p}.csv").open("w", newline="") as f:
                writer = csv.writer(f)
                writer.writerow(["ordinal", "drop", "delay_ms"])
                writer.writerows(schedule(p, args.packets, args.seed))
    elif args.correlate:
        document = json.loads(args.correlate.read_text(encoding="utf-8-sig"))
        print(json.dumps(correlate_trace(document), allow_nan=False))
    elif args.compare:
        print(report(json.loads(s) for s in args.compare.read_text(encoding="utf-8-sig").splitlines() if s.strip()))
    else:
        print(json.dumps(dict(profiles=PROFILES, workloads=WORKLOADS, metrics=GROUPS), indent=2))


if __name__ == "__main__":
    main()
