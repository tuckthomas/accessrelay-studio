using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccessRelayStudio.Vision;

internal enum MoveState { Waiting, Copying, Moved, Failed, Stopped }

/// <summary>A finished recording on this PC. <paramref name="Id"/> is the name of its folder.</summary>
internal sealed record SavedRecording(string Id, string Folder, DateTimeOffset StartedUtc, string Title, string Source, double Seconds);

internal sealed record RecordingMoveStatus(string Id, string Kind, DateTimeOffset StartedUtc, string Title, string Source, double Seconds, MoveState State,
    string Message, string Target, bool OnThisPc, long Bytes, long Copied);

/// <summary>
/// Moves finished recordings to a folder the player chose, one at a time. Studio records to this PC first, because the chosen folder can be a network
/// or cloud drive. Moving pauses while someone is playing, continues after Studio restarts, and removes the original only after the copy was read back
/// and every file matched.
/// </summary>
internal sealed class RecordingMover : IAsyncDisposable
{
    internal const string Recordings = "recordings", Diagnostics = "diagnostics";
    internal const string FolderName = "AccessRelay Studio";
    private const int PieceBytes = 4 * 1024 * 1024, RememberedMoves = 500;

    internal sealed class MovedFile
    {
        public required string Name { get; init; }
        public long Bytes { get; set; }
        public DateTime ChangedUtc { get; set; }
        /// <summary>SHA-256 of the original, once its copy is complete.</summary>
        public string? Hash { get; set; }
        [JsonIgnore] public long Copied { get; set; }
    }
    internal sealed class Move
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required string Folder { get; init; }
        public DateTimeOffset StartedUtc { get; init; }
        public string Title { get; init; } = "";
        public string Source { get; init; } = "";
        public double Seconds { get; init; }
        public MoveState State { get; set; }
        public string Message { get; set; } = "";
        /// <summary>The folder Studio created for this recording. Empty until then.</summary>
        public string Target { get; set; } = "";
        /// <summary>The copy was checked and the original is being removed. From here on the copy is never discarded.</summary>
        public bool Committed { get; set; }
        public bool OnThisPc { get; set; } = true;
        public List<MovedFile> Files { get; set; } = [];
        [JsonIgnore] public DateTime RetryUtc { get; set; }
        [JsonIgnore] public int Failures { get; set; }
    }
    internal sealed class Saved
    {
        public Dictionary<string, string> Folders { get; set; } = [];
        /// <summary>Recordings made before the folder was chosen are moved only on request.</summary>
        public Dictionary<string, DateTimeOffset> Since { get; set; } = [];
        public List<Move> Moves { get; set; } = [];
    }

    /// <summary>A problem the player can act on. The recording stays where it is.</summary>
    private sealed class MoveException(string message) : Exception(message);
    /// <summary>The drive is not connected right now, so Studio tries again later.</summary>
    private sealed class FolderUnavailableException(string message) : Exception(message);

    private readonly string _file;
    private readonly Action _changed;
    private readonly TimeSpan _retry;
    private readonly long _reserved;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _closing = new();
    private readonly Saved _saved;
    private readonly Task _worker;
    private CancellationTokenSource? _current;
    private Move? _active;
    private volatile string? _hold = "Waiting for Studio to finish starting.";
    private DateTime _reported;

    internal RecordingMover(string file, Action changed, TimeSpan? retry = null, long reservedBytes = GameRecorder.ReservedDiskBytes)
    {
        _file = file; _changed = changed; _retry = retry ?? TimeSpan.FromSeconds(10); _reserved = reservedBytes;
        _saved = Load(file);
        foreach (var move in _saved.Moves.Where(move => move.State == MoveState.Copying)) move.State = MoveState.Waiting;
        _worker = Task.Run(RunAsync);
    }

    internal string? Folder(string kind) { lock (_gate) return _saved.Folders.GetValueOrDefault(kind); }
    internal string? Hold => _hold;
    internal IReadOnlyList<RecordingMoveStatus> Moves
    {
        get
        {
            lock (_gate) return [.. _saved.Moves.Select(move => new RecordingMoveStatus(move.Id, move.Kind, move.StartedUtc, move.Title, move.Source, move.Seconds,
                move.State, move.Message, move.Target, move.OnThisPc, move.Files.Sum(file => file.Bytes), move.Files.Sum(file => file.Copied)))];
        }
    }

    /// <summary>Null keeps recordings where Studio made them.</summary>
    internal void SetFolder(string kind, string? folder)
    {
        if (kind is not (Recordings or Diagnostics)) throw new ArgumentException("Choose what to move.");
        lock (_gate)
        {
            if (folder is null) { _saved.Folders.Remove(kind); _saved.Since.Remove(kind); }
            else
            {
                if (!_saved.Folders.ContainsKey(kind)) _saved.Since[kind] = DateTimeOffset.UtcNow;
                _saved.Folders[kind] = Path.GetFullPath(folder);
            }
            // A recording that is under way finishes where it began. The rest follow the new choice.
            foreach (var move in _saved.Moves.Where(move => move.Kind == kind && move.State == MoveState.Waiting))
                if (folder is null) StopMove(move); else { move.RetryUtc = default; move.Message = ""; }
            Save();
        }
        _wake.Release(); _changed();
    }

    /// <summary>A reason to wait, such as a running game, or null when moving cannot disturb anything.</summary>
    internal void SetHold(string? reason)
    {
        if (_hold == reason) return;
        _hold = reason;
        if (reason is null) _wake.Release();
        _changed();
    }

    /// <summary>Deleting a recording while it is being moved would leave half of it behind.</summary>
    internal bool Holds(string id) { lock (_gate) return _saved.Moves.Any(move => move.Id == id && move.State is (MoveState.Waiting or MoveState.Copying)); }
    internal string Target(string id) { lock (_gate) return Find(id).Target; }

    /// <summary>Queues recordings that were made since the folder was chosen and are not known yet.</summary>
    internal void AddNew(string kind, IEnumerable<SavedRecording> recordings)
    {
        bool added = false;
        lock (_gate)
        {
            if (!_saved.Folders.ContainsKey(kind) || !_saved.Since.TryGetValue(kind, out var since)) return;
            foreach (var recording in recordings.OrderBy(recording => recording.StartedUtc))
            {
                if (recording.StartedUtc < since || _saved.Moves.Any(move => move.Id == recording.Id)) continue;
                _saved.Moves.Add(Create(kind, recording)); added = true;
            }
            if (added) Save();
        }
        if (!added) return;
        _wake.Release(); _changed();
    }

    /// <summary>Moves one recording on request.</summary>
    internal void Add(string kind, SavedRecording recording)
    {
        lock (_gate)
        {
            if (!_saved.Folders.ContainsKey(kind)) throw new InvalidOperationException("Choose a folder first.");
            var known = _saved.Moves.Find(move => move.Id == recording.Id);
            if (known?.State is MoveState.Waiting or MoveState.Copying) return;
            if (known is not null) _saved.Moves.Remove(known);
            var move = Create(kind, recording);
            // Continue with what an earlier attempt already copied.
            if (known is { Committed: false }) { move.Target = known.Target; move.Files = known.Files; }
            _saved.Moves.Add(move);
            Save();
        }
        _wake.Release(); _changed();
    }

    internal void Stop(string id)
    {
        lock (_gate) { StopMove(Find(id)); Save(); }
        _wake.Release(); _changed();
    }

    private void StopMove(Move move)
    {
        if (move.Committed || move.State is not (MoveState.Waiting or MoveState.Copying)) return;
        move.State = MoveState.Stopped; move.Message = "";
        if (_active == move) _current?.Cancel();
    }

    private Move Find(string id) => _saved.Moves.Find(move => move.Id == id) ?? throw new InvalidOperationException("That recording has not been moved.");
    private static Move Create(string kind, SavedRecording recording) => new()
    {
        Id = recording.Id, Kind = kind, Folder = recording.Folder, StartedUtc = recording.StartedUtc, Title = recording.Title, Source = recording.Source,
        Seconds = recording.Seconds, Files = LocalFiles(recording.Folder)
    };

    private async Task RunAsync()
    {
        var ct = _closing.Token;
        while (!ct.IsCancellationRequested)
        {
            Move? move, stopped;
            TimeSpan wait = Timeout.InfiniteTimeSpan;
            lock (_gate)
            {
                stopped = _saved.Moves.Find(item => item is { State: MoveState.Stopped, Committed: false, Target.Length: > 0 });
                var waiting = _hold is null ? _saved.Moves.Where(item => item.State == MoveState.Waiting).ToArray() : [];
                move = waiting.FirstOrDefault(item => item.RetryUtc <= DateTime.UtcNow);
                if (stopped is null && move is null && waiting.Length > 0)
                    wait = TimeSpan.FromMilliseconds(Math.Clamp((waiting.Min(item => item.RetryUtc) - DateTime.UtcNow).TotalMilliseconds, 10, 600_000));
                if (stopped is null && move is not null)
                {
                    _active = move; _current = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    move.State = MoveState.Copying; move.Message = "";
                }
            }
            if (stopped is not null) { Discard(stopped); continue; }
            if (move is null)
            {
                try { await _wake.WaitAsync(wait, ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            _changed();
            try { await MoveAsync(move, _current!.Token); }
            catch (OperationCanceledException) { lock (_gate) if (move.State == MoveState.Copying) move.State = MoveState.Waiting; }
            catch (FolderUnavailableException error)
            {
                lock (_gate) move.RetryUtc = DateTime.UtcNow + _retry * Math.Min(30, Math.Pow(2, Math.Min(++move.Failures, 10) - 1));
                Finish(move, MoveState.Waiting, error.Message);
            }
            catch (MoveException error) { Finish(move, MoveState.Failed, error.Message); }
            catch (Exception error)
            {
                if (error is not (IOException or UnauthorizedAccessException)) System.Diagnostics.Trace.TraceError("Moving a recording: {0}", error);
                Finish(move, MoveState.Failed, IsFull(error) ? "The chosen folder's drive is full. The recording stays on this PC."
                    : "Studio could not finish moving this recording. It stays on this PC. Close anything that is using it, then try again.");
            }
            finally { lock (_gate) { _active = null; _current?.Dispose(); _current = null; Save(); } _changed(); }
        }
    }

    private void Finish(Move move, MoveState state, string message)
    {
        lock (_gate)
        {
            if (move.State != MoveState.Copying) return; // Stopped by the player in the meantime.
            move.State = state; move.Message = message;
        }
    }

    private async Task MoveAsync(Move move, CancellationToken ct)
    {
        byte[] piece = ArrayPool<byte>.Shared.Rent(PieceBytes);
        try
        {
            // A saved transfer is a request to verify, never authority to delete a local file.
            // A disconnect after the destination was verified must not start a second partial copy.
            if (move.Committed && !Directory.Exists(move.Target))
            {
                bool renamePending = Directory.Exists(Path.GetDirectoryName(move.Target))
                    && move.Files.Count > 0 && move.Files.All(file => file.Hash is null &&
                        new FileInfo(Path.Combine(move.Folder, file.Name)) is { Exists: true } original
                        && original.Length == file.Bytes && original.LastWriteTimeUtc == file.ChangedUtc);
                if (!renamePending)
                    throw new FolderUnavailableException("The verified destination is unavailable. Studio will check again before removing any originals.");
                Uncommit(move);
            }
            if (!Directory.Exists(move.Folder))
            {
                if (move.Target.Length == 0 || move.Files.Count == 0)
                    throw new MoveException("The source is missing and there is no recorded copy to verify. Check the recording folders.");
                if (!Directory.Exists(move.Target))
                    throw new FolderUnavailableException("The recording folders are unavailable. Studio will check again.");
                // A completed same-volume rename has no file hashes. Its committed journal and recorded
                // sizes/times are the only admissible evidence in that case. Copied files require read-back.
                foreach (var file in move.Files)
                {
                    if (file.Hash is null && (!move.Committed ||
                        File.GetLastWriteTimeUtc(Path.Combine(move.Target, file.Name)) != file.ChangedUtc))
                        throw new MoveException("A destination exists, but the original is missing and a match cannot be confirmed.");
                    await VerifyAsync(move, file, piece, ct);
                }
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (move.State != MoveState.Copying) throw new OperationCanceledException();
                    move.Committed = true; move.OnThisPc = false; Save(durable: true);
                }
                Finish(move, MoveState.Moved, "");
                return;
            }
            if (move.Committed && (move.Files.Count == 0 || move.Files.Any(file => file.Hash is null)))
                throw new MoveException("Both folders exist without complete verification data. Studio kept both for review.");
            if (!move.Committed)
            {
                lock (_gate) move.Files = Merge(LocalFiles(move.Folder), move.Files);
                if (move.Files.Count == 0) throw new MoveException("The recording folder is empty.");
                string parent = Parent(move);
                if (move.Target.Length == 0 && Rename(move, parent)) return;
                if (move.Target.Length == 0 || !Directory.Exists(move.Target))
                {
                    foreach (var file in move.Files) file.Hash = null;
                    string created = FreeName(parent, Name(move));
                    Directory.CreateDirectory(created);
                    lock (_gate) { move.Target = created; Save(); }
                }
                long needed = move.Files.Where(file => file.Hash is null).Sum(file => file.Bytes);
                if (GameRecorder.FreeBytes(move.Target) is var free && free - _reserved < needed)
                    throw new MoveException($"The chosen folder's drive has {Size(free)} free and this recording needs {Size(needed)}, with {Size(_reserved)} left over. It stays on this PC.");
                foreach (var file in move.Files) await CopyAsync(move, file, piece, ct);
            }
            foreach (var file in move.Files) await VerifyAsync(move, file, piece, ct);
            lock (_gate)
            {
                // After this a stop is too late, so the checked copy can never be discarded while the original goes.
                ct.ThrowIfCancellationRequested();
                if (move.State != MoveState.Copying) throw new OperationCanceledException();
                move.Committed = true; Save(durable: true);
            }
            var (here, problem) = RemoveOriginal(move);
            lock (_gate) move.OnThisPc = here;
            Finish(move, MoveState.Moved, problem);
        }
        finally { ArrayPool<byte>.Shared.Return(piece); }
    }

    /// <summary>The folder that holds every recording of one kind.</summary>
    private string Parent(Move move)
    {
        string chosen = Folder(move.Kind) ?? throw new MoveException("Choose a folder in Settings first.");
        // Creating the chosen folder itself would hide that its drive is missing.
        if (!Directory.Exists(chosen)) throw new FolderUnavailableException($"{chosen} is not available. Studio keeps trying.");
        string parent = chosen;
        foreach (string name in Subfolders(chosen, move.Kind)) parent = NotAFile(parent, name);
        try { Directory.CreateDirectory(parent); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new MoveException($"Studio cannot save to {chosen}. Choose another folder."); }
        return parent;
    }

    // Choosing Studio's own folder again does not nest a second one inside it.
    private static string[] Subfolders(string chosen, string kind)
    {
        string own = kind == Recordings ? "Recordings" : "Diagnostics";
        return string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(chosen)), FolderName, StringComparison.OrdinalIgnoreCase) ? [own] : [FolderName, own];
    }
    /// <summary>Where recordings go, for display. It does not touch the drive, which may be slow or missing.</summary>
    internal static string Location(string chosen, string kind) => Path.Combine([chosen, .. Subfolders(chosen, kind)]);

    // An existing folder is shared. A file with that name is left alone.
    private static string NotAFile(string parent, string name)
    {
        string path = Path.Combine(parent, name);
        for (int number = 2; File.Exists(path); number++) path = Path.Combine(parent, $"{name} ({number})");
        return path;
    }

    /// <summary>Never reuses a name that is taken, by a folder or a file.</summary>
    private static string FreeName(string parent, string name)
    {
        string path = Path.Combine(parent, name);
        for (int number = 2; Path.Exists(path); number++) path = Path.Combine(parent, $"{name} ({number})");
        return path;
    }

    // On the same drive nothing has to be copied. Windows renames the whole folder at once, or not at all.
    private bool Rename(Move move, string parent)
    {
        if (!string.Equals(Path.GetPathRoot(Path.GetFullPath(move.Folder)), Path.GetPathRoot(parent), StringComparison.OrdinalIgnoreCase)) return false;
        string target = FreeName(parent, Name(move));
        lock (_gate)
        {
            if (move.State != MoveState.Copying) throw new OperationCanceledException();
            move.Target = target; move.Committed = true; Save(durable: true);
        }
        try { Directory.Move(move.Folder, target); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Uncommit(move); return false; }
        lock (_gate) { move.OnThisPc = false; foreach (var file in move.Files) file.Copied = file.Bytes; }
        Finish(move, MoveState.Moved, "");
        return true;
    }
    private void Uncommit(Move move) { lock (_gate) { move.Committed = false; move.Target = ""; Save(); } }

    private async Task CopyAsync(Move move, MovedFile file, byte[] piece, CancellationToken ct)
    {
        string target = Path.Combine(move.Target, file.Name), unfinished = target + ".tmp";
        if (File.Exists(target))
        {
            if (file.Hash is not null && new FileInfo(target).Length == file.Bytes) { Report(file, file.Bytes); return; }
            throw new MoveException($"{move.Target} already has a different {file.Name}. Studio did not replace it. The recording stays on this PC.");
        }
        string hashed;
        await using (var from = new FileStream(Path.Combine(move.Folder, file.Name), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var to = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long copied = 0;
            for (int read; (read = await from.ReadAsync(piece.AsMemory(0, PieceBytes), ct)) > 0;)
            {
                hash.AppendData(piece, 0, read);
                await to.WriteAsync(piece.AsMemory(0, read), ct);
                Report(file, copied += read);
                await WaitUntilIdleAsync(ct);
            }
            if (copied != file.Bytes) throw new MoveException($"{file.Name} changed while it was being copied. Try again.");
            to.Flush(flushToDisk: true);
            hashed = Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        File.SetLastWriteTimeUtc(unfinished, file.ChangedUtc);
        lock (_gate) { file.Hash = hashed; Save(); }
        File.Move(unfinished, target);
    }

    // Read the copy back. Only this allows the original to go.
    private async Task VerifyAsync(Move move, MovedFile file, byte[] piece, CancellationToken ct)
    {
        string path = Path.Combine(move.Target, file.Name);
        var info = new FileInfo(path);
        bool matches = info.Exists && info.Length == file.Bytes;
        if (matches && file.Hash is not null)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            for (int read; (read = await stream.ReadAsync(piece.AsMemory(0, PieceBytes), ct)) > 0;) { hash.AppendData(piece, 0, read); await WaitUntilIdleAsync(ct); }
            matches = Convert.ToHexStringLower(hash.GetHashAndReset()) == file.Hash;
        }
        if (matches) return;
        if (!move.Committed) lock (_gate) { file.Hash = null; Save(); }
        throw new MoveException($"The copy of {file.Name} in the chosen folder does not match. Studio kept the original.");
    }

    // Remove exactly the files that were checked, and only if they have not changed since. Anything else stays, with its folder.
    private static (bool Here, string Problem) RemoveOriginal(Move move)
    {
        if (!Directory.Exists(move.Folder)) return (false, "");
        try
        {
            var files = move.Files.Select(file => (file, info: new FileInfo(Path.Combine(move.Folder, file.Name)))).ToArray();
            if (files.Any(pair => pair.info.Exists && (pair.info.Length != pair.file.Bytes || pair.info.LastWriteTimeUtc != pair.file.ChangedUtc)))
                return (true, "Copied. The original changed afterwards, so Studio kept it on this PC.");
            // Check first, so that an open video keeps the whole recording rather than half of it.
            foreach (var (_, info) in files) if (info.Exists) using (info.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            foreach (var (_, info) in files) info.Delete();
            if (!Directory.EnumerateFileSystemEntries(move.Folder).Any()) Directory.Delete(move.Folder);
            return (false, "");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return (true, "Copied. The original is in use, so Studio kept it on this PC."); }
    }

    // After a stop, take back only what Studio put there, and only while the original is complete.
    private void Discard(Move move)
    {
        try
        {
            bool complete = move.Files.All(file => new FileInfo(Path.Combine(move.Folder, file.Name)) is { Exists: true } info && info.Length == file.Bytes);
            if (complete && Directory.Exists(move.Target))
            {
                foreach (var file in move.Files)
                {
                    File.Delete(Path.Combine(move.Target, file.Name + ".tmp"));
                    if (file.Hash is not null) File.Delete(Path.Combine(move.Target, file.Name));
                }
                if (!Directory.EnumerateFileSystemEntries(move.Target).Any()) Directory.Delete(move.Target);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("Unfinished copy: {0}", error.GetType().Name); }
        lock (_gate)
        {
            if (move.State != MoveState.Stopped) return; // Started again in the meantime.
            move.Target = ""; foreach (var file in move.Files) { file.Hash = null; file.Copied = 0; }
            Save();
        }
        _changed();
    }

    private async Task WaitUntilIdleAsync(CancellationToken ct)
    {
        if (_hold is null) return;
        _changed();
        while (_hold is not null) await Task.Delay(500, ct);
        _changed();
    }

    private static bool IsFull(Exception error) => error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027);

    private static List<MovedFile> LocalFiles(string folder)
    {
        try
        {
            return [.. new DirectoryInfo(folder).EnumerateFiles().Where(file => file.Extension != ".tmp").OrderBy(file => file.Length)
                .Select(file => new MovedFile { Name = file.Name, Bytes = file.Length, ChangedUtc = file.LastWriteTimeUtc })];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }
    // Keep an earlier copy of a file only when the original is still the same one.
    private static List<MovedFile> Merge(List<MovedFile> local, List<MovedFile> known) =>
        [.. local.Select(file => known.Find(old => old.Name == file.Name && old.Bytes == file.Bytes && old.ChangedUtc == file.ChangedUtc) ?? file)];

    /// <summary>Sorts by date and is always a valid Windows folder name, for example "2026-12-22 21.04 Example Game".</summary>
    internal static string Name(Move move)
    {
        string title = new([.. (move.Title.Length > 0 ? move.Title : move.Source).Select(letter =>
            char.IsControl(letter) || Path.GetInvalidFileNameChars().Contains(letter) ? ' ' : letter)]);
        title = string.Join(' ', title.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (title.Length > 80) title = title[..80].Trim();
        return $"{move.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture)} {title}".TrimEnd(' ', '.');
    }
    private static string Size(long bytes) => bytes < 100_000_000 ? $"{Math.Ceiling(bytes / 1e6):0} MB" : (bytes / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    private void Report(MovedFile file, long copied)
    {
        lock (_gate)
        {
            file.Copied = copied;
            if (DateTime.UtcNow - _reported < TimeSpan.FromSeconds(1)) return;
            _reported = DateTime.UtcNow;
        }
        _changed();
    }

    private static Saved Load(string file)
    {
        try { if (File.Exists(file)) return JsonSerializer.Deserialize(File.ReadAllBytes(file), RecordingMoverJson.Default.Saved) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Moving is off until a folder is chosen again. Never guess where recordings should go.
            System.Diagnostics.Trace.TraceWarning("Recording folders: {0}", error.GetType().Name);
        }
        return new();
    }

    private void Save(bool durable = false)
    {
        foreach (var old in _saved.Moves.Where(move => move.State is MoveState.Moved).OrderBy(move => move.StartedUtc).Take(_saved.Moves.Count - RememberedMoves).ToArray())
            _saved.Moves.Remove(old);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            using (var stream = File.Open(_file + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, _saved, RecordingMoverJson.Default.Saved);
                if (durable) stream.Flush(flushToDisk: true);
            }
            File.Move(_file + ".tmp", _file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (durable) throw new MoveException("Could not save the verification result. Studio kept the original.");
            System.Diagnostics.Trace.TraceWarning("Recording folders: {0}", error.GetType().Name);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _closing.Cancel(); _wake.Release();
        try { await _worker.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RecordingMover.Saved))]
internal sealed partial class RecordingMoverJson : JsonSerializerContext;
