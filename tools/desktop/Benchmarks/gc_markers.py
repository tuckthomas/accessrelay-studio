"""Turn normalized .NET GC suspension markers into the input of stream_ab.py --correlate.

Run python -B gc_markers.py <input.json>. The input is a JSON object covering one process
lifetime, CLR instance and QPC clock. Times are integer QPC ticks.

  pid, process_start, frequency  identity, with frequency in ticks per second
  process_start_filetime         optional Windows creation FILETIME, kept exactly
  start, end                     trace coverage, process_start <= start < end
  lost_events, gaps              loss count and half-open [from, to] loss windows. Both are
                                 required, because an unknown loss is not a complete trace.
  markers                        [name, tick] pairs in logged order, named pause_start,
                                 GCRestartEEBegin and GCRestartEEEnd
  intervals                      timed stages with start, end and stage, copied unchanged

The output holds the identity, the intervals and a trace with [pause_start, GCRestartEEBegin,
GCRestartEEEnd] triples. Markers with a loss between them are never paired. Time that could
belong to a partial suspension becomes a gap. So does a stretch next to a loss window that has
no markers, since one suspension could span all of it.

Other top-level input keys are dropped. Add controller_window or controller_engine to the output.
"""
import argparse
from bisect import bisect_left
import copy
import json
from pathlib import Path
import sys

PAUSE_START, RESTART_BEGIN, RESTART_END = "pause_start", "GCRestartEEBegin", "GCRestartEEEnd"
# The marker that must come before each one within an uninterrupted region.
PREDECESSOR = {PAUSE_START: RESTART_END, RESTART_BEGIN: PAUSE_START, RESTART_END: RESTART_BEGIN}
REQUIRED = ("pid", "process_start", "frequency", "start", "end", "lost_events", "gaps", "markers", "intervals")


def _integer(value, name, minimum=None):
    if type(value) is not int:
        raise ValueError(f"{name} must be an integer, not {type(value).__name__}")
    if minimum is not None and value < minimum:
        raise ValueError(f"{name} must be at least {minimum}, not {value}")
    return value


def _array(document, key):
    if not isinstance(document[key], list):
        raise ValueError(f"{key} must be an array")
    return document[key]


def _read_gaps(document, start, end):
    gaps = []
    for index, gap in enumerate(_array(document, "gaps")):
        if not isinstance(gap, (list, tuple)) or len(gap) != 2:
            raise ValueError(f"gaps[{index}] must be a [from, to] pair")
        left, right = (_integer(tick, f"gaps[{index}]") for tick in gap)
        if not start <= left < right <= end:
            raise ValueError(f"gaps[{index}] must be a nonempty range within coverage {start} to {end}")
        gaps.append([left, right])
    return _merge(gaps)


def _read_markers(document, start, end):
    markers, previous = [], start
    for index, marker in enumerate(_array(document, "markers")):
        where = f"markers[{index}]"
        if not isinstance(marker, (list, tuple)) or len(marker) != 2:
            raise ValueError(f"{where} must be a [name, tick] pair")
        name, tick = marker
        if not isinstance(name, str) or name not in PREDECESSOR:
            raise ValueError(f"{where} has an unknown name {name!r}, expected one of {', '.join(PREDECESSOR)}")
        _integer(tick, f"{where} tick")
        if not start <= tick <= end:
            raise ValueError(f"{where} at {tick} is outside coverage {start} to {end}")
        if tick < previous:
            raise ValueError(f"{where} at {tick} is before the previous marker at {previous}. "
                             "Export the markers in logged order")
        markers.append((index, name, tick))
        previous = tick
    return markers


def _read_intervals(document):
    for index, interval in enumerate(_array(document, "intervals")):
        where = f"intervals[{index}]"
        if not isinstance(interval, dict):
            raise ValueError(f"{where} must be an object")
        start, end = (_integer(interval.get(key), f"{where} {key}") for key in ("start", "end"))
        if end < start:
            raise ValueError(f"{where} ends before it starts")
    return copy.deepcopy(document["intervals"])


def _merge(ranges):
    """Sort ranges, join those that touch and drop empty ones."""
    merged = []
    for left, right in sorted(ranges):
        if merged and left <= merged[-1][1]:
            merged[-1][1] = max(merged[-1][1], right)
        elif left < right:
            merged.append([left, right])
    return merged


def _read_region(markers, left, right):
    """Return the complete pauses and the unknown ranges of one uninterrupted region."""
    pauses, unknown = [], []
    previous, begin, complete = None, left, False
    for index, name, tick in markers:
        if previous not in (None, PREDECESSOR[name]):
            raise ValueError(f"markers[{index}] {name} at {tick} cannot follow {previous} without a loss between "
                             "them. Export the missing marker or add a gap over the affected suspensions")
        previous = name
        if name == PAUSE_START:
            begin, complete = tick, True
        elif name == RESTART_BEGIN:
            restart = tick
        elif complete:
            pauses.append([begin, restart, tick])
        else:
            unknown.append([left, tick])
    if previous != RESTART_END:
        # Still suspended, or no markers to show if the process was running.
        unknown.append([begin, right])
    return pauses, unknown


def _pair(markers, start, end, gaps):
    """Read each region between gaps separately. Ignore markers inside the gaps."""
    ticks = [tick for _, _, tick in markers]
    edges = [start, *(tick for gap in gaps for tick in gap), end]
    pauses, unknown = [], []
    for left, right in zip(edges[::2], edges[1::2]):
        # Regions are half-open, but a marker on the last covered tick still counts.
        last = len(markers) if right == end else bisect_left(ticks, right)
        found, partial = _read_region(markers[bisect_left(ticks, left):last], left, right)
        pauses += found
        unknown += partial
    return pauses, _merge(gaps + unknown)


def normalize(document):
    """Validate the input and return a new document for stream_ab.correlate_trace."""
    if not isinstance(document, dict):
        raise ValueError("the input must be a JSON object")
    missing = [key for key in REQUIRED if key not in document]
    if missing:
        raise ValueError(f"missing required fields: {', '.join(missing)}")
    identity = {key: _integer(document[key], key, minimum)
                for key, minimum in (("pid", 1), ("process_start", 0), ("frequency", 1))}
    if "process_start_filetime" in document:
        identity["process_start_filetime"] = _integer(document["process_start_filetime"], "process_start_filetime", 1)
    start, end = (_integer(document[key], key) for key in ("start", "end"))
    if not identity["process_start"] <= start < end:
        raise ValueError("coverage must satisfy process_start <= start < end")
    lost = _integer(document["lost_events"], "lost_events", 0)
    gaps = _read_gaps(document, start, end)
    markers = _read_markers(document, start, end)
    intervals = _read_intervals(document)
    pauses = []
    # The report excludes the whole trace for a loss count without gaps. The loss could be
    # anywhere, so pair nothing, and add no gap, which would lift that exclusion.
    unlocated_loss = lost and not gaps
    if not unlocated_loss and (markers or gaps):
        pauses, gaps = _pair(markers, start, end, gaps)
    return {**identity, "intervals": intervals,
            "trace": {**identity, "start": start, "end": end, "lost_events": lost, "gaps": gaps, "pauses": pauses}}


def main(argv=None):
    parser = argparse.ArgumentParser(description="Convert normalized GC markers for stream_ab.py --correlate.")
    parser.add_argument("input", type=Path, help="JSON document described at the top of this file")
    args = parser.parse_args(argv)
    try:
        document = json.loads(args.input.read_text(encoding="utf-8-sig"))
        output = json.dumps(normalize(document), allow_nan=False)
    except (OSError, ValueError) as error:
        sys.exit(f"gc_markers: {error}")
    print(output)


if __name__ == "__main__":
    main()
