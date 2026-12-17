using System.Diagnostics;
using EliteScriptStudio.Core;

namespace EliteScriptStudio.RemotePlay;

// Only this fixed category crosses the player boundary into a report.
// Exception messages and native transport details stay out of the report.
internal sealed class XboxPlaybackFault(string category, string message) : IOException(message)
{
    internal string Category { get; } = category;

    internal static string ChannelCategory(string debug) =>
        debug.Contains("SCTP association went into error state", StringComparison.Ordinal) ? "channelAssociation" :
        debug.Contains("Failed to send data", StringComparison.Ordinal) ? "channelSend" : "channelTransport";

    internal static string? Interruption(Exception error, bool connected, bool stopping, string? original = null) =>
        connected && !stopping ? original ?? (error as XboxPlaybackFault)?.Category ?? "playback" : null;
}

// A sender can stop both media tracks while signaling and the ICE connection
// still look healthy. Only count continuous samples after both tracks started.
// A minimized or occluded player can stop presenting while decoding continues.
internal sealed class XboxMediaProgress
{
    private XboxTransportStats? _previous;
    private long? _stalledSince;

    internal bool Stalled(XboxTransportStats sample)
    {
        var previous = _previous;
        _previous = sample;
        if (previous is not { DecodedAudioBuffers: > 0, RenderedFrames: > 0, DecodedFps: not null } ||
            sample.DecodedAudioBuffers != previous.DecodedAudioBuffers ||
            sample.RenderedFrames != previous.RenderedFrames ||
            sample.DecodedFps is not 0 ||
            sample.Timestamp <= previous.Timestamp ||
            Stopwatch.GetElapsedTime(previous.Timestamp, sample.Timestamp).TotalSeconds > 3)
        {
            _stalledSince = null;
            return false;
        }
        _stalledSince ??= previous.Timestamp;
        return Stopwatch.GetElapsedTime(_stalledSince.Value, sample.Timestamp).TotalSeconds >= 8;
    }
}

internal sealed class XboxRemoteConnection : IXboxPlayback
{
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<GStreamerPeer> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _worker;
    private readonly object _cancelGate = new();
    private bool _finished;
    private string _status = "Opening Xbox Remote Play…";
    private string? _playbackFault;
    private XboxTransportStats? _stats;
    internal string Status => Volatile.Read(ref _status);
    // The owner reads this once, after awaiting Completion.
    internal string? Interruption { get; private set; }
    internal XboxTransportStats? Stats => Volatile.Read(ref _stats);
    private GStreamerPeer? _livePeer;
    internal GStreamerPeer? Peer => Volatile.Read(ref _livePeer);
    internal bool Ended => _worker.IsCompleted;
    public bool Stopping => _stop.IsCancellationRequested || Ended;
    public Task Completion => _worker;
    public bool ControllerAttached => Peer?.HasControllerOutput == true;
    public Task Ready => _ready.Task;

    internal XboxRemoteConnection(XboxHomeService service, string console, nint playbackWindow, bool forceCpu)
    {
        _worker = Task.Run(async () =>
        {
            Trace("Opening Xbox Remote Play.", start: true);
            try { await RunAsync(service, console, playbackWindow, forceCpu, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            { Trace("Session cancelled."); Volatile.Write(ref _status, "Xbox Remote Play disconnected."); _ready.TrySetCanceled(); }
            catch (Exception e)
            {
                Trace("Session ended with " + e.GetType().Name + ".");
                bool connected = _ready.Task.IsCompletedSuccessfully;
                Interruption = XboxPlaybackFault.Interruption(e, connected, _stop.IsCancellationRequested, _playbackFault);
                Volatile.Write(ref _status, !connected ? e.Message : Interruption switch
                {
                    null => "Xbox Remote Play disconnected.",
                    "mediaStalled" => "Xbox audio and video stopped arriving. Check your connection and choose Connect again.",
                    "sessionCheck" => "Studio could not confirm the Xbox session. Choose Connect to start a new session.",
                    "connectionLost" => "The Xbox connection was lost. Choose Connect to start a new session.",
                    "channelAssociation" or "channelSend" or "channelTransport" =>
                        "The Xbox data channel closed. Choose Connect to start a new session.",
                    _ => "Xbox Remote Play ended. Choose Connect to start a new session."
                });
                _ready.TrySetException(e);
            }
            finally { lock (_cancelGate) { _finished = true; _stop.Dispose(); } }
        });
    }

    private static void Trace(string message, bool start = false)
    {
        // Only callers' stage names, states and counters belong here. SDP, addresses and sign-in data stay out of the log.
        try
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "Diagnostics");
            var path = Path.Combine(directory, "XboxRemotePlay.log");
            string line = $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}";
            if (start)
            {
                Directory.CreateDirectory(directory);
                if (File.Exists(path)) File.Move(path, Path.Combine(directory, "XboxRemotePlay.previous.log"), overwrite: true);
                File.WriteAllText(path, line);
            }
            else File.AppendAllText(path, line);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string AnswerMedia(string answer, string kind)
    {
        string? line = answer.Split('\n').FirstOrDefault(s => s.StartsWith($"m={kind} ", StringComparison.Ordinal));
        return line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) switch
        { null => "absent", "0" => "rejected", _ => "accepted" };
    }

    private async Task RunAsync(XboxHomeService service, string console, nint playbackWindow, bool forceCpu, CancellationToken ct)
    {
        var timing = BenchmarkTrace.Enabled ? new GStreamerTiming() : null;
        using var peer = new GStreamerPeer(true, message => Trace(message), playbackWindow, forceCpu, timing);
        timing?.Mark("receiver");
        await using var session = await service.OpenAsync(console, ct);
        timing?.Mark("provisioned");
        Trace("Home session provisioned.");
        Volatile.Write(ref _status, "Negotiating Xbox audio, video and input…");
        string offer = peer.CreateOffer(ct);
        timing?.Mark("offer");
        string answer = await session.ExchangeSdpAsync(offer, ct);
        Trace($"SDP answer: audio {AnswerMedia(answer, "audio")}, video {AnswerMedia(answer, "video")}, data {AnswerMedia(answer, "application")}.");
        peer.AcceptAnswer(answer, ct);
        timing?.Mark("answer");
        var local = await peer.LocalIceAsync(ct);
        peer.AddRemoteIce(await session.ExchangeIceAsync(local, ct, message => Trace(message)));
        timing?.Mark("candidates");
        using var connecting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connecting.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            while (!peer.AdvanceHandshake())
            {
                timing?.CheckFirstRender(peer);
                await Task.Delay(30, connecting.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            string status = $"The Xbox channel handshake timed out. {peer.TransportDescription()}";
            Trace(status);
            throw new TimeoutException(status);
        }
        timing?.Mark("authorized");
        Trace("Xbox data channels connected and authorized.");
        Volatile.Write(ref _status, "Xbox Remote Play connected.");
        Volatile.Write(ref _livePeer, peer);
        _ready.TrySetResult(peer);
        long sample = Stopwatch.GetTimestamp(), keepAlive = sample, lastReport = sample;
        var media = new XboxMediaProgress();
        using var keepAliveStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? ping = null;
        bool videoStarted = false, audioStarted = false;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                peer.CheckTransport();
                peer.PullFrame();
                timing?.CheckFirstRender(peer);
                if (Stopwatch.GetElapsedTime(sample).TotalSeconds >= 1)
                {
                    var stats = peer.ReadStats(ct);
                    if (timing != null) BenchmarkTrace.Record("xbox.cadence", timing.Sample());
                    Volatile.Write(ref _stats, stats); sample = Stopwatch.GetTimestamp();
                    if (media.Stalled(stats))
                        throw new XboxPlaybackFault("mediaStalled", "Xbox audio and video stopped arriving.");
                    if (!videoStarted && stats.Width > 0 && stats.Height > 0)
                    { Trace($"Received video: {stats.Width}x{stats.Height}, decoder {stats.VideoDecoder}, {stats.VideoMemory} memory."); videoStarted = true; }
                    if (!audioStarted && stats.DecodedAudioBuffers > 0) { Trace("Received decoded Xbox audio."); audioStarted = true; }
                    if (Stopwatch.GetElapsedTime(lastReport).TotalSeconds >= 10)
                    {
                        static string Value(double? n) => n?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable";
                        string input = peer.HasControllerOutput && stats.ControllerWrites is { Samples: > 1 } writes
                            ? $"{writes.Accepted} controller writes, {stats.ControllerStateChanges} state changes, {writes.Rejected} rejected, local handoff p95 {Value(writes.P95Ms)} ms" : "no active controller measurements";
                        Trace($"Stream sample: {Value(stats.DecodedFps)} FPS, RTT {Value(stats.RttMs)} ms ({stats.RttSource ?? "unavailable"}), " +
                            $"jitter {Value(stats.JitterMs)} ms, jitter buffer {Value(stats.JitterBufferMs)} ms, decode {Value(stats.DecodeMs)} ms, " +
                            $"loss {Value(stats.PacketLossPercent)}%, {stats.RenderedFrames?.ToString() ?? "unknown"} frames rendered, " +
                            $"{stats.RenderDroppedFrames?.ToString() ?? "unknown"} dropped by player, capture conversion {stats.ColorConversion ?? "pending"}, {input}.");
                        lastReport = sample;
                    }
                }
                if (ping?.IsCompleted == true)
                {
                    var completed = ping;
                    ping = null;
                    try { await completed; }
                    catch (Exception e) when (!ct.IsCancellationRequested &&
                        e is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException)
                    { throw new XboxPlaybackFault("sessionCheck", "The Xbox session check failed."); }
                }
                if (ping is null && Stopwatch.GetElapsedTime(keepAlive).TotalSeconds >= 20)
                { ping = session.KeepAliveAsync(keepAliveStop.Token); keepAlive = Stopwatch.GetTimestamp(); }
            }
        }
        catch (XboxPlaybackFault fault)
        {
            // A failed request to release the session may replace the transport
            // exception during disposal. Report the original interruption.
            _playbackFault = fault.Category;
            throw;
        }
        finally
        {
            Volatile.Write(ref _livePeer, null);
            peer.Dispose();
            if (ping != null)
            {
                // Avoid waiting on the HTTP timeout after the media transport has ended.
                keepAliveStop.Cancel();
                try { await ping; }
                catch (Exception e) when (e is OperationCanceledException or HttpRequestException) { }
            }
        }
    }

    public void Cancel() { lock (_cancelGate) { if (!_finished) _stop.Cancel(); } }
}
