# Private caption replay scoring

Store clips, crops, reference notes and prediction logs outside Git. The scorer reads two private UTF-8 JSON Lines files, checks that both are outside repositories and prints aggregate metrics only. No network or third-party packages are required.

From the Studio repository, run the following commands.

```powershell
python -B tools/captions/score.py C:\PrivateReplay\truth.jsonl C:\PrivateReplay\displayed.jsonl
python -B -m unittest discover -s tools/captions
```

Use a disjoint calibration set to tune regions, cue thresholds and speech gates. Freeze settings before running the held-out set. Preserve the original 48 kHz stereo game mix and video timestamps. Include short and continuous callouts, overlapping voices, muted icons, light and dark backgrounds, and isolated game audio. Keep notes on mode, resolution, region, row bounds, indicator frame cadence, model hashes, enabled gates, CPU and GPU utilization alongside each private run.

## Reference file

Each row represents a speech turn or a game-only interval. Times are milliseconds since clip start. Use `single` for an unambiguous visible speaker, `overlap` for concurrent speakers with separate rows, `no_hud` when there is no usable indicator and `game` for intervals containing no chat. Mark actual indicator boundaries where visible. Negative skew means the indicator leads the audio. Game-only intervals must not overlap any other reference interval.

```json
{"clip":"example","start_ms":250,"end_ms":900,"kind":"single","speaker":"A","text":"switch right","icon_on_ms":150,"icon_off_ms":1070}
{"clip":"example","start_ms":2000,"end_ms":62000,"kind":"game"}
```

## Displayed predictions

Review a synchronized replay recording frame by frame. Mark the original source interval for each caption and the first frame displaying each partial or final. Assign the same ID within a clip to all revisions of one caption, with one final row. Record speaker names without brackets. Studio's text transcript alone has insufficient timing precision for this test. Use an empty file when no captions appeared.

```json
{"clip":"example","start_ms":100,"end_ms":700,"shown_ms":760,"id":1,"final":false,"speaker":"A","text":"switch"}
{"clip":"example","start_ms":100,"end_ms":940,"shown_ms":1410,"id":1,"final":true,"speaker":"A","text":"switch right"}
```

## Interpretation

- WER uses Unicode-normalized, case-folded words in speech-start order per clip. Preserve source row order for exact ties. It counts substitutions, deletions and insertions. Game-only finals are counted separately by source midpoint.
- Attribution uses greedy one-to-one matching of time-overlapping turns, ranked by intersection over union plus word similarity. Speaker names play no role in matching. Exact case-insensitive names count as correct. Missed turns and ambiguous multi-name labels count as incorrect.
- Latency uses matched turns only, with nearest-rank percentiles. Inspect counts against the reference turn total and check negative values for premature finals. A missing denominator produces JSON `null`.
- Repeat with identical clips for each model and gate configuration. Record changes to frame drops, underruns, pose processing time, release deadlines and resource consumption separately on matched runs. No recordings or labeled measurements ship with this tool.
