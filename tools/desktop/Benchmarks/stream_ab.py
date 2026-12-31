"""Reproducible impairment schedules and paired AccessRelay media comparisons.

One JSON object per pass per line. Required keys: backend, pair, fixture, profile,
workload, metrics. Matching fixture strings must include hardware, adapter/driver,
game, resolution, controller profile and input trace. Put raw observations (arrays)
in metrics. Never supply zeros for unavailable measurements. Run --schema for keys.
"""
import argparse
import csv
import json
import math
import random
from pathlib import Path
from statistics import median

PROFILES = ("lan", "single-0.1", "single-1", "burst", "jitter")
WORKLOADS = ("idle", "active", "recording", "pose")
GROUPS = (
    ("Vision", ("vision_ms",)),
    ("Controller to screen", ("physical_to_photon_ms",)),
    ("Loss recovery", ("single_recovery_ms", "burst_recovery_ms")),
    ("Pacing", ("present_interval_ms", "dxgi_drops")),
    ("Load", ("cpu_pct", "system_cpu_pct", "gpu_pct", "delivered_frames")),
    ("Process GC", ("process_pause_ms", "process_gen0", "process_gen1", "process_gen2",
                    "process_private_mib", "process_bytes_per_frame")),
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
                if index == 9:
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
    lines += ["", "**HOLD** until joint review of all nine metrics, repeated matched workloads, two-hour soaks,",
              "physical trials, voice, reconnects, adapter changes, GPU validation, WARP and cross-vendor evidence."]
    return "\n".join(lines) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--seed", type=int, default=20261225)
    parser.add_argument("--packets", type=int, default=10000)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--profiles", type=Path)
    action.add_argument("--compare", type=Path)
    action.add_argument("--schema", action="store_true")
    args = parser.parse_args()
    if args.profiles:
        args.profiles.mkdir(exist_ok=True, parents=True)
        for p in PROFILES:
            with (args.profiles / f"{p}.csv").open("w", newline="") as f:
                writer = csv.writer(f)
                writer.writerow(["ordinal", "drop", "delay_ms"])
                writer.writerows(schedule(p, args.packets, args.seed))
    elif args.compare:
        print(report(json.loads(s) for s in args.compare.read_text(encoding="utf-8-sig").splitlines() if s.strip()))
    else:
        print(json.dumps(dict(profiles=PROFILES, workloads=WORKLOADS, metrics=GROUPS), indent=2))


if __name__ == "__main__":
    main()
