"""Check Studio's source and distribution boundary without a Marketplace checkout."""
import argparse
import hashlib
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
HERE = "tools/architecture/"
RULE_FILES = {HERE + "check_game_ownership.py", HERE + "test_game_ownership.py"}
# Mixed Studio reports identify the add-on version measured by a particular build.
# Keep new engineering documents subject to the same checks as the README.
HOST_RECORDS = {
    ".agents/plans/completed/accessibility-platform-roadmap.md",
    ".agents/plans/completed/desktop-host-cleanup.md",
    ".agents/plans/completed/gameplay-and-training-pages.md",
    ".agents/plans/completed/installed-game-plugin-runtime.md",
    ".agents/plans/completed/xbox-remote-play-capture.md",
    ".agents/plans/completed/studio-performance-and-xbox-labs-benchmarks.md",
    ".agents/plans/completed/xbox-integration-handoff.md",
    ".agents/reports/2026-12-15-studio-performance-pilot.md",
    ".agents/reports/2026-12-16-studio-optimization-pilot.md",
    ".agents/reports/2026-12-16-studio-qualification.md",
}
# Published release notes say which add-on versions a Studio release works with.
RELEASE_NOTES = re.compile(r"docs/releases/\d+\.\d+\.\d+(?:-beta\.\d+)?\.md")
APP = "src/AccessRelayStudio/"
# Only these pinned, game-independent speech models ship with Studio.
AUDIO_MODELS = {
    "DialogueSeparation/mrx.int8.onnx": "d876c92d224f5d8cd2207d528b23369da895a6de71fb24132416fcb16f9f8424",
    "SpeakerDetection/segmentation.onnx": "220ad67ca923bef2fa91f2390c786097bf305bceb5e261d4af67b38e938e1079",
    "SpeakerDetection/embedding.onnx": "98daf9bcf1c8abf3db374fec4c27a5eda7c58705bb3f180d057b085a72a88bb5",
}
# Only the pre-Lua wire decoder and its migration tests may name obsolete enum members.
LEGACY = {APP + "Core/LegacyInputFormat.cs", *(APP + "Verification/" + name + ".cs"
          for name in ("LegacyProfiles", "LuaConversionVerification", "Program"))}
FIXTURE = APP + "Verification/Fixtures/switch-pack/"
FORMAT_EXAMPLES = {FIXTURE + "pack.json", FIXTURE + "scripts/press.lua"}
TEXT = {".cs", ".csproj", ".sln", ".slnx", ".props", ".targets", ".xaml", ".xml", ".resx",
        ".html", ".css", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".vb", ".fs",
        ".md", ".mdx", ".txt", ".json", ".jsonc", ".yml", ".yaml", ".toml", ".py", ".rs",
        ".ps1", ".psm1", ".cmd", ".bat", ".sh", ".lua", ".cpp", ".h", ".c", ".sql"}
PROJECTS = {".csproj", ".props", ".targets", ".sln", ".slnx", ".fsproj", ".vbproj"}
ASSETS = {".lua", ".luac", ".pt", ".pth", ".onnx", ".safetensors", ".tflite"}
GAME = re.compile(
    r"nba[\s._-]*2k|\bnba\b|nba(?:feedback|plugin|meter)|\b2k2[0-9]\b|2k\s+(?:low|legacy)\b"
    r"|(?:camera(?:view|configuration)|camera\s+view)\W{1,12}2k\b"
    r"|(?:standing-still|off[- ]dribble|fade[- ]away|dribble manually|threePointRating|usesShotMeter"
    r"|meterReleaseType|upperRelease[12]|release[12]Percent|shotSpeed|ShotProfileStore"
    r"|ShotFeedback(?:Analysis|BannerSequence|LearningGate)|LuaShotCalibration|auto[-_ ]?green"
    r"|autoOcrTiming|[\"']shotType[\"']|[\"']calibrationTrial[\"']|[\"']slightly[-_ ]?(?:early|late|fast|slow)"
    r"|ball (?:pickup|possession)|shoot (?:button|control)|shot (?:meter|profiles?|trainer)|jump[- ]?shot|basketball|gamertag)", re.I)
OLD_ACTIONS = re.compile(r"\b(?:rhythm|stepback|intentionalmiss|missearly|misslate)\b", re.I)
PACKAGE = re.compile(r"(?:^|/)(?:games|game[-_]?packs|installedpacks|capture-models|game-implementations)/"
                     r"|^packages/[^/]+/[^/]+/|(?:^|/)(?:pack|controller-trainer)\.json$", re.I)
IMPLEMENTATION = re.compile(
    r"\b(?:class|record|struct)\s+(?P<class_name>\w+)[^{;]{0,640}:\s*[^{;]{0,460}\b(?:IGamePluginFactory|IVisionGamePlugin"
    r"|IGameControllerPlugin|IVisionFeedbackSession|IReplayPractice|IVisionCaptureProfile"
    r"|IVisionLivePredictor|IVisionClassifiedPredictor|IVisionPosePredictor|IVisionCaptureGapTiming|IVisionRegionTracker)\b")
# Only these adapters may marshal the shared contracts to an installed
# native library. Game names, rules, package references and presets remain
# prohibited inside the adapters. Other implementations still fail.
NATIVE_ADAPTERS = {
    "src/AccessRelayStudio/Core/NativeVisionPlugin.cs": {"NativeVisionPlugin", "Profile"},
    "src/AccessRelayStudio/Core/NativeVisionRuntime.cs": {"NativeVisionRuntime"},
    "src/AccessRelayStudio/Core/NativeVisionSessions.cs": {
        "NativePredictor", "NativeFeedback", "NativeTracker", "NativeScene", "NativeEnvironment"
    },
}
# Detect accidental dependencies even for a title not known to this checker.
# The sherpa-onnx NuGet package ID ends like a model file, so its exact name is allowed.
LINK = re.compile(r"accessrelaymarketplace[-_]source|accessrelay-marketplace/(?:plugins|packages)/"
                  r"|(?:^|[./'\"\s])(?:games|plugins|gamepacks|installedpacks)/[a-z0-9_-]+/"
                  r"|(?:include|update|import|from|src|href)\s*=?\s*['\"](?!org\.k2fsa\.sherpa\.onnx['\"])[^\"'\n]*(?:\.lua|pack\.json|\.onnx)\b", re.I)
BINDING = re.compile(r"""\b(?:[Gg]ameId|[Pp]luginId|[Pp]ackId|[Tt]rainingAdapter)\s*(?:===?|=|is|:)\s*["'](?!none["'])([a-z][a-z0-9_-]*)["']""")
PRESET = re.compile(r"\bnew\s+ScriptTiming\s*\(|\bShotVariant\.\w+|\b(?:[A-Za-z]+)?(?:Preset|Default)Timings?\b"
                    r"|\bnamespace\s+[\w.]*\.Packs\.\w+|\b(?:Timing|Tempo)Feedback\s+switch\b")
SKIP_DIRS = {".git", "node_modules", "obj", "bin", "artifacts", "__pycache__", "target", "dist"}


def source_paths(root):
    if (root / ".git").exists():
        result = subprocess.run(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                                cwd=root, check=True, stdout=subprocess.PIPE)
        return [root / name for name in result.stdout.decode("utf-8").split("\0") if name]
    # Also support exported source trees and small, isolated rule fixtures.
    return [p for p in root.rglob("*") if not SKIP_DIRS.intersection(p.relative_to(root).parts)]


def check(root, published=False):
    root = root.resolve(strict=True)
    if not root.is_dir():
        raise ValueError(f"Expected a directory: {root}")
    problems = []
    paths = root.rglob("*") if published else source_paths(root)
    for path in paths:
        rel = path.relative_to(root).as_posix()
        if not published and (rel in RULE_FILES or rel in HOST_RECORDS or RELEASE_NOTES.fullmatch(rel)):
            continue  # The rule's negative examples and historical engineering records are not product sources.
        if not path.is_file():
            continue
        if path.is_symlink():
            problems.append(f"{rel}: linked files cannot be inspected as Studio sources")
            continue
        prefix = "Assets/" if published else APP + "Audio/"
        if rel.startswith(prefix) and (expected := AUDIO_MODELS.get(rel[len(prefix):])):
            if hashlib.sha256(path.read_bytes()).hexdigest() != expected:
                problems.append(f"{rel}: unexpected audio model contents")
            continue
        ext = path.suffix.lower()
        example = not published and rel in FORMAT_EXAMPLES
        if (not example and (PACKAGE.search(rel) or ext in ASSETS)
                or rel.lower().startswith("plugins/") and (published or rel not in {
                    "plugins/accessrelay-studio/README.md", "plugins/accessrelay-studio/mcp.template.json",
                    "plugins/accessrelay-studio/plugin.json"})
                or re.search(r"(?:^|/)plugins/[^/]+/", rel, re.I) and not rel.startswith("plugins/")
                or GAME.search(rel) or OLD_ACTIONS.search(rel)):
            problems.append(f"{rel}: game or package asset")
            continue
        if ext not in TEXT | PROJECTS:
            continue
        if published and ext not in {".js", ".mjs", ".html", ".lua"}:
            continue  # Third-party notices, localized resources and framework metadata.
        data = path.read_bytes()
        value = data.decode("utf-16" if data.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig")
        testing = ("/Verification/" in rel or "/WindowsVerification/" in rel
                   or ".test." in rel or ".spec." in rel or "/e2e/" in rel)
        source = not testing and not published and (rel.startswith("src/") or ext in PROJECTS)
        rules = [(GAME, "game-specific name, profile or feedback rule")]
        if rel not in LEGACY:
            rules.append((OLD_ACTIONS, "legacy script name outside the migration format"))
        if source and rel not in LEGACY:
            rules += [(PRESET, "built-in script preset"), (BINDING, "hardcoded package identity")]
        if source and ext == ".cs":
            rules.append((IMPLEMENTATION, "game service implementation"))
        if ext in PROJECTS or ext not in {".md", ".txt", ".mdx"} and not published:
            rules.append((LINK, "dependency on package source or assets"))
        for pattern, reason in rules:
            match = pattern.search(value.replace("\\", "/") if pattern is LINK else value)
            if pattern is IMPLEMENTATION and rel in NATIVE_ADAPTERS:
                match = next((m for m in IMPLEMENTATION.finditer(value)
                              if m["class_name"] not in NATIVE_ADAPTERS[rel]), None)
            if match:
                line = value.count("\n", 0, match.start()) + 1
                problems.append(f"{rel}:{line}: {reason} ({match.group()[:80]})")
    return sorted(problems)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--published", type=Path, help="Also check a Windows publish directory")
    args = parser.parse_args()
    problems = check(ROOT)
    if args.published:
        if not (args.published / "AccessRelayStudio.dll").is_file():
            parser.error("--published must contain a Studio publication")
        problems.extend("publish/" + issue for issue in check(args.published, published=True))
    if problems:
        print("Move game implementations, instructions and package assets to Marketplace.", file=sys.stderr)
        print("\n".join(problems), file=sys.stderr)
        return 1
    print("SUCCESS Studio ownership checks passed" + (" for source and publish output." if args.published else " for source."))
    return 0


if __name__ == "__main__":
    sys.exit(main())
