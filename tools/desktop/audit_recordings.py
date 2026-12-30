"""Read-only reconciliation. Count metadata and file sizes without copying, opening media or changing the move journal."""
from collections import Counter, defaultdict
from pathlib import Path
import argparse
import hashlib
import json
import os
import re


def read(path):
    if path.stat().st_size > 64 * 1024**2 or path.is_symlink():
        raise ValueError("unsafe manifest")
    return json.loads(path.read_bytes())


def inventory(preferences, run, videos):
    journal = preferences / "recording-folders.json"
    snapshot = journal.read_bytes()
    saved = json.loads(snapshot)
    totals, statuses = Counter(), Counter()
    file_ids, folders, manifest_ids, journal_ids, references = set(), set(), Counter(), set(), set()
    logical = physical = 0
    known = {}
    notes = defaultdict(list)

    def warn(key, rid):
        notes[key].append(hashlib.sha256(rid.encode()).hexdigest()[:12])

    def inspect(folder, kind, rid=None):
        nonlocal physical
        key = os.path.normcase(str(folder.absolute()))
        if key in folders:
            return
        folders.add(key)
        try:
            if folder.is_symlink() or (hasattr(folder, "is_junction") and folder.is_junction()):
                warn("skippedLink", rid or key)
                return
            names = {}
            for path in folder.iterdir():
                if path.is_file() and not path.is_symlink():
                    info = path.stat()
                    names[path.name] = info.st_size
                    fid = (info.st_dev, info.st_ino) if info.st_ino else os.path.normcase(str(path))
                    if fid not in file_ids:
                        physical += info.st_size
                        file_ids.add(fid)
                    if path.name.endswith(".tmp"):
                        warn("partialFile", rid or key)
            manifest = "recording.json" if kind == "recordings" else "diagnostic.json"
            if manifest not in names:
                warn("noManifest", rid or key)
                return
            obj = read(folder / manifest)
            event = obj.get("id") or rid or folder.name
            manifest_ids[event] += 1
            if event not in journal_ids:
                warn("outsideJournal", event)
            if rid and event != rid:
                warn("wrongIdentity", event)
            if not obj.get("finished", obj.get("finalized")):
                warn("unfinished", event)
            paths = [s["file"] for s in obj.get("segments", [])]
            for clip in obj.get("clips", []):
                totals["clipReferences"] += 1
                paths += [clip.get("video"), clip.get("report")]
                if not clip.get("video"):
                    totals["reportOnly"] += 1
            for name in filter(None, paths):
                references.add((event, name))
                if name not in names:
                    warn("missingEvidence", event)
            for name, size in names.items():
                if name.endswith(".tmp"):
                    continue
                logical_size = known.get((event, name))
                if logical_size is not None and logical_size != size:
                    warn("sizeMismatch", event)
                known.setdefault((event, name), size)
        except (OSError, ValueError, TypeError, KeyError):
            warn("unreadable", rid or key)

    for move in saved["moves"]:
        rid = move["id"]
        if rid in journal_ids:
            warn("duplicateJournalId", rid)
        journal_ids.add(rid)
        for item in move["files"]:
            logical += item["bytes"]
            known[(rid, item["name"])] = item["bytes"]

    for move in saved["moves"]:
        rid = move["id"]
        source = Path(move["folder"])
        target = Path(move["target"]) if move.get("target") else None
        here = source.is_dir()
        there = bool(target and target.is_dir())
        state = move["state"].lower()
        statuses[f"{state}:src={int(here)},dst={int(there)}"] += 1
        if state == "waiting" and not here:
            warn("waitingMissingSource", rid)
        if target and not there:
            warn("missingTarget" if target.parent.is_dir() else "offlineTarget", rid)
        if there and not move["committed"]:
            warn("unverifiedTarget", rid)
        if there and here:
            warn("bothFolders", rid)
        if here:
            inspect(source, move["kind"], rid)
        if there:
            inspect(target, move["kind"], rid)
    for kind, name, fallback in [("recordings", "game-recording", videos),
                                  ("diagnostics", "diagnostic-recording", run / "Diagnostics" / "VisionRecordings")]:
        pref = preferences / (name + ".json")
        path = Path(read(pref)["folder"]) if pref.exists() else fallback
        roots = [(path, False)]
        if chosen := saved["folders"].get(kind):
            archive = Path(chosen)
            if archive.name.lower() != "accessrelay studio":
                archive /= "AccessRelay Studio"
            roots.append((archive / kind.capitalize(), True))
        for root, remote in roots:
            try:
                for child in root.iterdir():
                    if child.is_dir() and (remote or re.fullmatch(r"(?:game|diagnostic)-\d{8}-\d{6}-[a-f0-9]{6,8}", child.name)):
                        inspect(child, kind)
            except OSError:
                warn("inaccessibleRoot", str(root))
    for rid, n in manifest_ids.items():
        if n > 1:
            warn("duplicateManifestId", rid)
    return dict(journalUnchanged=snapshot == journal.read_bytes(), jobs=len(saved["moves"]),
                jobStates=dict(sorted(statuses.items())), fileDataBytes=physical, journalReferencedBytes=logical,
                distinctLogicalBytes=sum(known.values()), uniqueManifestIds=len(manifest_ids),
                physicalManifests=sum(manifest_ids.values()), physicalFiles=len(file_ids),
                distinctMediaReferences=len(references), counts=dict(totals),
                exceptions={k: len(v) for k, v in sorted(notes.items())},
                # Stable opaque tags let a second audit locate an unresolved job without exporting paths.
                incidentTags={k: sorted(set(v)) for k, v in sorted(notes.items())})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("preferences", "run", "videos"):
        parser.add_argument("--" + option, type=Path, required=True)
    print(json.dumps(inventory(**vars(parser.parse_args())), indent=2))
