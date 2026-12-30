using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AccessRelayStudio.Audio;

/// <summary>One stretch of clean speech from one person, in the time of its own recording.</summary>
internal sealed record SpeechPiece(int Id, int Recording, int StartMs, int EndMs, int Speaker, double Clarity)
{
    public int DurationMs => EndMs - StartMs;
}

/// <summary>Turns speaker turns into pieces that are safe to splice: one voice at a time, audible, unclipped and
/// clearly above the background.</summary>
internal static class SpeechPieces
{
    internal const int GapMs = 1000;
    private const int MinPieceMs = 1000, MaxPieceMs = 12_000, EdgeMs = 60, FrameMs = 20;
    private const double MinClarityDb = 12, MinLevelDb = -45, ClippedShare = 0.002;

    /// <summary>Recordings are analyzed as one track so a person keeps the same number in every recording.</summary>
    internal static float[] Join(IReadOnlyList<float[]> recordings)
    {
        int gap = GapMs * SpeakerDetection.SampleRate / 1000;
        var joined = new float[recordings.Sum(item => item.Length + gap)];
        int at = 0;
        foreach (var recording in recordings) { recording.CopyTo(joined, at); at += recording.Length + gap; }
        return joined;
    }

    internal static SpeechPiece[] Find(IReadOnlyList<float[]> recordings, IReadOnlyList<SpeakerTurn> turns)
    {
        const int rate = SpeakerDetection.SampleRate;
        var pieces = new List<SpeechPiece>();
        double offsetMs = 0;
        for (int recording = 0; recording < recordings.Count; recording++)
        {
            var samples = recordings[recording];
            double lengthMs = samples.Length * 1000d / rate;
            var local = turns.Select(turn => turn with
            {
                StartMs = (int)Math.Max(0, turn.StartMs - offsetMs), EndMs = (int)Math.Min(lengthMs, turn.EndMs - offsetMs)
            }).Where(turn => turn.EndMs > turn.StartMs).ToArray();
            foreach (var (start, end, speaker) in Alone(local))
                foreach (var (from, to) in Split(samples, start + EdgeMs, end - EdgeMs))
                    if (Clarity(samples, from, to) is { } clarity)
                        pieces.Add(new(pieces.Count, recording, from, to, speaker, clarity));
            offsetMs += lengthMs + GapMs;
        }
        return [.. pieces];
    }

    // Resolve every ID against the current analysis. Never take ranges or speaker assignments from the UI.
    internal static SpeechPiece[] SelectSpeaker(IReadOnlyList<SpeechPiece> pieces, int speaker, int[]? ids = null)
    {
        var wanted = ids?.ToHashSet();
        var selected = pieces.Where(piece => piece.Speaker == speaker && (wanted is null || wanted.Contains(piece.Id))).ToArray();
        if (selected.Length == 0 || wanted is not null && selected.Length != wanted.Count)
            throw new InvalidDataException("Choose speech from exactly one speaker.");
        return selected;
    }

    /// <summary>The clearest pieces first, up to the requested length. The last one can be shortened to fit.</summary>
    internal static SpeechPiece[] Best(IEnumerable<SpeechPiece> pieces, int targetMs)
    {
        var chosen = new List<SpeechPiece>();
        int total = 0;
        // Longer pieces carry more of a voice's natural variation, so length breaks near ties in clarity.
        foreach (var piece in pieces.OrderByDescending(piece => piece.Clarity + Math.Min(piece.DurationMs, 6000) / 1000d).ThenBy(piece => piece.Id))
        {
            int room = targetMs - total;
            if (room < MinPieceMs) break;
            var fitted = piece.DurationMs <= room ? piece : piece with { EndMs = piece.StartMs + room };
            chosen.Add(fitted);
            total += fitted.DurationMs;
        }
        return [.. chosen];
    }

    private static IEnumerable<(int Start, int End, int Speaker)> Alone(SpeakerTurn[] turns)
    {
        // Sweep the turn boundaries. Any stretch with a second voice is dropped rather than guessed at.
        var edges = turns.SelectMany(turn => new[] { (Time: turn.StartMs, turn.Speaker, Step: 1), (Time: turn.EndMs, turn.Speaker, Step: -1) })
            .OrderBy(edge => edge.Time).ThenBy(edge => edge.Step).ToArray();
        var active = new Dictionary<int, int>();
        int start = 0, current = -1;
        for (int index = 0; index < edges.Length;)
        {
            int time = edges[index].Time;
            for (; index < edges.Length && edges[index].Time == time; index++)
            {
                int count = active.GetValueOrDefault(edges[index].Speaker) + edges[index].Step;
                if (count == 0) active.Remove(edges[index].Speaker); else active[edges[index].Speaker] = count;
            }
            int next = active.Count == 1 ? active.Keys.First() : -1;
            if (next == current) continue;
            if (current >= 0 && time > start) yield return (start, time, current);
            start = time; current = next;
        }
    }

    private static IEnumerable<(int Start, int End)> Split(float[] samples, int start, int end)
    {
        while (end - start > MaxPieceMs)
        {
            // Cut long speech at its quietest moment, never mid-word if there is a pause to use.
            int from = start + MaxPieceMs / 2, first = Sample(from), last = Math.Min(samples.Length, Sample(start + MaxPieceMs));
            var levels = Levels(samples, first, last);
            int quietest = 0;
            for (int frame = 1; frame < levels.Length; frame++) if (levels[frame] < levels[quietest]) quietest = frame;
            int cut = from + quietest * FrameMs + FrameMs / 2;
            yield return (start, cut);
            start = cut;
        }
        if (end - start >= MinPieceMs) yield return (start, end);
    }

    private static double? Clarity(float[] samples, int startMs, int endMs)
    {
        int first = Sample(startMs), last = Math.Min(samples.Length, Sample(endMs));
        int clipped = 0;
        for (int index = first; index < last; index++) if (Math.Abs(samples[index]) >= 0.999f) clipped++;
        var levels = Levels(samples, first, last);
        if (levels.Length < 10 || clipped > (last - first) * ClippedShare) return null;
        Array.Sort(levels);
        double speech = levels[levels.Length * 9 / 10], clarity = speech - levels[levels.Length / 20];
        return speech < MinLevelDb || clarity < MinClarityDb ? null : Math.Round(Math.Min(clarity, 40), 1);
    }

    private static double[] Levels(float[] samples, int first, int last)
    {
        const int frame = SpeakerDetection.SampleRate * FrameMs / 1000;
        var levels = new double[Math.Max(0, last - first) / frame];
        for (int index = 0; index < levels.Length; index++)
        {
            double sum = 0;
            foreach (float value in samples.AsSpan(first + index * frame, frame)) sum += value * value;
            levels[index] = 10 * Math.Log10(sum / frame + 1e-10);
        }
        return levels;
    }

    private static int Sample(int ms) => (int)(ms * (long)SpeakerDetection.SampleRate / 1000);
}

public sealed partial class VoiceProfiles
{
    /// <summary>Speech kept beside the reference for training a model of this voice.</summary>
    internal const int TrainingSampleRate = 48_000;
    internal const int MaxTrainingMinutes = 30;
    private const string TrainingFile = "training.wav";
    private const int SpliceGapMs = 150, SpliceFadeMs = 10;

    internal static void IsolateRecording(string path, int maxMs, Action<float[], int> write, Action<int> progress,
        CancellationToken cancellation) => ReadClip(ResolveSource(path), input =>
    {
        const int rate = DialogueSeparatorModel.SampleRate;
        var source = Resampled(input, rate);
        long limit = (long)maxMs * rate / 1000;
        int total = 0;
        DialogueSeparatorModel.Separate((buffer, offset, count) =>
        {
            int read = source.Read(buffer, offset, count);
            total += read;
            if (total > limit) throw new InvalidDataException($"Keep all the recordings together under {SpeakerDetection.MaxMinutes} minutes.");
            for (int index = offset; index < offset + read; index++) buffer[index] = Normalize(buffer[index]);
            return read;
        }, (samples, count) =>
        {
            write(samples, count);
            progress((int)(total * 1000L / rate));
        }, null, cancellation);
        return true;
    });

    /// <summary>Decodes a whole recording as 16 kHz mono for speaker detection.</summary>
    internal static float[] ReadRecording(string path, int maxSamples, CancellationToken cancellation) => ReadClip(ResolveSource(path), input =>
    {
        var source = Resampled(input, ReferenceSampleRate);
        var blocks = new List<float[]>();
        int total = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var block = new float[ReferenceSampleRate];
            int read = source.Read(block, 0, block.Length);
            if (read == 0) break;
            total += read;
            if (total > maxSamples)
                throw new InvalidDataException($"Keep all the recordings together under {SpeakerDetection.MaxMinutes} minutes.");
            for (int index = 0; index < read; index++) block[index] = Normalize(block[index]);
            blocks.Add(read == block.Length ? block : block[..read]);
        }
        var samples = new float[total];
        int at = 0;
        foreach (var block in blocks) { block.CopyTo(samples, at); at += block.Length; }
        return samples;
    });

    internal static TemporaryVoiceClip CreateSpeakerTrack(IReadOnlyList<string> recordings, SpeechPiece[] pieces, CancellationToken cancellation)
    {
        RequireOneSpeaker(pieces);
        return TemporaryVoiceClip.Create(ReferenceSampleRate, stream =>
            WriteSplice(stream, recordings, pieces, ReferenceSampleRate, cancellation), cancellation);
    }

    private static void RequireOneSpeaker(IReadOnlyCollection<SpeechPiece> pieces)
    {
        if (pieces.Count == 0 || pieces.Select(piece => piece.Speaker).Distinct().Skip(1).Any())
            throw new InvalidDataException("Choose speech from exactly one speaker.");
    }

    internal VoiceProfile CreateFromPieces(string name, IReadOnlyList<string> recordings, IReadOnlyCollection<SpeechPiece> pieces,
        bool keepTraining, CancellationToken cancellation)
    {
        name = name.Trim();
        if (!ValidName(name)) throw new ArgumentException("Enter a voice profile name between 1 and 80 characters.", nameof(name));
        RequireOneSpeaker(pieces);
        // Models with a short memory only use the start of a reference, so the clearest speech goes first.
        // The pauses between pieces count toward the 30-second limit.
        var reference = SpeechPieces.Best(pieces, MaxSamples / (ReferenceSampleRate / 1000));
        while (SplicedMs(reference) > MaxSamples / (ReferenceSampleRate / 1000))
            reference = SpeechPieces.Best(pieces, reference.Sum(piece => piece.DurationMs) - SpliceGapMs * reference.Length);
        var training = keepTraining
            ? SpeechPieces.Best(pieces, MaxTrainingMinutes * 60_000).OrderBy(piece => piece.Recording).ThenBy(piece => piece.StartMs).ToArray() : [];

        return CommitProfile(temporary =>
        {
            int samples = WriteSplice(Path.Combine(temporary, ReferenceFile), recordings, reference, ReferenceSampleRate, cancellation);
            if (samples < MinSamples) throw new InvalidDataException("Choose at least one second of speech.");
            int kept = training.Length == 0 ? 0
                : WriteSplice(Path.Combine(temporary, TrainingFile), recordings, training, TrainingSampleRate, cancellation);
            return new(1, name, samples, TrainingMs: (int)(kept * 1000L / TrainingSampleRate));
        }, cancellation);
    }

    private const string TrainingFolderPrefix = ".train-";
    private static readonly string[] TrainedFiles = [VoiceTraining.SoundsFile, VoiceTraining.ModelFile];
    private static bool HasTrained(string directory) => TrainedFiles.All(file =>
        new FileInfo(Path.Combine(directory, file)) is { Exists: true, Length: > 0 } info && (info.Attributes & FileAttributes.ReparsePoint) == 0);

    /// <summary>Trains a model from a voice's kept speech. The voice only changes once training has finished.</summary>
    internal Task TrainAsync(Guid id, VoiceTraining trainer, int epochs, Action<TrainingProgress> progress, CancellationToken cancellation) =>
        TrainWithAsync(id, trainer.TrainAsync, epochs, progress, cancellation);

    /// <summary>Trains a model using the supplied local or remote trainer delegate and atomically replaces the voice's trained files.</summary>
    internal async Task TrainWithAsync(Guid id, Func<string, string, int, Action<TrainingProgress>, CancellationToken, Task> trainAsync,
        int epochs, Action<TrainingProgress> progress, CancellationToken cancellation)
    {
        string audio = Path.Combine(Folder(id), TrainingFile);
        if (Read(id, Folder(id)) is not { } profile || !File.Exists(audio) || IsLink(audio))
            throw new InvalidOperationException("This voice has no speech saved for training. Build it from recordings first.");
        if (profile.Training.TotalMilliseconds < VoiceTraining.MinimumMs)
            throw new InvalidOperationException("Training needs at least one minute of clean speech.");
        foreach (string old in Directory.EnumerateDirectories(DirectoryPath, TrainingFolderPrefix + "*")) TryRemoveTraining(old);
        string output = Path.Combine(DirectoryPath, TrainingFolderPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        try
        {
            await trainAsync(audio, output, epochs, progress, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (!HasTrained(output))
                throw new InvalidOperationException("Training finished without valid model files. Try again.");
            if (Read(id, Folder(id)) is null) throw new InvalidOperationException("The voice was deleted while it was training.");
            foreach (string file in TrainedFiles) File.Move(Path.Combine(output, file), Path.Combine(Folder(id), file), overwrite: true);
        }
        finally { TryRemoveTraining(output); }
    }

    private static void TryRemoveTraining(string folder)
    {
        try { if (!IsLink(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Copies the training speech and the trained model to a duplicated voice.</summary>
    internal void CopyTraining(Guid from, Guid to)
    {
        string source = Path.Combine(Folder(from), TrainingFile), metadata = Path.Combine(Folder(to), MetadataFile);
        if (Read(from, Folder(from)) is not { Training.Ticks: > 0 } original || !File.Exists(source) || IsLink(source) || IsLink(metadata)) return;
        File.Copy(source, Path.Combine(Folder(to), TrainingFile));
        if (original.TrainedPath is { } trained)
            foreach (string file in TrainedFiles) File.Copy(Path.Combine(trained, file), Path.Combine(Folder(to), file));
        var document = JsonSerializer.Deserialize<ProfileDocument>(File.ReadAllText(metadata), Json)
            ?? throw new InvalidDataException("Voice metadata is invalid.");
        File.WriteAllText(metadata, JsonSerializer.Serialize(document with { TrainingMs = (int)original.Training.TotalMilliseconds }, Json));
    }

    internal static TimeSpan ReadDuration(string path) => ReadClip(ResolveSource(path), input => input.TotalTime);

    private static int SplicedMs(IReadOnlyCollection<SpeechPiece> pieces) =>
        pieces.Sum(piece => piece.DurationMs) + SpliceGapMs * Math.Max(0, pieces.Count - 1);

    private static int WriteSplice(string destination, IReadOnlyList<string> recordings, IReadOnlyList<SpeechPiece> pieces, int rate,
        CancellationToken cancellation)
    {
        using var file = File.Create(destination);
        return WriteSplice(file, recordings, pieces, rate, cancellation);
    }

    private static int WriteSplice(Stream destination, IReadOnlyList<string> recordings, IReadOnlyList<SpeechPiece> pieces, int rate,
        CancellationToken cancellation)
    {
        // Decode each recording once, then write in the requested order.
        var audio = new float[pieces.Count][];
        foreach (var group in pieces.Select((piece, index) => (piece, index)).GroupBy(item => item.piece.Recording))
            ReadRanges(recordings[group.Key], [.. group.OrderBy(item => item.piece.StartMs)], rate, audio, cancellation);

        using var writer = new WaveFileWriter(destination, new WaveFormat(rate, 16, 1));
        var gap = new float[rate * SpliceGapMs / 1000];
        int written = 0;
        for (int index = 0; index < audio.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (index > 0) { writer.WriteSamples(gap, 0, gap.Length); written += gap.Length; }
            Fade(audio[index], rate * SpliceFadeMs / 1000);
            writer.WriteSamples(audio[index], 0, audio[index].Length);
            written += audio[index].Length;
        }
        return written;
    }

    private static void ReadRanges(string path, (SpeechPiece Piece, int Index)[] ranges, int rate, float[][] audio, CancellationToken cancellation) =>
        ReadClip(ResolveSource(path), input =>
        {
            var source = Resampled(input, rate);
            var discard = new float[rate];
            long position = 0;
            foreach (var (piece, index) in ranges)
            {
                long start = piece.StartMs * (long)rate / 1000;
                while (position < start) position += Fill(discard, (int)Math.Min(discard.Length, start - position));
                audio[index] = new float[(int)(piece.DurationMs * (long)rate / 1000)];
                position += Fill(audio[index], audio[index].Length);
            }
            return true;

            int Fill(float[] buffer, int count)
            {
                for (int at = 0; at < count;)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int read = source.Read(buffer, at, Math.Min(4096, count - at));
                    if (read == 0) throw new InvalidDataException("A recording changed after it was checked. Find the speakers again.");
                    for (int sample = at; sample < at + read; sample++) buffer[sample] = Normalize(buffer[sample]);
                    at += read;
                }
                return count;
            }
        });

    private static ISampleProvider Resampled(WaveStream input, int rate)
    {
        var mono = AsMono(input);
        return mono.WaveFormat.SampleRate == rate ? mono : new WdlResamplingSampleProvider(mono, rate);
    }

    private static void Fade(float[] samples, int length)
    {
        length = Math.Min(length, samples.Length / 2);
        for (int index = 0; index < length; index++)
        {
            float gain = (float)index / length;
            samples[index] *= gain;
            samples[^(index + 1)] *= gain;
        }
    }
}
