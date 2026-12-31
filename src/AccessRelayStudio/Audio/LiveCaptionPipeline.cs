using System.Diagnostics;
using System.Threading.Channels;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;

namespace AccessRelayStudio.Audio;

/// <summary>All speech work runs off the capture and presentation threads. A final supersedes queued
/// partials for the same utterance. Never let a long inference build an unbounded playback delay.</summary>
internal sealed class LiveCaptionPipeline : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<CaptionAudioChunk> _pending = Channel.CreateBounded<CaptionAudioChunk>(
        new BoundedChannelOptions(8) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly CaptionModels _models;
    private readonly CaptionAudioSession _audio;
    private readonly CaptionVisualWorker? _visual;
    private readonly Action<LiveCaption, string[], float[], int, double, bool> _emit;
    private readonly Action<string> _error;
    private readonly Task _worker;
    private static long _sequence;
    private (long Id, long End, CaptionSpeech Speech)? _lastPartial;
    internal volatile CaptionSettings Options;
    internal string Status => _visual?.Status ?? "Audio only";

    internal LiveCaptionPipeline(CaptionSettings options, CaptionVisualWorker? visual,
        Action<LiveCaption, string[], float[], int, double, bool> emit, Action<string> error)
    {
        Options = options;
        _visual = visual;
        _emit = emit;
        _error = error;
        _models = new(options.SpeechModel, options.Language, options.SpeakerModel);
        try
        {
            _audio = new(options.Loopback, chunk => _pending.Writer.TryWrite(chunk), error, options.Self == "you");
            _worker = Task.Run(() => RunAsync(_stop.Token));
            if (visual != null) visual.SpeechActivity = () => _audio.LastSpeechTicks;
        }
        catch { _models.Dispose(); throw; }
    }

    private async Task RunAsync(CancellationToken token)
    {
        var active = new Dictionary<long, long>();
        try
        {
            try { await _models.WarmSpeechAsync(token); }
            catch (Exception) when (!token.IsCancellationRequested) { _error("Speech model unavailable. Waiting to retry."); }
            if (Options.Recognition)
            {
                try { await _models.WarmSpeakerAsync(token); }
                catch (Exception) when (!token.IsCancellationRequested) { _error("Using on-screen names without voice matching."); }
            }
            while (await _pending.Reader.WaitToReadAsync(token))
            {
                var batch = new List<CaptionAudioChunk>();
                while (batch.Count < 8 && _pending.Reader.TryRead(out var chunk))
                {
                    batch.RemoveAll(c => c.Id == chunk.Id);
                    batch.Add(chunk);
                }
                foreach (var c in batch)
                {
                    token.ThrowIfCancellationRequested();
                    if (!active.TryGetValue(c.Id, out long id))
                    {
                        if (active.Count >= 8) active.Remove(active.Keys.First());
                        active[c.Id] = id = Interlocked.Increment(ref _sequence);
                    }
                    if (c.IsFinal) active.Remove(c.Id);
                    try { await ProcessAsync(c, id, true, token); }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        _error("Transcription failed. Check the selected model and language. Studio will retry on the next phrase.");
                        if (c.IsFinal) Emit(c, id, "", null, 0, [], []);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _models.Dispose(); _stop.Dispose(); }
    }

    private async Task ProcessAsync(CaptionAudioChunk c, long id, bool split, CancellationToken token)
    {
        var s = Options;
        if (c.IsSelf && s.Self == "suppress") { Emit(c, id, "", null, 0, [], []); return; }
        bool you = c.IsSelf && s.Self == "you";
        string[] Names() => you ? [] : _visual?.Speakers(c.StartCaptureTicks, c.EndCaptureTicks, s.Lead, s.Lag, s.Hold) ?? [];
        var names = Names();
        if (s.RequireIndicator && !you && names.Length == 0)
        {
            if (c.IsFinal) Emit(c, id, "", null, 0, [], []);
            return;
        }

        float[] vector = [];
        if (c.IsFinal && !you && s.Recognition && c.VoicedMs >= 650 && c.SnrDb >= 8)
        {
            CaptionEmbedding? embedding = null;
            try { embedding = await _models.EmbedAsync(c.Pcm, split && names.Length > 1, token); }
            catch (Exception) when (!token.IsCancellationRequested)
            { _error("Speaker recognition unavailable. Using on-screen names when present."); }
            if (embedding is { } result)
            {
                vector = result.Vector;
                var turns = result.Turns.OrderBy(t => t.StartMs).ToArray();
                if (split && turns.Length is >= 2 and <= 12 && turns.Select(t => t.Speaker).Distinct().Count() > 1
                    && turns.All(t => t.StartMs >= 0 && t.EndMs <= c.Pcm.Length / 16 && t.EndMs - t.StartMs >= 200)
                    && turns.Zip(turns.Skip(1)).All(p => p.First.EndMs <= p.Second.StartMs + 60))
                {
                    // Never transcribe two copies of truly simultaneous speech.
                    for (int i = 0; i < turns.Length; i++)
                    {
                        var t = turns[i];
                        long At(int ms) => c.StartCaptureTicks + ms * Stopwatch.Frequency / 1000;
                        var sub = c with { Pcm = c.Pcm[(16 * t.StartMs)..(16 * t.EndMs)],
                            StartCaptureTicks = At(t.StartMs), EndCaptureTicks = At(t.EndMs),
                            VoicedMs = Math.Min(c.VoicedMs, t.EndMs - t.StartMs) };
                        await ProcessAsync(sub, i == 0 ? id : Interlocked.Increment(ref _sequence), false, token);
                    }
                    return;
                }
            }
        }
        // A final following silence often contains exactly the same PCM as the last partial.
        // Segment IDs and sample-derived end ticks identify that immutable prefix.
        var speech = c.IsFinal && split && _lastPartial is { } last && last.Id == id && last.End == c.EndCaptureTicks
            ? last.Speech : await _models.TranscribeAsync(c.Pcm, token);
        _lastPartial = c.IsFinal ? null : (id, c.EndCaptureTicks, speech);
        token.ThrowIfCancellationRequested();
        Emit(c, id, speech.Text, speech.Confidence, speech.InferenceMs, Names(), vector);
    }

    private void Emit(CaptionAudioChunk chunk, long id, string text, float? confidence, double ms, string[] names, float[] vector)
    {
        if (_stop.IsCancellationRequested) return;
        _emit(new(id, chunk.StartCaptureTicks, chunk.EndCaptureTicks, "", text.Trim(), chunk.IsFinal, confidence, ms,
            DateTimeOffset.Now, Stopwatch.GetTimestamp()), names, vector, chunk.VoicedMs, chunk.SnrDb, chunk.IsSelf);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _pending.Writer.TryComplete();
        _visual?.Dispose();
        _audio.Dispose();
    }
}
