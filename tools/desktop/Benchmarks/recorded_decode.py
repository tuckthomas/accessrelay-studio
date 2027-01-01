"""Validate and compare WindowsVerification --recorded-decode logs offline.

Supply one --pair BASELINE CANDIDATE per trial, always baseline first even
when the candidate ran first. Optionally give a matching --gc BASELINE CANDIDATE
for every pair, using the normalized output of gc_markers.py. One homogeneous
workload per invocation. No source PTS, pixels, absolute paths or PIDs in output.
"""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
import math
from pathlib import Path
import re
import struct
from typing import NamedTuple

if __package__:
    from .stream_ab import _same_process, correlate_trace, summary
else:
    from stream_ab import _same_process, correlate_trace, summary


class Sample(NamedTuple):
    index: int
    target: int
    sent: int
    decoded: int
    completed: int
    order: int


def _int(row, key, minimum=0):
    value = row.get(key)
    if type(value) is not int or not minimum <= value < 2**63:
        raise ValueError(f"invalid {key}")
    return value


def _stats(data):
    if not data:
        return None
    median, p95, p99 = summary(data)
    return dict(n=len(data), p50=median, p95=p95, p99=p99, maximum=max(data))


def _header(row, backend):
    if not isinstance(row, dict) or backend not in ("gstreamer", "rust") or row.get("backend") != backend:
        raise ValueError("incorrect decoder label")
    for key in ("full", "ring", "highRes", "pixelProbe"):
        if type(row.get(key)) is not bool:
            raise ValueError(f"missing condition {key}")
    if row.get("primed") is not True:
        raise ValueError("requires matching primed runs")
    for key in ("pid", "process_start_filetime", "frequency", "processors", "startTicks", "endTicks",
                "warmupFrames", "inputFrames", "delivered", "totalDelivered"):
        _int(row, key, 1)
    for key in ("warmupMissing", "missing", "duplicates", "unmatched", "gen0", "gen1", "gen2",
                "privateStart", "privateEnd", "workingSetStart", "workingSetEnd"):
        _int(row, key)
    for key in ("seconds", "cpu_pct", "system_cpu_pct", "process_bytes_per_frame",
                "allocated_mib_sec", "process_pause_ms"):
        value = row[key]
        if key == "system_cpu_pct" and value is None:
            continue
        if type(value) not in (float, int) or not math.isfinite(value) or value < 0:
            raise ValueError(f"invalid measurement {key}")
    duration = (row["endTicks"] - row["startTicks"]) / row["frequency"]
    if duration <= 0 or not math.isclose(duration, row["seconds"], abs_tol=1e-6):
        raise ValueError("invalid measurement window")
    if not row["warmupFrames"] < row["inputFrames"] <= 1_000_000:
        raise ValueError("invalid sample count")


def _oracle(row, enabled, totals):
    error = row["pixels"]
    if not enabled or row["sequence"] % 10 or not row["order"]:
        if error is not None:
            raise ValueError("unexpected pixel sample")
        return
    if not isinstance(error, dict):
        raise ValueError("missing pixel result")
    different, above, peak, total = (_int(error, k) for k in ("Different", "AboveOne", "Peak", "Total"))
    if (not above <= different <= 416 * 180 * 3 or peak > 255 or
            not different + above <= total <= different * peak or peak > total or
            (peak > 1) != bool(above) or bool(peak) != bool(different)):
        raise ValueError("invalid pixel counters")
    totals.update(samples=1, exact=int(not different), different=different, above_one=above)
    totals["peak"] = max(totals["peak"], peak)


def _read_frames(rows, header):
    samples, signatures, timestamps = [], {}, set()
    tiers, pixels = Counter(), Counter()
    schedule = hashlib.sha256()
    reversed_pts = 0
    for i, row in enumerate(rows):
        if (i >= header["inputFrames"] or not isinstance(row, dict) or _int(row, "sequence") != i):
            raise ValueError(f"unexpected input sequence at {i}")
        pts, tier = _int(row, "pts"), _int(row, "tier")
        if pts // 100 in timestamps:
            raise ValueError("ambiguous source timestamp")
        timestamps.add(pts // 100)
        if i and pts < prior_pts:
            reversed_pts += 1
        prior_pts = pts
        f = Sample(i, _int(row, "target", 1), _int(row, "submitted", 1),
                   _int(row, "decoded"), _int(row, "completed"), _int(row, "order"))
        if (not f.target <= f.sent <= header["endTicks"] or
                i and (f.target <= samples[-1].target or f.sent < samples[-1].sent) or
                (i < header["warmupFrames"]) != (f.sent < header["startTicks"])):
            raise ValueError(f"invalid input timing at {i}")
        samples.append(f)
        schedule.update(struct.pack("<qq", pts, f.target - samples[0].target))
        digest = row["thumbnail"]
        if f.order:
            if not f.sent <= f.decoded <= f.completed <= header["endTicks"]:
                raise ValueError(f"invalid delivery times at {i}")
            if tier > 3 or (tier == 0) != (header["backend"] == "gstreamer"):
                raise ValueError("incorrect backend tier")
            if i >= header["warmupFrames"]:
                tiers[tier] += 1
        elif f.decoded or f.completed or tier:
            raise ValueError(f"inconsistent loss at {i}")
        if f.order and i % 60 == 0:
            if not isinstance(digest, str) or re.fullmatch(r"[0-9A-F]{64}", digest) is None:
                raise ValueError("missing or invalid thumbnail digest")
            signatures[i] = digest
        elif digest is not None:
            raise ValueError("unexpected thumbnail")
        _oracle(row, header["pixelProbe"], pixels)
    if len(samples) != header["inputFrames"]:
        raise ValueError("truncated pass")
    warm = header["warmupFrames"]
    hz = header["frequency"]
    cutoff = samples[0].target + (30 if header["full"] else 1) * hz
    if not samples[warm - 1].target < cutoff <= samples[warm].target:
        raise ValueError("warmup does not match the replay schedule")
    delivered = sorted((f for f in samples if f.order), key=lambda f: f.order)
    for i, f in enumerate(delivered):
        if f.order != i + 1 or i and f.decoded < delivered[i - 1].completed:
            raise ValueError("invalid delivery order")
    measured = [f for f in delivered if f.index >= warm]
    if (len(delivered) != header["totalDelivered"] or len(measured) != header["delivered"]
            or warm - len(delivered) + len(measured) != header["warmupMissing"]
            or len(samples) - warm - len(measured) != header["missing"]):
        raise ValueError("inconsistent delivery counters")
    return samples[warm:], measured, schedule.digest(), signatures, dict(tiers), dict(pixels), reversed_pts


def _stages(samples, delivered):
    for f in samples:
        yield "submission_lag", f.target, f.sent
    prior = None
    for f in delivered:
        yield "decode", f.sent, f.decoded
        yield "vision", f.decoded, f.completed
        yield "handoff_to_completion", f.sent, f.completed
        if prior:
            yield "completion_interval", prior.completed, f.completed
        prior = f


def _gc_report(trace, header, samples, delivered):
    if trace is None:
        return None
    _same_process(trace, header)
    if not isinstance(trace.get("trace"), dict) or trace.get("intervals") != []:
        raise ValueError("use normalized markers with no preexisting intervals")
    _same_process(trace["trace"], header)
    if trace["process_start"] > header["startTicks"]:
        raise ValueError("measurement before process creation")
    counts, durations = Counter(), defaultdict(list)

    # Limit row copies when replaying a whole session. GC windows can overlap
    # across stages, so never add them together as a process-wide pause total.
    def batch(intervals):
        report = correlate_trace({**trace, "intervals": intervals})
        for row in report["intervals"]:
            counts[row["gc_coverage"]] += 1
            if row["gc_coverage"] != "observed":
                continue
            low = row["gc_overlap_low_ms"]
            high = row["gc_overlap_high_ms"]
            category = "both" if low else "upper_only" if high else "neither"
            durations[row["stage"], category].append(row["duration_ms"])

    chunk = []
    for name, start, stop in _stages(samples, delivered):
        chunk.append(dict(stage=name, start=start, end=stop))
        if len(chunk) == 4096:
            batch(chunk)
            chunk = []
    if chunk:
        batch(chunk)
    return {"stage_coverage": dict(counts), "duration_ms": {
        f"{name}_{category}": _stats(values) for (name, category), values in sorted(durations.items())}}


def analyze(lines, backend, trace=None):
    rows = map(json.loads, lines)
    header = next(rows, None)
    _header(header, backend)
    samples, delivered, schedule, signatures, tiers, pixels, reversals = _read_frames(rows, header)
    hz = header["frequency"]
    data = defaultdict(list)
    for name, left, right in _stages(samples, delivered):
        data[name].append((right - left) * 1000 / hz)
    data["input_interval"] = [(b.target - a.target) * 1000 / hz for a, b in zip(samples, samples[1:])]
    # Two 60 Hz periods identify long intervals for inspection, not a pass criterion.
    long = Counter()
    for a, b in zip(delivered, delivered[1:]):
        if (b.completed - a.completed) * 30 > hz:
            if b.index != a.index + 1:
                long["nonconsecutive_inputs"] += 1
            elif (b.target - a.target) * 30 > hz:
                long["long_input_interval"] += 1
            else:
                long["regular_input_interval"] += 1
    report = {k: header[k] for k in (
        "backend", "inputFrames", "warmupFrames", "warmupMissing", "delivered", "missing",
        "unmatched", "duplicates", "seconds", "cpu_pct", "system_cpu_pct", "allocated_mib_sec",
        "process_bytes_per_frame", "process_pause_ms", "gen0", "gen1", "gen2", "privateStart",
        "privateEnd", "workingSetStart", "workingSetEnd")}
    report.update(
        tiers=tiers, reversed_input_pts=reversals, pixels=pixels or None,
        delivery_inversions=sum(a.index > b.index for a, b in zip(delivered, delivered[1:])),
        long_completion_intervals=dict(long),
        milliseconds={name: _stats(values) for name, values in data.items()},
        gc=_gc_report(trace, header, samples, delivered))
    conditions = {k: header[k] for k in (
        "full", "ring", "highRes", "pixelProbe", "inputFrames", "warmupFrames", "frequency", "processors")}
    identity = header["pid"], header["process_start_filetime"]
    return report, conditions, schedule, {i: v for i, v in signatures.items() if i >= header["warmupFrames"]}, identity


def compare(pairs):
    """Each pair contains (lines, normalized_gc_or_none) per backend in reference-first order."""
    expected = None
    seen = set()
    trials = []
    series = defaultdict(list)
    for pair in pairs:
        if len(pair) != 2:
            raise ValueError("two passes required for each pair")
        reports, hashes = {}, []
        for (lines, trace), backend in zip(pair, ("gstreamer", "rust")):
            report, settings, schedule, signatures, identity = analyze(lines, backend, trace)
            if identity in seen:
                raise ValueError("reused process lifetime")
            seen.add(identity)
            settings["gc_joined"] = trace is not None
            if expected is None:
                expected = settings, schedule
            if expected != (settings, schedule):
                raise ValueError("mismatched replay timeline or conditions")
            reports[backend] = report
            hashes.append(signatures)
            for name in ("missing", "cpu_pct", "system_cpu_pct", "allocated_mib_sec",
                         "process_bytes_per_frame", "process_pause_ms"):
                series[backend, name].append(report[name])
            for name, timings in report["milliseconds"].items():
                for p in ("p50", "p95", "p99"):
                    series[backend, f"{name}_{p}_ms"].append(timings[p] if timings else None)
        old, new = hashes
        common = old.keys() & new.keys()
        possible = (settings["inputFrames"] + 59) // 60 - (settings["warmupFrames"] + 59) // 60
        reports["thumbnails"] = {"scheduled": possible, "common": len(common),
                                  "mismatches": sum(old[i] != new[i] for i in common),
                                  "missing_gstreamer": possible - len(old), "missing_rust": possible - len(new)}
        trials.append(reports)
    if not trials:
        raise ValueError("at least one pair required")
    variation = {}
    for backend, key in series:
        if backend == "gstreamer":
            a, b = series[backend, key], series["rust", key]
            def spread(values):
                return dict(minimum=min(values), median=summary(values)[0], maximum=max(values))
            variation[key] = None if None in a or None in b else dict(
                gstreamer=spread(a), rust=spread(b), paired_rust_minus_gstreamer=spread([y-x for x, y in zip(a, b)]))
    return {"conditions": expected[0], "trials": trials,
            "variation": None if expected[0]["pixelProbe"] else variation}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pair", type=Path, nargs=2, action="append", required=True)
    parser.add_argument("--gc", type=Path, nargs=2, action="append")
    args = parser.parse_args(argv)
    if args.gc and len(args.gc) != len(args.pair):
        parser.error("each pair needs GC data or none at all")

    def inputs():
        for i, (baseline, candidate) in enumerate(args.pair):
            traces = [None, None]
            if args.gc:
                traces = [json.loads(p.read_text(encoding="utf-8-sig")) for p in args.gc[i]]
                if not all(isinstance(t, dict) for t in traces):
                    raise ValueError("expected normalized GC documents")
            with baseline.open(encoding="utf-8-sig") as a, candidate.open(encoding="utf-8-sig") as b:
                yield ((a, traces[0]), (b, traces[1]))
    try:
        print(json.dumps(compare(inputs()), indent=2, allow_nan=False))
    except (ValueError, KeyError, TypeError, OSError, OverflowError) as exc:
        parser.error(str(exc))


if __name__ == "__main__":
    main()
