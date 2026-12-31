"""Overlap between GC pauses and timed stages of one process on one QPC timeline.

Offline helper for replay analysis. Ranges are half-open: [start, end). The result
says how much of a stage coincided with a pause, not that the pause caused a stall.
Stages can run in parallel, so do not add their overlaps to get total pause time.
"""
from bisect import bisect_right


def _check_range(start, end, name):
    if type(start) is not int or type(end) is not int:
        raise ValueError(f"{name} ticks must be integers: {start!r}, {end!r}")
    if end < start:
        raise ValueError(f"{name} ends before it starts: {start}, {end}")


def _pause_counter(pauses):
    """Return a function giving the number of paused ticks before a given tick."""
    ranges = []
    for start, end in pauses:
        _check_range(start, end, "pause")
        if start < end:
            ranges.append((start, end))
    ranges.sort()

    # Disjoint pauses in time order. before[i] is the pause total ahead of starts[i].
    starts, ends, before = [], [], []
    for start, end in ranges:
        if ends and start <= ends[-1]:
            ends[-1] = max(ends[-1], end)
            continue
        before.append(before[-1] + ends[-1] - starts[-1] if ends else 0)
        starts.append(start)
        ends.append(end)

    def paused_before(tick):
        i = bisect_right(starts, tick) - 1
        if i < 0:
            return 0
        return before[i] + min(tick, ends[i]) - starts[i]

    return paused_before


def correlate(intervals, pauses, frequency):
    """Copy each interval in order, adding duration_ms and gc_overlap_ms.

    intervals: dictionaries with integer start and end ticks and a stage string.
        Other keys are kept.
    pauses: (start, end) tick pairs in any order, or None if no trace is available.
        None gives a gc_overlap_ms of None. An empty trace gives zero. So does an
        interval outside the traced period, so leave those out before calling.
    frequency: QPC ticks per second.
    """
    if type(frequency) is not int or frequency <= 0:
        raise ValueError(f"frequency must be a positive integer: {frequency!r}")
    paused_before = None if pauses is None else _pause_counter(pauses)
    result = []
    for interval in intervals:
        start, end, stage = interval["start"], interval["end"], interval["stage"]
        _check_range(start, end, "interval")
        if not isinstance(stage, str):
            raise ValueError(f"interval stage must be a string: {stage!r}")
        # Subtract as integers and divide last, so large tick values stay exact.
        overlap_ms = None
        if paused_before is not None:
            overlap_ms = (paused_before(end) - paused_before(start)) * 1000 / frequency
        result.append({**interval, "duration_ms": (end - start) * 1000 / frequency,
                       "gc_overlap_ms": overlap_ms})
    return result
