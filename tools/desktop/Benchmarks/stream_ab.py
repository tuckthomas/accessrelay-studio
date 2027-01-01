"""Reproducible impairment schedules and paired AccessRelay media comparisons.

One JSON object per pass per line. Required keys: backend, pair, fixture, profile,
workload, metrics. Compare rust with managed for Studio or gstreamer for decoder
passes. Optional phase, diagnostics and trace_enabled must match within a pair.
Matching fixture strings must include hardware, adapter/driver,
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
PHASES = ("idle", "steady", "peak")
REFERENCES = {"managed": "Managed", "gstreamer": "GStreamer"}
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
                     "voice_failures", "display_change_failures", "offer_failures", "premature_voice_accepts")),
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
    v = list(values)
    if not v or any(type(x) not in (int, float) or not math.isfinite(x) for x in v):
        raise ValueError("measurements must be nonempty finite number arrays")
    v.sort()
    return median(v), v[math.ceil(len(v) * .95) - 1], v[math.ceil(len(v) * .99) - 1]


def _decoder_counts(row, key):
    tiers = row.get(key)
    if not isinstance(tiers, dict):
        raise ValueError("missing decoder counts")
    for decoder, count in tiers.items():
        if (not isinstance(decoder, str) or type(count) is not int or count <= 0
                or (row["backend"] in REFERENCES and decoder != "d3d12h264dec")
                or (row["backend"] == "rust" and decoder not in ("rust-d3d12video", "rust-dxva-mft", "rust-sw-mft")
                    and not (decoder.startswith("rust-tier-") and decoder[10:].isascii() and decoder[10:].isdigit()))):
            raise ValueError("invalid decoder for this backend")
    return tiers


def _decoder_label(row):
    if "decodeTiers" not in row and "timedDecodeTiers" not in row:
        return None
    all_tiers = _decoder_counts(row, "decodeTiers")
    timed = _decoder_counts(row, "timedDecodeTiers") if "timedDecodeTiers" in row else all_tiers
    if any(n > all_tiers.get(k, 0) for k, n in timed.items()):
        raise ValueError("timed frame count exceeds delivered frame count")
    label = "+".join(sorted(all_tiers)) or "no-output"
    if timed.keys() != all_tiers.keys():
        label += " timed=" + ("+".join(sorted(timed)) or "none")
    return label


def _conditions(row):
    parts = []
    if "phase" in row:
        if row["phase"] not in PHASES:
            raise ValueError("invalid measurement phase")
        parts.append(row["phase"])
    for key, label in (("diagnostics", "diagnostics"), ("trace_enabled", "trace")):
        if key in row:
            if type(row[key]) is not bool:
                raise ValueError(f"expected a boolean for {key}")
            parts.append(label + (" on" if row[key] else " off"))
    return ", ".join(parts)


def _compare(rows):
    pairs, labels = {}, {}
    reference = None
    for r in rows:
        if r["profile"] not in PROFILES or r["workload"] not in WORKLOADS:
            raise ValueError("unknown workload/profile")
        if not isinstance(r["fixture"], str) or not r["fixture"].strip() or any(c in r["fixture"] for c in "|\r\n"):
            raise ValueError("specify a consistent single-line fixture ID")
        if type(r["pair"]) not in (int, str) or not str(r["pair"]).strip():
            raise ValueError("missing pair ID")
        key = (r["fixture"], r["profile"], r["workload"], _conditions(r), str(r["pair"]))
        backend = r["backend"]
        if backend != "rust":
            if backend not in REFERENCES or reference not in (None, backend):
                raise ValueError("compare Rust with one reference backend per report")
            reference = backend
        if backend in pairs.setdefault(key, {}):
            raise ValueError(f"duplicate backend {key}")
        if not r["metrics"] or not r["metrics"].keys() <= METRICS:
            raise ValueError("unknown or empty metric set")
        for k, v in r["metrics"].items():
            if not isinstance(v, list) or (k in GROUPS[-1][1] and len(v) != 1):
                raise ValueError("use arrays and one reliability total per pass")
            if k != "vision_delta_ms" and any(type(x) not in (int, float) or x < 0 for x in v):
                raise ValueError("only vision_delta_ms can be negative")
        labels[key, backend] = _decoder_label(r)
        pairs[key][backend] = {k: summary(v) for k, v in r["metrics"].items()}
    matched = {}
    missing = 0
    for key, pair in pairs.items():
        fixture, profile, work, conditions, _ = key
        if len(pair) != 2:
            missing += 1
            continue
        a, b = pair[reference], pair["rust"]
        left, right = labels[key, reference], labels[key, "rust"]
        if conditions:
            work += f" ({conditions})"
        if left is not None or right is not None:
            fixture += f" [{left or 'unspecified'} vs {right or 'unspecified'}]"
        missing += len(a.keys() ^ b.keys())
        for k in a.keys() & b.keys():
            matched.setdefault((fixture, profile, work, k), []).append((a[k], b[k]))
    return matched, missing, REFERENCES.get(reference, "Reference")


def compare(rows):
    return _compare(rows)[:2]


def report(rows):
    matched, missing, reference = _compare(rows)
    title = "Studio engine comparison" if reference == "Managed" else "Native player comparison"
    lines = [f"# {title}", "",
             f"Values are medians of per-pass p50 / p95 / p99. Deltas are paired Rust minus {reference}.",
             f"Excluded {missing} unpaired passes or unmatched measurements.", "",
             f"| Metric | Fixture, profile, workload | Pairs | {reference} | Rust | Paired delta | Assessment |",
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
                if status == "Tails match or improve" and any(
                        flag in fixture for flag in ("+", "rust-tier-", "unspecified", "no-output", "timed=none")):
                    status = "Review decoder changes"
                lines.append(f"| {index}. {title} / {key} | {fixture}, {profile}, {work} | {len(trials)} | "
                             f"{fmt(a)} | {fmt(b)} | {fmt(delta)} | {status} |")
    lines += ["", "**HOLD** until joint review of all metric groups, repeated matched workloads, two-hour soaks,",
              "physical trials, voice, reconnects, adapter changes, GPU validation, WARP and cross-vendor evidence."]
    return "\n".join(lines) + "\n"


def _trace_bounds(trace, identity):
    """Parse paired restart markers and return a coverage classifier."""
    if any(type(trace[key]) is not int or trace[key] != identity[key]
           for key in ("pid", "process_start", "frequency")):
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
    # Keep the exact FILETIME when supplied. It identifies a process, never a QPC tick.
    if "process_start_filetime" in document:
        stamp = document["process_start_filetime"]
        if type(stamp) is not int or stamp <= 0:
            raise ValueError("invalid process creation FILETIME")
        identity["process_start_filetime"] = stamp
    if trace is not None and "process_start_filetime" in trace:
        stamp = trace["process_start_filetime"]
        if type(stamp) is not int or stamp != identity.get("process_start_filetime"):
            raise ValueError("GC events belong to another process lifetime")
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


def _same_process(document, record, names=("pid", "frequency", "process_start_filetime")):
    for field, key in zip(names, ("pid", "frequency", "process_start_filetime")):
        value = record.get(field)
        if (type(value) is not int or value <= 0 or type(document.get(key)) is not int
                or document[key] != value):
            raise ValueError(f"missing or mismatched {field}")
    trace = document.get("trace")
    if trace is not None and "process_start_filetime" in trace:
        stamp = trace["process_start_filetime"]
        if type(stamp) is not int or stamp != document["process_start_filetime"]:
            raise ValueError("GC events belong to another process lifetime")


def correlate_vision(document, diagnostic):
    """Join one bounded diagnostic window by process lifetime, without copying private settings."""
    engine = diagnostic.get("engine")
    if (engine not in ("managed", "rust") or type(diagnostic.get("version")) is not int
            or diagnostic["version"] != (4 if engine == "managed" else 5)):
        raise ValueError("expected a managed v4 or Rust v5 frame diagnostic with exact timestamps")
    if document.get("controller_engine", "unspecified") not in (engine, "unspecified"):
        raise ValueError("controller and vision engines do not match")
    _same_process(document, diagnostic, ("processId", "stopwatchFrequency", "processStartFileTimeUtc"))
    frames, count = diagnostic.get("frames"), diagnostic.get("sampleCount")
    if (not isinstance(frames, list) or type(count) is not int or count != len(frames)
            or not 1 <= count <= 2048):
        raise ValueError("missing, incomplete or oversized frame diagnostic")
    extra = document.get("intervals", [])
    if not isinstance(extra, list):
        raise ValueError("intervals must be an array")
    intervals = list(extra)
    generated = {}
    def add(stage, start, end, **info):
        if not 0 < start <= end:
            raise ValueError(f"invalid {stage} timestamps")
        intervals.append(dict(stage=stage, start=start, end=end, engine=engine, **info))
        generated[stage] = generated.get(stage, 0) + 1

    # Manual exports use record property names. The automatic writer uses camel case.
    def field(obj, key):
        lower = key[0].lower() + key[1:]
        if not isinstance(obj, dict) or (key in obj and lower in obj):
            raise ValueError(f"malformed or ambiguous {key}")
        return obj.get(key, obj.get(lower))

    def tick(obj, key):
        n = field(obj, key)
        if type(n) is not int or n < 0:
            raise ValueError(f"invalid or missing {key}")
        return n

    last = -1
    last_shown = 0
    for frame in frames:
        seq = tick(frame, "Sequence")
        if seq <= last:
            raise ValueError("frame sequences must be strictly increasing")
        last = seq
        capture, started, completed = (tick(frame, name) for name in
                                       ("CaptureTicks", "StartedTicks", "CompletedTicks"))
        stream = field(frame, "Stream")
        if stream is not None:
            entered, decoded, submitted, prior, shown = (tick(stream, name) for name in
                ("DecoderInput", "DecoderOutput", "Submitted", "ShownDecode", "Shown"))
            if engine != "rust" or decoded != capture or bool(prior) != bool(shown):
                raise ValueError("stream timestamp does not identify a complete native frame")
            if entered:
                add("decode", entered, decoded, sequence=seq)
            if submitted:
                add("decode_to_submit", decoded, submitted, sequence=seq)
            if shown:
                if shown <= last_shown:
                    raise ValueError("duplicate or reordered display acknowledgement")
                # The display acknowledgement can be for a different picture.
                add("decode_to_display", prior, shown, reported_on_sequence=seq)
                last_shown = shown
        add("vision_wait", capture, started, sequence=seq)
        add("vision_processing", started, completed, sequence=seq)
    lost = diagnostic.get("counters", {}).get("lostSamples") if engine == "rust" else None
    if engine == "rust" and (type(lost) is not int or lost < 0):
        raise ValueError("missing native sample loss counter")
    result = correlate_trace({**document, "intervals": intervals})
    result["vision_window"] = dict(engine=engine, samples=count, lost_samples=lost, stages=generated)
    return result


def include_controller(document, events):
    """Read one PID lifetime from the opt-in JSONL trace, retaining no pad data."""
    extra = document.get("intervals", [])
    if not isinstance(extra, list):
        raise ValueError("intervals must be an array")
    ticks = document.get("controller_window")
    if ticks is not None and (not isinstance(ticks, list) or len(ticks) != 2
                              or any(type(x) is not int for x in ticks) or not 0 <= ticks[0] < ticks[1]):
        raise ValueError("invalid controller completion window")
    intervals, sessions = list(extra), {}
    selected = document.get("controller_engine")
    if "controller_engine" in document and selected not in ("rust", "managed"):
        raise ValueError("expected controller_engine to be managed or rust")
    for event in events:
        if event.get("stage") != "controller.steps":
            continue
        batch = event["details"]
        _same_process(document, batch)
        engine = batch.get("engine", "unspecified")
        if "engine" in batch and engine not in ("managed", "rust"):
            raise ValueError("unknown controller engine")
        if selected is not None and selected != engine:
            raise ValueError("mixed or mismatched controller engines")
        selected = engine
        session, generation, lost = (batch[k] for k in ("session", "generation", "lost"))
        steps = batch["steps"]
        if (any(type(x) is not int for x in (session, generation, lost)) or min(session, generation) <= 0
                or lost < 0 or not isinstance(steps, list) or len(steps) > 256):
            raise ValueError("invalid controller batch header")
        state = sessions.setdefault((engine, session), dict(
            engine=engine, session=session, generation=generation, lost=0,
            sequence_gaps=0, last_sequence=0, included=0))
        if generation != state["generation"] or lost < state["lost"]:
            raise ValueError("controller generation or loss counter changed unexpectedly")
        state["lost"] = lost
        for step in steps:
            row = [step[k] for k in ("Sequence", "Epoch", "Sample", "Started", "Before", "Completed", "Flags")]
            seq, epoch, sample, started, before, completed, flags = row
            if (any(type(x) is not int for x in row) or seq <= state["last_sequence"] or epoch <= 0
                    or not 0 < sample <= started <= before <= completed
                    or flags & ~15 or (flags & 4 and not flags & 2)
                    or (flags & 8 and (not flags & 1 or engine == "unspecified"
                                       or (engine == "managed" and flags & 4)))):
                raise ValueError("invalid controller sequence, clocks or delivery flags")
            state["sequence_gaps"] += seq - state["last_sequence"] - 1
            state["last_sequence"] = seq
            if ticks is not None and not ticks[0] <= completed < ticks[1]:
                continue
            state["included"] += 1
            command, neutral = bool(flags & 1), bool(flags & 8)
            stage = "controller_neutral" if neutral else "controller_command" if command else "controller_poll"
            intervals.append(dict(stage=stage,
                                  start=started if command else sample, end=completed,
                                  engine=engine, session=session, generation=generation, epoch=epoch, sequence=seq,
                                  started=started, before_send=before, live=bool(flags & 2),
                                  accepted=None if neutral and engine == "managed" else bool(flags & 4),
                                  handoff_ms=(completed-before) * 1000 / document["frequency"]))
    if len(intervals) == len(extra):
        raise ValueError("no controller steps in the selected window")
    return {**document, "controller_engine": selected, "intervals": intervals}, list(sessions.values())


def correlate_xbox_passes(document, passes):
    """Keep the synthetic decoder comparison separate from full Studio replays."""
    results, seen = [], set()
    for row in passes:
        if not isinstance(row, dict):
            raise ValueError("invalid Xbox benchmark row")
        if not any(k in row for k in ("warmupFrames", "intervals", "timedDecodeTiers")):
            if row.get("profile") in ("burst", "single-1") or row.get("workload") == "idle":
                continue  # Recovery and reliability passes have no streaming samples.
            raise ValueError("missing Xbox timing metadata")
        _same_process(document, row)
        backend, pair, fixture, profile, work = (row.get(k) for k in
                                                 ("backend", "pair", "fixture", "profile", "workload"))
        if (backend not in ("gstreamer", "rust") or type(pair) is not int or pair <= 0
                or not isinstance(fixture, str) or not fixture.strip() or profile != "lan"
                or work not in ("active", "pose", "recording")):
            raise ValueError("invalid Xbox streaming pass")
        key = (backend, pair, fixture, profile, work)
        if key in seen:
            raise ValueError("duplicate Xbox streaming pass")
        seen.add(key)
        start, end, hz, total, warmup = (row.get(k) for k in
            ("startTicks", "endTicks", "qpcFrequency", "inputFrames", "warmupFrames"))
        if (any(type(v) is not int for v in (start, end, hz, total, warmup, document.get("process_start")))
                or not document["process_start"] <= start < end or hz != document["frequency"]
                or total != 240 or warmup != 60):
            raise ValueError("invalid Xbox pass clocks or fixture bounds")
        delivered = _decoder_counts(row, "decodeTiers")
        timed = _decoder_counts(row, "timedDecodeTiers")
        counts = sum(timed.values())
        metrics = row.get("metrics")
        if (not isinstance(metrics, dict) or metrics.get("delivered_frames") != [sum(delivered.values())]
                or type(metrics["delivered_frames"][0]) is not int
                or not isinstance(metrics.get("vision_ms", []), list) or len(metrics.get("vision_ms", [])) != counts
                or counts > total - warmup or any(n > delivered.get(k, 0) for k, n in timed.items())):
            raise ValueError("inconsistent Xbox sample counts")
        intervals = row.get("intervals")
        if not isinstance(intervals, list) or len(intervals) != 2 * counts:
            raise ValueError("expected complete decode and vision intervals from ACCESSRELAY_XBOX_AB_TRACE=1")
        samples, decoders, stages = set(), {}, []
        for i in range(0, len(intervals), 2):
            a, b = intervals[i:i + 2]
            if (not isinstance(a, dict) or not isinstance(b, dict)
                    or a.get("stage") != "decode" or b.get("stage") != "vision_processing"
                    or any(type(item.get(k)) is not int for item in (a, b) for k in ("sequence", "start", "end"))
                    or not start <= a["start"] <= a["end"] == b["start"] <= b["end"] <= end
                    or a["start"] == b["end"] or a["sequence"] != b["sequence"]
                    or not warmup <= a["sequence"] < total or a["sequence"] in samples
                    or not isinstance(a.get("decoder"), str) or a["decoder"] not in timed
                    or a["decoder"] != b.get("decoder")):
                raise ValueError("unpaired or invalid Xbox frame timing")
            samples.add(a["sequence"])
            decoder = a["decoder"]
            decoders[decoder] = decoders.get(decoder, 0) + 1
            for item in (a, b):
                stages.append({k: item[k] for k in ("stage", "sequence", "start", "end", "decoder")})
        if decoders != timed:
            raise ValueError("decoder counts do not match the timed frames")
        result = correlate_trace({**document, "intervals": stages})
        result.update(backend=backend, pair=pair, fixture=fixture, profile=profile, workload=work,
                      start=start, end=end, process_start_filetime=document["process_start_filetime"],
                      decode_tiers=delivered, timed_decode_tiers=timed, timed_frames=counts,
                      missing_frames=total - warmup - counts, warmup_frames=warmup)
        results.append(result)
    if not results:
        raise ValueError("no Xbox streaming passes")
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--seed", type=int, default=20261225)
    parser.add_argument("--packets", type=int, default=10000)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--profiles", type=Path)
    action.add_argument("--compare", type=Path)
    action.add_argument("--correlate", type=Path)
    action.add_argument("--schema", action="store_true")
    parser.add_argument("--vision", type=Path, help="include a frame diagnostic with --correlate")
    parser.add_argument("--controller", type=Path, help="include the controller steps in a benchmark JSONL trace")
    parser.add_argument("--xbox-ab", type=Path, help="correlate each traced Xbox benchmark pass separately")
    args = parser.parse_args()
    if (args.vision or args.controller or args.xbox_ab) and not args.correlate:
        parser.error("--vision, --controller and --xbox-ab require --correlate")
    if args.profiles:
        args.profiles.mkdir(exist_ok=True, parents=True)
        for p in PROFILES:
            with (args.profiles / f"{p}.csv").open("w", newline="") as f:
                writer = csv.writer(f)
                writer.writerow(["ordinal", "drop", "delay_ms"])
                writer.writerows(schedule(p, args.packets, args.seed))
    elif args.correlate:
        document = json.loads(args.correlate.read_text(encoding="utf-8-sig"))
        if args.xbox_ab:
            document.setdefault("intervals", [])
        if args.controller:
            with args.controller.open(encoding="utf-8-sig") as source:
                document, sessions = include_controller(document, (json.loads(s) for s in source if s.strip()))
        if args.vision:
            diagnostic = json.loads(args.vision.read_text(encoding="utf-8-sig"))
            result = correlate_vision(document, diagnostic)
        else:
            result = correlate_trace(document)
        if args.controller:
            result["controller_sessions"] = sessions
        if args.xbox_ab:
            with args.xbox_ab.open(encoding="utf-8-sig") as source:
                result["xbox_passes"] = correlate_xbox_passes(document, (json.loads(s) for s in source if s.strip()))
        print(json.dumps(result, allow_nan=False))
    elif args.compare:
        print(report(json.loads(s) for s in args.compare.read_text(encoding="utf-8-sig").splitlines() if s.strip()))
    else:
        print(json.dumps(dict(profiles=PROFILES, workloads=WORKLOADS, metrics=GROUPS,
                              references=list(REFERENCES), phases=PHASES,
                              switches=["diagnostics", "trace_enabled"]), indent=2))


if __name__ == "__main__":
    main()
