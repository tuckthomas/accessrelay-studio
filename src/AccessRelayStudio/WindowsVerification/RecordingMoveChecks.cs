using System.Security.Cryptography;
using AccessRelayStudio.Vision;

/// <summary>Moves made-up recordings between two folders. With a folder on a second drive it also checks real copies, which a rename on one drive avoids.</summary>
internal static class RecordingMoveChecks
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow.AddMinutes(5);
    private static int _made;

    internal static async Task RoundTripAsync(string capture, string archive)
    {
        if (Path.Exists(capture) || Path.Exists(archive))
            throw new IOException("Choose two new scratch directories for the capture round trip.");
        capture = Directory.CreateDirectory(capture).FullName;
        archive = Directory.CreateDirectory(archive).FullName;
        string games = Path.Combine(capture, "games"), clips = Path.Combine(capture, "clips");
        GameRecordingChecks.Run(games);
        ShotClipChecks.Run(clips, null);
        await using var mover = Open(capture, "fixture");
        mover.SetHold(null);
        mover.SetFolder(RecordingMover.Recordings, archive);
        mover.SetFolder(RecordingMover.Diagnostics, archive);
        int segments = 0, reports = 0;
        foreach (var (kind, root) in new[] { (RecordingMover.Recordings, games), (RecordingMover.Diagnostics, clips) })
        {
            foreach (var path in Directory.GetDirectories(root))
            {
                var inputs = Directory.GetFiles(path, "*.mp4");
                if (inputs.Length == 0 || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                var expected = Contents(path);
                var record = new SavedRecording(Path.GetFileName(path), path, Start, "Fixture", "Synthetic", 5);
                mover.Add(kind, record);
                var result = await WaitAsync(mover, record.Id, MoveState.Moved);
                Check(!result.OnThisPc && Same(expected, Contents(result.Target)), "Copied media or source metadata changed.");
                if (kind == RecordingMover.Recordings)
                {
                    var manifest = GameRecorder.ReadManifest(result.Target);
                    Check(manifest != null && manifest.Id == record.Id && manifest.Segments.Count == inputs.Length,
                        "The recording reader could not reopen the transferred segments.");
                    foreach (string trace in new[] { GameRecorder.FramesName, GameRecorder.InputName })
                        Check(File.ReadLines(Path.Combine(result.Target, trace)).First().Contains(','), "Input trace lost its CSV header.");
                    segments += inputs.Length;
                }
                else
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.Target, "diagnostic.json")));
                    foreach (var clip in doc.RootElement.GetProperty("clips").EnumerateArray())
                    {
                        using var report = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.Target, clip.GetProperty("report").GetString()!)));
                        Check(report.RootElement.GetProperty("frames").GetArrayLength() > 0, "Transferred clip lost its frame trace.");
                        reports++;
                    }
                }
            }
        }
        Check(segments >= 2 && reports >= 6, "Incomplete recording round trip.");
        Console.WriteLine($"PASS reopened {segments} segments, frame and input traces, and {reports} diagnostic reports.");
    }

    internal static async Task RunAsync(string directory, string? other)
    {
        directory = Path.GetFullPath(directory);
        if (Directory.Exists(directory) || other is not null && Directory.Exists(other)) throw new IOException("Use new directories for the moving check.");
        Directory.CreateDirectory(directory);
        string target = Path.GetFullPath(other ?? Path.Combine(directory, "target"));
        Directory.CreateDirectory(target);
        bool copies = Path.GetPathRoot(directory) != Path.GetPathRoot(target);
        await NamesAsync(directory, target);
        await UnavailableAsync(directory, target);
        await StopAndHoldAsync(directory, target, copies);
        await KeptOriginalsAsync(directory, target, copies);
        await RecoveryBoundariesAsync(directory, target);
        if (copies) await RestartAsync(directory, target);
        Console.WriteLine(copies ? "PASS recordings are copied to another drive, checked, then removed." : "PASS recordings are moved on the same drive.");
    }

    private static RecordingMover Open(string directory, string name, long reserved = 0) => new(Path.Combine(directory, name + ".json"), () => { }, TimeSpan.FromMilliseconds(50), reserved);

    private static SavedRecording Make(string directory, string title = "Example Game", int megabytes = 3)
    {
        string id = $"game-20261222-210400-{++_made:x6}", folder = Path.Combine(directory, "local", id);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "game.mp4"), RandomNumberGenerator.GetBytes(megabytes * 1024 * 1024 + 17));
        File.WriteAllText(Path.Combine(folder, "recording.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "recording.json.tmp"), "left over");
        return new(id, folder, Start, title, "XBOX", 60);
    }
    private static Dictionary<string, string> Contents(string folder) => Directory.EnumerateFiles(folder).Where(file => !file.EndsWith(".tmp", StringComparison.Ordinal))
        .ToDictionary(file => Path.GetFileName(file), file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
    private static bool Same(Dictionary<string, string> a, Dictionary<string, string> b) => a.Count == b.Count && a.All(pair => b.GetValueOrDefault(pair.Key) == pair.Value);
    private static void Check(bool passed, string problem) { if (!passed) throw new InvalidOperationException(problem); }
    private static async Task<RecordingMoveStatus> WaitAsync(RecordingMover mover, string id, params MoveState[] states)
    {
        for (int i = 0; i < 400; i++)
        {
            if (mover.Moves.FirstOrDefault(move => move.Id == id) is { } move && states.Contains(move.State)) return move;
            await Task.Delay(25);
        }
        throw new InvalidOperationException($"{id} did not become {string.Join(" or ", states)}: {mover.Moves.FirstOrDefault(move => move.Id == id)}");
    }

    private static async Task NamesAsync(string directory, string target)
    {
        string chosen = Directory.CreateDirectory(Path.Combine(target, "names")).FullName;
        await using var mover = Open(directory, "names");
        mover.SetHold(null);
        var older = Make(directory) with { StartedUtc = DateTimeOffset.UtcNow.AddDays(-1) };
        mover.SetFolder(RecordingMover.Recordings, chosen);
        mover.AddNew(RecordingMover.Recordings, [older]);
        Check(mover.Moves.Count == 0, "A recording from before the folder was chosen moved by itself.");

        string parent = Path.Combine(chosen, "AccessRelay Studio", "Recordings"), name = Start.ToLocalTime().ToString("yyyy-MM-dd HH.mm") + " Example Game";
        // Someone else's folder and file already use the first two names.
        Directory.CreateDirectory(Path.Combine(parent, name));
        File.WriteAllText(Path.Combine(parent, name, "mine.txt"), "mine");
        File.WriteAllText(Path.Combine(parent, name + " (2)"), "mine");
        var first = Make(directory); var expected = Contents(first.Folder);
        mover.AddNew(RecordingMover.Recordings, [first, older]);
        var moved = await WaitAsync(mover, first.Id, MoveState.Moved);
        Check(moved.Target == Path.Combine(parent, name + " (3)") && Same(Contents(moved.Target), expected), $"The names or contents are wrong: {moved.Target}");
        Check(!moved.OnThisPc && !File.Exists(Path.Combine(first.Folder, "game.mp4")), "The original stayed.");
        Check(File.ReadAllText(Path.Combine(parent, name, "mine.txt")) == "mine" && Directory.GetFiles(Path.Combine(parent, name)).Length == 1 && File.Exists(Path.Combine(parent, name + " (2)")), "Something that was already there changed.");
        mover.AddNew(RecordingMover.Recordings, [first]);
        Check(mover.Moves.Count == 1, "A moved recording was queued twice.");

        mover.Add(RecordingMover.Recordings, older);
        Check(!(await WaitAsync(mover, older.Id, MoveState.Moved)).OnThisPc, "An older recording did not move on request.");
        var odd = Make(directory, "  A/B: \"C\"?. ");
        mover.AddNew(RecordingMover.Recordings, [odd]);
        Check(Path.GetFileName((await WaitAsync(mover, odd.Id, MoveState.Moved)).Target).EndsWith(" A B C", StringComparison.Ordinal), "An unusual title was not cleaned.");

        // A file has the name of Studio's own folder. Later recordings share the replacement.
        string blocked = Directory.CreateDirectory(Path.Combine(target, "blocked")).FullName;
        File.WriteAllText(Path.Combine(blocked, "AccessRelay Studio"), "mine");
        mover.SetFolder(RecordingMover.Recordings, blocked);
        var (one, two) = (Make(directory, "One"), Make(directory, "Two"));
        mover.AddNew(RecordingMover.Recordings, [one, two]);
        Check(Path.GetDirectoryName((await WaitAsync(mover, one.Id, MoveState.Moved)).Target) == Path.Combine(blocked, "AccessRelay Studio (2)", "Recordings")
            && Path.GetDirectoryName((await WaitAsync(mover, two.Id, MoveState.Moved)).Target) == Path.Combine(blocked, "AccessRelay Studio (2)", "Recordings"), "A file in the way was not avoided.");
        Check(RecordingMover.Location(Path.Combine(chosen, "AccessRelay Studio"), RecordingMover.Diagnostics) == Path.Combine(chosen, "AccessRelay Studio", "Diagnostics"), "Studio's own folder was nested.");
        Console.WriteLine("PASS recordings get dated names, and nothing that was there before changes.");
    }

    private static async Task UnavailableAsync(string directory, string target)
    {
        string chosen = Path.Combine(target, "later");
        await using var mover = Open(directory, "later");
        mover.SetHold(null);
        mover.SetFolder(RecordingMover.Diagnostics, chosen);
        var recording = Make(directory);
        mover.AddNew(RecordingMover.Diagnostics, [recording]);
        for (int i = 0; i < 200 && !(mover.Moves[0].Message.Contains("not available") && mover.Moves[0].State == MoveState.Waiting); i++) await Task.Delay(10);
        Check(mover.Moves[0].Message.Contains("not available") && !Directory.Exists(chosen) && Directory.Exists(recording.Folder), "A missing drive was not handled.");
        Directory.CreateDirectory(chosen);
        Check((await WaitAsync(mover, recording.Id, MoveState.Moved)).Target.StartsWith(Path.Combine(chosen, "AccessRelay Studio", "Diagnostics"), StringComparison.Ordinal), "It did not continue once the drive was back.");
        Console.WriteLine("PASS a disconnected drive only delays the move.");
    }

    private static async Task StopAndHoldAsync(string directory, string target, bool copies)
    {
        string chosen = Directory.CreateDirectory(Path.Combine(target, "stop")).FullName;
        await using var mover = Open(directory, "stop");
        mover.SetFolder(RecordingMover.Recordings, chosen);
        var recording = Make(directory, megabytes: 60); var expected = Contents(recording.Folder);
        mover.AddNew(RecordingMover.Recordings, [recording]);
        await Task.Delay(100);
        Check(mover.Moves[0].State == MoveState.Waiting && mover.Holds(recording.Id) && Directory.GetFileSystemEntries(chosen).Length == 0, "Moving began during a game.");
        if (copies)
        {
            mover.SetHold(null);
            for (int i = 0; i < 2000 && mover.Moves[0].Copied < 5_000_000; i++) await Task.Delay(1);
            mover.SetHold("Playing.");
            await Task.Delay(300);
            long copied = mover.Moves[0].Copied;
            await Task.Delay(300);
            Check(mover.Moves[0].State == MoveState.Copying && mover.Moves[0].Copied == copied && copied < mover.Moves[0].Bytes, $"Copying went on during a game: {mover.Moves[0]}");
        }
        mover.Stop(recording.Id);
        Check(!mover.Holds(recording.Id), "A stopped move still blocks the recording.");
        for (int i = 0; i < 200 && copies && Directory.EnumerateDirectories(Path.Combine(chosen, "AccessRelay Studio", "Recordings")).Any(); i++) await Task.Delay(10);
        Check(!Directory.EnumerateFiles(chosen, "*", SearchOption.AllDirectories).Any() && Same(Contents(recording.Folder), expected), "Stopping left a partial copy or changed the original.");
        mover.SetHold(null);
        mover.Add(RecordingMover.Recordings, recording);
        Check(Same(Contents((await WaitAsync(mover, recording.Id, MoveState.Moved)).Target), expected), "Moving again after a stop failed.");
        mover.Stop(recording.Id);
        await Task.Delay(100);
        Check(mover.Moves[0].State == MoveState.Moved && Same(Contents(mover.Moves[0].Target), expected), "Stopping a finished move changed it.");
        Console.WriteLine("PASS moving waits for the game, stops cleanly and starts again.");
    }

    private static async Task KeptOriginalsAsync(string directory, string target, bool copies)
    {
        string chosen = Directory.CreateDirectory(Path.Combine(target, "kept")).FullName;
        await using var mover = Open(directory, "kept");
        mover.SetHold(null);
        mover.SetFolder(RecordingMover.Recordings, chosen);
        // A player that still has the video open.
        var open = Make(directory);
        using (new FileStream(Path.Combine(open.Folder, "game.mp4"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            mover.AddNew(RecordingMover.Recordings, [open]);
            var kept = await WaitAsync(mover, open.Id, MoveState.Moved);
            Check(kept.OnThisPc && kept.Message.Contains("in use") && Contents(open.Folder).Count == 2 && Same(Contents(kept.Target), Contents(open.Folder)), $"An open recording was not kept: {kept}");
        }
        if (copies)
        {
            await using var full = Open(directory, "full", long.MaxValue / 2);
            full.SetHold(null);
            full.SetFolder(RecordingMover.Recordings, chosen);
            var large = Make(directory);
            full.AddNew(RecordingMover.Recordings, [large]);
            Check((await WaitAsync(full, large.Id, MoveState.Failed)).Message.Contains("free") && Contents(large.Folder).Count == 2, "A full drive was not refused.");
        }
        Console.WriteLine("PASS originals stay when they are open or the drive is full.");
    }

    // Start from the actual journal images found at each crash boundary. No drive is disconnected.
    private static async Task RecoveryBoundariesAsync(string directory, string target)
    {
        foreach (string phase in new[] { "before-check", "after-check", "removing", "only-copy", "mismatch", "unknown" })
        {
            var recording = Make(directory, megabytes: 1);
            var expected = Contents(recording.Folder);
            var chosen = Directory.CreateDirectory(Path.Combine(target, phase)).FullName;
            string archived = Directory.CreateDirectory(Path.Combine(chosen, "saved")).FullName;
            List<RecordingMover.MovedFile> files = [];
            foreach (var (name, hash) in expected)
            {
                var input = new FileInfo(Path.Combine(recording.Folder, name));
                File.Copy(input.FullName, Path.Combine(archived, name));
                files.Add(new() { Name = name, Bytes = input.Length, ChangedUtc = input.LastWriteTimeUtc,
                    Hash = phase == "unknown" ? null : hash.ToLowerInvariant() });
            }
            if (phase is "removing" or "only-copy" or "unknown") File.Delete(Path.Combine(recording.Folder, "game.mp4"));
            if (phase is "only-copy" or "unknown") Directory.Move(recording.Folder, recording.Folder + "-aside");
            if (phase == "mismatch") File.WriteAllText(Path.Combine(archived, "recording.json"), "[]");
            string waiting = Path.Combine(chosen, "offline");
            bool committed = phase is "after-check" or "removing";
            if (committed) Directory.Move(archived, waiting);
            var journal = new RecordingMover.Saved
            {
                Folders = new() { [RecordingMover.Recordings] = chosen },
                Moves = [new() { Id = recording.Id, Folder = recording.Folder, Kind = RecordingMover.Recordings,
                    State = MoveState.Copying, Target = archived, Files = files, Committed = committed, StartedUtc = Start }]
            };
            File.WriteAllBytes(Path.Combine(directory, phase + ".json"),
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(journal, RecordingMoverJson.Default.Saved));
            await using var mover = Open(directory, phase);
            mover.SetHold(null);
            if (committed)
            {
                for (int i = 0; i < 300 && mover.Moves[0].Message.Length == 0; i++) await Task.Delay(10);
                Check(mover.Moves[0].State == MoveState.Waiting && Same(Contents(waiting), expected)
                    && !Directory.Exists(archived), "A verified offline destination was discarded.");
                Directory.Move(waiting, archived);
            }
            if (phase is "mismatch" or "unknown")
            {
                await WaitAsync(mover, recording.Id, MoveState.Failed);
                Check(Same(Contents(phase == "unknown" ? archived : recording.Folder), expected),
                    "The remaining copy was changed without sufficient proof.");
            }
            else
            {
                var result = await WaitAsync(mover, recording.Id, MoveState.Moved);
                Check(!result.OnThisPc && result.Target == archived && Same(expected, Contents(archived)),
                    $"Interrupted {phase} did not retain the verified destination.");
            }
        }
        Console.WriteLine("PASS interrupted transfers, unavailable archives, missing originals and incorrect destinations.");
    }

    private static async Task RestartAsync(string directory, string target)
    {
        string chosen = Directory.CreateDirectory(Path.Combine(target, "restart")).FullName;
        var recording = Make(directory, megabytes: 60); var expected = Contents(recording.Folder);
        await using (var mover = Open(directory, "restart"))
        {
            mover.SetFolder(RecordingMover.Recordings, chosen);
            mover.AddNew(RecordingMover.Recordings, [recording]);
            mover.SetHold(null);
            for (int i = 0; i < 2000 && mover.Moves[0].Copied < 5_000_000; i++) await Task.Delay(1);
        }
        Check(Same(Contents(recording.Folder), expected), "Closing Studio during a move changed the original.");
        await using var again = Open(directory, "restart");
        Check(again.Folder(RecordingMover.Recordings) == chosen, "The chosen folder was forgotten.");
        again.SetHold(null);
        var moved = await WaitAsync(again, recording.Id, MoveState.Moved);
        Check(Same(Contents(moved.Target), expected) && !moved.OnThisPc && !Directory.EnumerateFiles(moved.Target, "*.tmp").Any()
            && Directory.GetDirectories(Path.Combine(chosen, "AccessRelay Studio", "Recordings")).Length == 1, "The move did not continue in the same folder.");
        Console.WriteLine("PASS a move continues after Studio restarts.");
    }
}
