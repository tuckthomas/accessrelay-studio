using System.Diagnostics;
using System.Threading.Channels;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.RemotePlay;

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

// These are desktop-dispatcher operations. Video frames never cross this boundary.
internal sealed record XboxVideoTarget(Func<nint, int, int, CancellationToken, Task> AttachSwapChain,
    Func<CancellationToken, Task<nint>> CreateWindow, Action<int, int> SetSize, Func<Task>? DetachVideo = null);

internal sealed class XboxRemoteConnection : IXboxPlayback
{
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<IXboxMediaPeer> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _worker;
    private readonly object _cancelGate = new();
    private bool _finished;
    private string _status = "Opening AccessRelay Remote Play…";
    private string? _playbackFault;
    private string? _initialOffer;
    private XboxTransportStats? _stats;
    private double _progress = 0.08;
    private bool _videoStarted;
    internal string Status => Volatile.Read(ref _status);
    internal double Progress => Volatile.Read(ref _progress);
    internal bool VideoStarted => Volatile.Read(ref _videoStarted);
    // The owner reads this once, after awaiting Completion.
    internal string? Interruption { get; private set; }
    internal XboxTransportStats? Stats => Volatile.Read(ref _stats);
    internal XboxVideoPreferences Video { get; }
    internal XboxStreamSession Measurements { get; }
    internal XboxStreamHistory? StreamHistory { get; }
    private IXboxMediaPeer? _livePeer;
    internal IXboxMediaPeer? Peer => Volatile.Read(ref _livePeer);
    internal event Action<XboxTitleInfo>? TitleChanged;
    internal bool Ended => _worker.IsCompleted;
    public bool Stopping => _stop.IsCancellationRequested || Ended;
    public Task Completion => _worker;
    public bool ControllerAttached => Peer?.HasControllerOutput == true;
    public Task Ready => _ready.Task;

    private int _voiceRequested, _voice = (int)XboxVoiceState.Connecting;
    private XboxIce[] _localIce = [];
    private bool _firstAnswerAcceptsVoice;
    private long _voiceSamplesQueued, _voiceBlocksRejected, _audioPacketsDropped;
    private RustMediaEngineNative.MediaAudioStatus _audioStatus;
    internal XboxVoiceState VoiceState => Stopping || Peer is null ? XboxVoiceState.NoPlayer : (XboxVoiceState)Volatile.Read(ref _voice);

    internal void RetryVoice()
    {
        Volatile.Write(ref _voiceRequested, 0);
        Interlocked.CompareExchange(ref _voice, (int)XboxVoiceState.Connecting, (int)XboxVoiceState.Refused);
    }

    // The first speech asks the session to open chat audio. Without Voice, no microphone audio is negotiated or sent.
    internal void SendVoice(ReadOnlySpan<float> samples, int leadMilliseconds)
    {
        Volatile.Write(ref _voiceRequested, 1);
        if (VoiceState != XboxVoiceState.Sending) return;
        if (Peer?.SendVoice(samples, leadMilliseconds) == true)
            Interlocked.Add(ref _voiceSamplesQueued, samples.Length);
        else
            Interlocked.Increment(ref _voiceBlocksRejected);
    }

    // Xbox reserves a track even when the initial answer says sendrecv. GStreamer still needs
    // the explicit chat exchange. Rust cannot apply a second answer without a pending SDP change.
    internal static string? CreateChatOffer(IXboxMediaPeer peer, bool firstAnswerAcceptsVoice, CancellationToken ct) =>
        peer.Backend == XboxMediaBackend.Rust && firstAnswerAcceptsVoice ? null : peer.CreateVoiceOffer(ct);

    // Runs on the session worker, which owns every native call on this peer.
    private Task<string>? OfferVoice(IXboxMediaPeer peer, XboxHomeSession session, CancellationToken ct)
    {
        if (RustEngineAudio.Enabled && peer is RustMediaPeer rust)
        {
            // Only the signaling decision and aggregate counters cross this boundary.
            var audio = rust.AudioRoute();
            if (audio.Request != 0 && audio.Request != _audioStatus.Request) RetryVoice();
            if (audio.Request != 0) Volatile.Write(ref _voiceRequested, 1);
            else if (Volatile.Read(ref _voice) == (int)XboxVoiceState.Connecting) Volatile.Write(ref _voiceRequested, 0);
            if (audio.Queued >= _audioStatus.Queued && audio.Rejected >= _audioStatus.Rejected)
            {
                Interlocked.Add(ref _voiceSamplesQueued, (long)(audio.Queued - _audioStatus.Queued));
                Interlocked.Add(ref _voiceBlocksRejected, (long)(audio.Rejected - _audioStatus.Rejected));
            }
            if (audio.Dropped > _audioStatus.Dropped)
                Interlocked.Add(ref _audioPacketsDropped, (long)(audio.Dropped - _audioStatus.Dropped));
            _audioStatus = audio;
        }
        if (Volatile.Read(ref _voiceRequested) == 0 || Volatile.Read(ref _voice) != (int)XboxVoiceState.Connecting) return null;
        try
        {
            string? voiceOffer = CreateChatOffer(peer, _firstAnswerAcceptsVoice, ct);
            if (voiceOffer is null || peer.Backend == XboxMediaBackend.Rust && voiceOffer.Length == 0)
            {
                peer.AllowVoice(true);
                Volatile.Write(ref _voice, (int)XboxVoiceState.Sending);
                Trace("Voice: using the accepted Rust audio negotiation.");
                return null;
            }
            Trace($"Voice: asking the Xbox to open chat audio ({VoiceOfferSummary(_initialOffer, voiceOffer)}).");
            return NegotiateVoiceAsync(session, voiceOffer, _localIce, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && SessionRequestFailure(e)) { RefuseVoice(DescribeSessionFailure(e)); return null; }
    }

    private async Task<string> NegotiateVoiceAsync(XboxHomeSession session, string voiceOffer, XboxIce[] localIce, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        string answer = await session.ExchangeVoiceSdpAsync(voiceOffer, ct);
        try
        {
            var (stateAfterSdp, codeAfterSdp) = await session.SessionStateAsync(ct);
            Trace($"Voice: Xbox session state after SDP: {stateAfterSdp}{(codeAfterSdp is null ? "" : " (" + codeAfterSdp + ")")}.");
        }
        catch (Exception e) when (!ct.IsCancellationRequested && SessionRequestFailure(e))
        {
            Trace($"Voice: Xbox session state check after SDP failed ({DescribeSessionFailure(e)}).");
        }
        if (localIce.Length > 0)
        {
            try { await session.CompleteVoiceIceAsync(localIce, ct, message => Trace(message)); }
            catch (Exception e) when (!ct.IsCancellationRequested && SessionRequestFailure(e))
            {
                Trace($"Voice: Xbox ICE exchange after SDP failed ({DescribeSessionFailure(e)}).");
            }
        }
        return answer;
    }

    private async Task AcceptVoiceAsync(IXboxMediaPeer peer, Task<string> exchange, CancellationToken ct)
    {
        try
        {
            string answer = await exchange;
            peer.AcceptAnswer(answer, ct);
            string direction = XboxVoiceRoute.AudioDirection(answer);
            if (!XboxVoiceRoute.Accepts(direction)) { RefuseVoice("answer " + direction); return; }
            peer.AllowVoice(true);
            Volatile.Write(ref _voice, (int)XboxVoiceState.Sending);
            Trace($"Voice: Xbox chat audio open, answer {direction} ({VoiceAnswerSummary(answer)}).");
        }
        catch (Exception e) when (!ct.IsCancellationRequested && SessionRequestFailure(e)) { RefuseVoice(DescribeSessionFailure(e)); }
    }

    // Voice is optional. Its failure must never end the game stream.
    private static bool SessionRequestFailure(Exception e) => e is HttpRequestException or OperationCanceledException or IOException
        or TimeoutException or InvalidDataException or InvalidOperationException or KeyNotFoundException or System.Text.Json.JsonException;

    private void RefuseVoice(string reason)
    {
        Trace($"Voice: Xbox chat audio unavailable ({reason}).");
        if (RustEngineAudio.Enabled && Peer is RustMediaPeer rust) rust.AllowVoice(false);
        Volatile.Write(ref _voice, (int)XboxVoiceState.Refused);
    }

    internal XboxRemoteConnection(XboxHomeService service, string console, XboxVideoTarget target, bool forceCpu,
        XboxStreamHistory? history = null)
    {
        Video = service.Video;
        StreamHistory = service.StreamHistory = history;
        Measurements = new(Video, DateTimeOffset.UtcNow);
        _worker = Task.Run(async () =>
        {
            Trace("Opening Xbox Remote Play.", start: true);
            history?.Start(Video);
            try { await RunAsync(service, console, target, forceCpu, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            { Trace("Session cancelled."); Volatile.Write(ref _status, "Xbox Remote Play disconnected."); _ready.TrySetCanceled(); }
            catch (Exception e)
            {
                bool connected = _ready.Task.IsCompletedSuccessfully;
                Interruption = XboxPlaybackFault.Interruption(e, connected, _stop.IsCancellationRequested, _playbackFault);
                Trace(Interruption is { } kind ? $"Session ended with {e.GetType().Name} ({kind})." : $"Session ended with {e.GetType().Name}.");
                Volatile.Write(ref _status, !connected ? e.Message : Interruption switch
                {
                    null => "Xbox Remote Play disconnected.",
                    "mediaStalled" => "The Xbox media stream stalled. Check your connection and choose Connect again.",
                    "sessionCheck" => "Studio could not confirm the Xbox session. Choose Connect to start a new session.",
                    "connectionLost" => "The Xbox connection was lost. Choose Connect to start a new session.",
                    "channelAssociation" or "channelSend" or "channelTransport" =>
                        "The Xbox data channel closed. Choose Connect to start a new session.",
                    _ => "Xbox Remote Play ended. Choose Connect to start a new session."
                });
                _ready.TrySetException(e);
            }
            finally
            {
                string end = _stop.IsCancellationRequested ? "userStopped" :
                    !_ready.Task.IsCompletedSuccessfully ? "handshakeFailed" : Interruption ?? "playback";
                history?.Event("ended", end == "userStopped" ? "ok" : "failed", reason: end);
                lock (_cancelGate) { _finished = true; _stop.Dispose(); }
            }
        });
    }

    private readonly record struct TraceEntry(string Line, bool Start, TaskCompletionSource? Flush);
    private static readonly Channel<TraceEntry> TraceQueue = Channel.CreateBounded<TraceEntry>(
        new BoundedChannelOptions(2048) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private static readonly Task TraceWriter = Task.Run(DrainTraceAsync);

    internal static void Trace(string message, bool start = false)
    {
        // Only callers' stage names, states and counters belong here. SDP, addresses and sign-in data stay out of the log.
        string line = $"{DateTimeOffset.Now:O} {message}";
        TraceQueue.Writer.TryWrite(new(line, start, null));
    }

    internal static async Task FlushTraceAsync(int timeoutMs = 500)
    {
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TraceQueue.Writer.TryWrite(new("", false, flushed))) return;
        try { await flushed.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private static async Task DrainTraceAsync()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Diagnostics");
        var path = Path.Combine(directory, "XboxRemotePlay.log");
        StreamWriter? writer = null;
        try
        {
            while (await TraceQueue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                bool dirty = false;
                while (TraceQueue.Reader.TryRead(out var entry))
                {
                    if (entry.Flush is { } flush)
                    {
                        try { if (dirty && writer is not null) writer.Flush(); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                        dirty = false;
                        flush.TrySetResult();
                        continue;
                    }
                    try
                    {
                        if (entry.Start)
                        {
                            writer?.Dispose();
                            writer = null;
                            Directory.CreateDirectory(directory);
                            if (File.Exists(path)) File.Move(path, Path.Combine(directory, "XboxRemotePlay.previous.log"), overwrite: true);
                            writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = false };
                        }
                        else if (writer is null)
                        {
                            Directory.CreateDirectory(directory);
                            writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = false };
                        }
                        writer.WriteLine(entry.Line);
                        dirty = true;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        writer?.Dispose();
                        writer = null;
                    }
                }
                if (dirty && writer is not null)
                {
                    try { writer.Flush(); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        writer.Dispose();
                        writer = null;
                    }
                }
            }
        }
        finally { writer?.Dispose(); }
    }

    internal static bool IsActiveSessionState(string state) => state is "Provisioned" or "ReadyToConnect" or "Provisioning";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(20);

    internal static TimeSpan? SessionRetryDelay(Exception e, bool transportConnected)
    {
        if (!transportConnected || !XboxHomeService.IsTransient(e)) return null;
        return e is XboxHomeHttpException { RetryAfter: { } after } && after > CheckInterval ? after : CheckInterval;
    }

    private static bool CanProbeAfterChat(Exception e, bool voiceRequested, bool transportConnected) =>
        voiceRequested && transportConnected && e is XboxHomeHttpException { StatusCode: System.Net.HttpStatusCode.BadRequest };

    internal static bool CanFallbackFromKeepAlive(Exception e, bool voiceRequested, bool transportConnected, string state) =>
        CanProbeAfterChat(e, voiceRequested, transportConnected) && IsActiveSessionState(state);

    // Run even synchronous credential-store work off the playback loop. The
    // result selects the next check, including the post-chat state fallback.
    internal static async Task<bool> CheckSessionAsync(XboxHomeSession session, bool useStateCheck,
        bool voiceRequested, bool transportConnected, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (useStateCheck)
        {
            var (state, _) = await session.SessionStateAsync(ct);
            if (!IsActiveSessionState(state)) throw new IOException("Xbox session is no longer active.");
            return state != "Provisioned";
        }
        try { await session.KeepAliveAsync(ct); return false; }
        catch (XboxHomeHttpException e) when (!ct.IsCancellationRequested && CanProbeAfterChat(e, voiceRequested, transportConnected))
        {
            Trace($"Xbox keepalive returned {DescribeSessionFailure(e)} after chat audio renegotiation. Checking session state.");
            var (state, code) = await session.SessionStateAsync(ct);
            Trace(code is null ? $"Xbox session state after keepalive 400: {state}." : $"Xbox session state after keepalive 400: {state} ({code}).");
            if (!CanFallbackFromKeepAlive(e, voiceRequested, transportConnected, state)) throw;
            return true;
        }
    }

    internal static string DescribeSessionFailure(Exception e)
    {
        if (e is XboxHomeHttpException http)
        {
            bool safeCode = http.Code.Length is > 0 and <= 64 &&
                http.Code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            string status = http.StatusCode is { } code ? $"HTTP {(int)code} {code}" : "HTTP unknown";
            return safeCode ? $"{status}, code {http.Code}" : status;
        }
        if (e is HttpRequestException req)
            return $"HttpRequestException (status {(req.StatusCode is { } s ? ((int)s).ToString(System.Globalization.CultureInfo.InvariantCulture) : "none")}, {req.HttpRequestError})";
        return e.GetType().Name;
    }

    internal static string VoiceOfferSummary(string? initialOffer, string voiceOffer)
    {
        string summary = SdpStructureSummary(voiceOffer);
        if (initialOffer is null) return summary;
        static string Compare(string a, string b, string prefix)
        {
            static string[] Lines(string sdp, string p) =>
                sdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => l.StartsWith(p, StringComparison.Ordinal)).ToArray();
            return Lines(a, prefix).SequenceEqual(Lines(b, prefix), StringComparer.Ordinal) ? "same" : "changed";
        }
        return $"{summary}, ufrag={Compare(initialOffer, voiceOffer, "a=ice-ufrag:")}, pwd={Compare(initialOffer, voiceOffer, "a=ice-pwd:")}, " +
            $"fp={Compare(initialOffer, voiceOffer, "a=fingerprint:")}, bundle={Compare(initialOffer, voiceOffer, "a=group:BUNDLE")}";
    }

    internal static string VoiceAnswerSummary(string answer) => SdpStructureSummary(answer);

    private static string SdpStructureSummary(string sdp)
    {
        static string Section(string text, string kind)
        {
            var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .SkipWhile(l => !l.StartsWith($"m={kind} ", StringComparison.Ordinal)).ToArray();
            if (lines.Length == 0) return "absent";
            var media = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (media.Length < 2) return "rejected";
            var attrs = lines.Skip(1).TakeWhile(l => !l.StartsWith("m=", StringComparison.Ordinal)).ToArray();
            if (media[1] == "0") return attrs.Contains("a=bundle-only", StringComparer.Ordinal) ? "bundle-only" : "rejected";
            if (kind == "application") return "accepted";
            string dir = attrs.FirstOrDefault(l => l is "a=sendrecv" or "a=recvonly" or "a=sendonly" or "a=inactive")?[2..] ?? "sendrecv";
            var pts = media.Skip(3).Where(p => int.TryParse(p, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int n) && n is >= 0 and <= 127);
            string extra = "";
            if (kind == "audio")
            {
                bool hasMsid = attrs.Any(l => l.StartsWith("a=msid:", StringComparison.Ordinal));
                bool hasSsrc = attrs.Any(l => l.StartsWith("a=ssrc:", StringComparison.Ordinal));
                extra = $" msid={(hasMsid ? "yes" : "no")} ssrc={(hasSsrc ? "yes" : "no")}";
            }
            return $"{dir} pt=[{string.Join(",", pts)}]{extra}";
        }
        string setup = sdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.StartsWith("a=setup:", StringComparison.Ordinal) ? l[8..] : null)
            .FirstOrDefault(v => v is "actpass" or "active" or "passive") ?? "none";
        return $"audio={Section(sdp, "audio")}, video={Section(sdp, "video")}, data={Section(sdp, "application")}, setup={setup}";
    }

    private static string AnswerMedia(string answer, string kind)
    {
        string? line = answer.Split('\n').FirstOrDefault(s => s.StartsWith($"m={kind} ", StringComparison.Ordinal));
        return line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) switch
        { null => "absent", "0" => "rejected", _ => "accepted" };
    }

    // Report only the two offered H.264 payload numbers and validated hex IDs.
    // Session descriptions also carry credentials and network addresses.
    internal static string VideoAnswerSummary(string answer)
    {
        var section = answer.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(line => !line.StartsWith("m=video ", StringComparison.Ordinal)).ToArray();
        if (section.Length == 0) return "absent";
        var media = section[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (media.Length < 4 || media[1] == "0") return "unavailable";
        var attributes = section.Skip(1).TakeWhile(line => !line.StartsWith("m=", StringComparison.Ordinal)).ToArray();
        var payloads = new List<string>();
        foreach (string pt in media.Skip(3).Where(p => p is "96" or "98").Distinct())
        {
            if (!attributes.Contains($"a=rtpmap:{pt} H264/90000", StringComparer.OrdinalIgnoreCase)) continue;
            string prefix = $"a=fmtp:{pt} ";
            var fmt = attributes.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            const string profileField = "profile-level-id=";
            string? id = fmt?[prefix.Length..].Split(';', StringSplitOptions.TrimEntries)
                .FirstOrDefault(x => x.StartsWith(profileField, StringComparison.OrdinalIgnoreCase))?[profileField.Length..];
            payloads.Add(id is { Length: 6 } && id.All(char.IsAsciiHexDigit) ? $"PT{pt} {id}" : $"PT{pt}");
        }
        return payloads.Count == 0 ? "unspecified" : string.Join(", ", payloads);
    }

    private static async Task<IXboxMediaPeer> OpenPlayerAsync(IXboxMediaBackendFactory factory, XboxVideoTarget target,
        bool forceCpu, XboxVideoPreferences video, GStreamerTiming? timing, CancellationToken ct)
    {
        // Both render paths share the same in-flight home session.
        long started = Stopwatch.GetTimestamp();
        bool compose = factory.SupportsComposition();
        Trace($"Media runtime ({factory.Backend}) ready in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
        ct.ThrowIfCancellationRequested();
        if (compose)
        {
            IXboxMediaPeer? candidate = null;
            bool attached = false;
            try
            {
                candidate = factory.Create(true, message => Trace(message), 0, forceCpu, timing, compose: true, video: video);
                var initial = candidate.CompositionSize();
                if (initial.Width <= 0 || initial.Height <= 0) throw new InvalidOperationException("The video surface has no size.");
                await target.AttachSwapChain(candidate.SwapChain, initial.Width, initial.Height, ct);
                attached = true;
                Trace("Video output: D3D12 composition swap chain attached to WinUI.");
                return candidate;
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or NotImplementedException or InvalidCastException
                or ArgumentException or System.Runtime.InteropServices.ExternalException)
            {
                Trace($"Video composition unavailable ({e.GetType().Name}, 0x{e.HResult:X8}).");
            }
            finally { if (!attached) candidate?.Dispose(); }
        }

        ct.ThrowIfCancellationRequested();
        var window = await target.CreateWindow(ct);
        Trace("Video output: native window renderer.");
        return factory.Create(true, message => Trace(message), window, forceCpu, timing, compose: false, video: video);
    }

    private async Task RunAsync(XboxHomeService service, string console, XboxVideoTarget target, bool forceCpu, CancellationToken ct)
    {
        var timing = BenchmarkTrace.Enabled ? new GStreamerTiming() : null;
        var factory = XboxMediaBackendSelection.CreateFactory();
        Trace($"Video preferences: backend {factory.Backend}, resolution {Video.Resolution}, frame rate {Video.FrameRate}, decoder {Video.Decoder}, " +
            $"stream buffer {(int)Video.StreamBuffer} ms, audio buffer {Video.AudioBuffer}.");
        // Check the local installation before asking Xbox to wake. Native plugin
        // discovery, GPU checks and swap-chain setup can run while Xbox provisions.
        factory.CheckInstallation();
        using var provisioning = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var opening = service.OpenAsync(console, provisioning.Token, message => Trace(message));
        IXboxMediaPeer? receiver = null;
        string offer;
        try
        {
            ct.ThrowIfCancellationRequested();
            Volatile.Write(ref _progress, 0.14);
            Volatile.Write(ref _status, "Preparing video surface…");
            receiver = await OpenPlayerAsync(factory, target, forceCpu, Video, timing, ct);
            timing?.Mark("receiver");
            // Setting the local description starts ICE gathering. Only send the
            // offer after provisioning, retaining the full set of candidates.
            Volatile.Write(ref _progress, 0.28);
            Volatile.Write(ref _status, "Connecting to console…");
            offer = receiver.CreateOffer(ct);
            _initialOffer = offer;
            timing?.Mark("offer");
            Trace($"Initial offer: {VoiceAnswerSummary(offer)}.");
            Trace("Local offer prepared. Gathering connection candidates.");
        }
        catch
        {
            try { receiver?.Dispose(); }
            finally { await XboxHomeSession.ReleaseUnclaimedAsync(opening, provisioning); }
            throw;
        }
        using var peer = receiver;
        await using var session = await opening;
        ct.ThrowIfCancellationRequested();
        timing?.Mark("provisioned");
        Trace("Home session provisioned.");
        Volatile.Write(ref _progress, 0.48);
        Volatile.Write(ref _status, "Negotiating Xbox audio, video and input…");
        string answer = await session.ExchangeSdpAsync(offer, ct);
        string firstAudioDirection = XboxVoiceRoute.AudioDirection(answer);
        _firstAnswerAcceptsVoice = XboxVoiceRoute.Accepts(firstAudioDirection);
        Trace($"SDP answer: audio {AnswerMedia(answer, "audio")} ({firstAudioDirection}), video {AnswerMedia(answer, "video")}, data {AnswerMedia(answer, "application")}.");
        Trace($"H264 answer formats: {VideoAnswerSummary(answer)}.");
        long accepting = Stopwatch.GetTimestamp();
        peer.AcceptAnswer(answer, ct);
        timing?.Mark("answer");
        long gathering = Stopwatch.GetTimestamp();
        var local = await peer.LocalIceAsync(ct);
        _localIce = local;
        Trace($"SDP answer applied in {Stopwatch.GetElapsedTime(accepting, gathering).TotalMilliseconds:F0} ms. " +
            $"Local ICE wait {Stopwatch.GetElapsedTime(gathering).TotalMilliseconds:F0} ms.");
        Volatile.Write(ref _progress, 0.65);
        Volatile.Write(ref _status, "Exchanging connection candidates…");
        peer.AddRemoteIce(await session.ExchangeIceAsync(local, ct, message => Trace(message)));
        timing?.Mark("candidates");
        Volatile.Write(ref _progress, 0.80);
        Volatile.Write(ref _status, "Authorizing Xbox stream channels…");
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
        Volatile.Write(ref _progress, 0.92);
        Volatile.Write(ref _status, "Waiting for Xbox video…");
        Action<XboxTitleInfo> onTitleChanged = title =>
        {
            try { TitleChanged?.Invoke(title); }
            catch { /* Never break media loop on UI subscriber errors. */ }
        };
        peer.TitleChanged += onTitleChanged;
        Volatile.Write(ref _livePeer, peer);
        if (RustEngineAudio.Enabled && peer is RustMediaPeer audioPeer) _audioStatus = audioPeer.AudioRoute(1);
        _ready.TrySetResult(peer);
        peer.TakeVideoInterval(); // Exclude session allocation and negotiation from the first playback interval.
        peer.TakeDisplayOverruns();
        ulong? lastRendered = peer.Presentation().Rendered ?? 0;
        long keepAlive = Stopwatch.GetTimestamp(), lastReport = keepAlive;
        var media = new XboxMediaProgress();
        using var keepAliveStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var workerStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workerFault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Fault(Exception ex) { workerFault.TrySetException(ex); workerStop.Cancel(); }
        Task<bool>? ping = null;
        var nextCheck = CheckInterval;
        Task<string>? voice = null;
        int videoStarted = 0, audioStarted = 0;
        bool keepAliveConfirmed = false, keepAliveUseStateCheck = false;
        int checkRetries = 0;
        (int Width, int Height) surface = default;

        // Only the reference backend needs a managed frame pump.
        Task visionWorker = StudioRuntime.Experimental && peer is RustMediaPeer ? Task.CompletedTask : Task.Factory.StartNew(() =>
        {
            try
            {
                while (!workerStop.IsCancellationRequested && peer.WaitForObservation(workerStop.Token))
                    peer.PullFrame(50_000_000);
            }
            catch (OperationCanceledException) when (workerStop.IsCancellationRequested) { }
            catch (Exception e) { Fault(e); }
        }, workerStop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // Dedicated Telemetry worker: keeps 1 Hz get-stats promises and 10 s logging off Vision and Transport.
        var telemetryWorker = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(workerStop.Token).ConfigureAwait(false))
                {
                    var stats = peer.ReadStats(workerStop.Token);
                    if (stats.Path?.Stages is { } stages && BenchmarkTrace.Enabled)
                        BenchmarkTrace.Record("xbox.local-stages", stages);
                    if (timing != null) BenchmarkTrace.Record("xbox.cadence", timing.Sample());
                    Volatile.Write(ref _stats, stats);
                    long sample = Stopwatch.GetTimestamp();
                    StreamHistory?.ObserveGaps(stats);
                    if (media.Stalled(stats))
                    {
                        StreamHistory?.Event("stall", "failed", reason: "mediaStalled");
                        Trace($"Media stalled: audio buffers={stats.DecodedAudioBuffers?.ToString() ?? "none"}, rendered={stats.RenderedFrames?.ToString() ?? "none"}, voice sent={stats.VoicePacketsSent?.ToString() ?? "no"}. {peer.TransportDescription()} {peer.ChannelStatesDescription()}.");
                        throw new XboxPlaybackFault("mediaStalled", "Xbox audio and video stopped arriving.");
                    }
                    if (stats.Width > 0 && stats.Height > 0 && Interlocked.Exchange(ref videoStarted, 1) == 0)
                    {
                        StreamHistory?.Event("videoStarted", "ok");
                        Trace($"Received video: {stats.Width}x{stats.Height}, decoder {stats.VideoDecoder}, {stats.VideoMemory} memory.");
                        Volatile.Write(ref _progress, 1.0);
                        Volatile.Write(ref _videoStarted, true);
                        Volatile.Write(ref _status, "AccessRelay Remote Play connected.");
                    }
                    if (stats.DecodedAudioBuffers > 0 && Interlocked.Exchange(ref audioStarted, 1) == 0)
                        Trace("Received decoded Xbox audio.");
                    if (Stopwatch.GetElapsedTime(lastReport, sample).TotalSeconds >= 10)
                    {
                        static string Value(double? n) => n?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable";
                        long audioDrops = Interlocked.Exchange(ref _audioPacketsDropped, 0);
                        if (audioDrops != 0) Trace($"Dropped {audioDrops} inbound audio packets this interval.");
                        if (VoiceState == XboxVoiceState.Sending)
                            Trace($"Voice: {Interlocked.Exchange(ref _voiceSamplesQueued, 0) / 48} ms queued, " +
                                $"{Interlocked.Exchange(ref _voiceBlocksRejected, 0)} blocks rejected this interval.");
                        var video = peer.TakeVideoInterval();
                        if (stats.Path?.Stages is { } stageSample) Trace($"Local stage sample (ms, empty = unavailable): {stageSample}");
                        Trace($"Decoder buffering: {peer.DecoderSequence}, {video.Buffering}.");
                        if (stats.Path is { } path)
                            Trace($"Local timing: {path.Frames} frames, marker to decode {Value(path.MarkerToDecodeMs)} ms, " +
                                $"buffer residence {Value(path.BufferResidenceMs)} ms, after buffer to decoder {Value(path.BeforeDecodeMs)} ms, " +
                                $"decode median {Value(path.DecodeMs)} ms, local input drain {Value(path.InputDrainMs)} ms ({path.QueueSamples} samples).");
                        double? renderFps = stats.RenderedFrames is ulong rendered && lastRendered is ulong previous && rendered >= previous
                            ? (rendered - previous) / Stopwatch.GetElapsedTime(lastReport, sample).TotalSeconds : null;
                        lastRendered = stats.RenderedFrames;
                        long overruns = peer.TakeDisplayOverruns();
                        var interval = new XboxStreamInterval(Stopwatch.GetElapsedTime(lastReport, sample).TotalSeconds, video.Fps,
                            video.MaxGapMs, stats.RttMs, stats.JitterMs, stats.DecodeMs, video.Packets, video.Lost, video.Late, video.Repaired, overruns);
                        Measurements.Add(interval);
                        StreamHistory?.Sample(interval, stats, sample, video.CounterReset);
                        string input = peer.HasControllerOutput && stats.ControllerWrites is { Samples: > 1 } writes
                            ? $"{writes.Accepted} controller writes, {stats.ControllerStateChanges} state changes, {writes.Rejected} rejected, local handoff p95 {Value(writes.P95Ms)} ms" : "no active controller measurements";
                        Trace($"Stream sample: {Value(video.Fps)} FPS, RTT {Value(stats.RttMs)} ms ({stats.RttSource ?? "unavailable"}), " +
                            $"jitter {Value(stats.JitterMs)} ms, jitter buffer {Value(stats.JitterBufferMs)} ms, decode {Value(stats.DecodeMs)} ms, " +
                            $"loss {Value(video.LossPercent)}% ({video.Lost?.ToString() ?? "unknown"} packets), " +
                            $"{video.Late?.ToString() ?? "unknown"} late, {video.Repaired?.ToString() ?? "unknown"} resent in time, " +
                            $"video {Value(video.Mbps)} Mbps, longest decode gap {Value(video.MaxGapMs)} ms, " +
                            $"{stats.JitterCounters?.ToString() ?? "rtpjitterbuffer unavailable"}, " +
                            $"renderer {Value(renderFps)} FPS, {overruns} display queue overruns, " +
                            $"{XboxPresentationStats.Read(peer.SwapChain)}, {stats.RenderedFrames?.ToString() ?? "unknown"} frames rendered, " +
                            $"{stats.VoicePacketsSent?.ToString() ?? "unreported"} voice packets sent, " +
                            $"{stats.RenderDroppedFrames?.ToString() ?? "unknown"} dropped by player, capture conversion {stats.ColorConversion ?? "pending"}, {input}.");
                        lastReport = sample;
                    }
                }
            }
            catch (OperationCanceledException) when (workerStop.IsCancellationRequested) { }
            catch (Exception e) { Fault(e); }
        }, workerStop.Token);

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (workerFault.Task.IsFaulted) await workerFault.Task.ConfigureAwait(false);
                peer.CheckTransport();
                if (voice is null) voice = OfferVoice(peer, session, keepAliveStop.Token);
                else if (voice.IsCompleted)
                {
                    var answered = voice;
                    voice = null;
                    await AcceptVoiceAsync(peer, answered, ct);
                }
                timing?.CheckFirstRender(peer);
                if (!Volatile.Read(ref _videoStarted) && peer.Presentation().Rendered is > 0)
                {
                    Volatile.Write(ref _progress, 1.0);
                    Volatile.Write(ref _videoStarted, true);
                    Volatile.Write(ref _status, "AccessRelay Remote Play connected.");
                }
                if (peer.SwapChain != 0 &&
                    peer.CompositionSize(waitForFrame: true) is { Width: > 0, Height: > 0 } size && surface != size)
                {
                    surface = size;
                    target.SetSize(size.Width, size.Height);
                    Trace($"Video surface: {size.Width}x{size.Height}.");
                }
                if (ping?.IsCompleted == true)
                {
                    var completed = ping;
                    ping = null;
                    try
                    {
                        bool checkState = await completed;
                        StreamHistory?.Event("sessionCheck", "ok", checkRetries, keepAlive);
                        if (checkRetries > 0) StreamHistory?.Event("recovered", "ok", checkRetries, keepAlive, "sessionCheck");
                        checkRetries = 0;
                        if (keepAliveUseStateCheck && !checkState)
                            Trace("Xbox session returned to Provisioned. Resuming keepalive.");
                        else if (!keepAliveConfirmed && !checkState) Trace("Xbox session keepalive confirmed.");
                        keepAliveUseStateCheck = checkState;
                        keepAliveConfirmed = true;
                        nextCheck = CheckInterval;
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested && SessionRetryDelay(e, peer.IsConnected) is { } retryDelay)
                    {
                        // An unavailable HTTP endpoint does not imply transport loss.
                        // CheckTransport and the media watchdog remain active.
                        StreamHistory?.Event("sessionCheck", "retrying", ++checkRetries, keepAlive, XboxStreamHistory.Reason(e));
                        keepAlive = Stopwatch.GetTimestamp();
                        nextCheck = retryDelay;
                        keepAliveConfirmed = false;
                        Trace($"Xbox session check temporarily unavailable ({DescribeSessionFailure(e)}). Stream connected. Retrying in {nextCheck.TotalSeconds:F0} s.");
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested && SessionRequestFailure(e))
                    {
                        StreamHistory?.Event("sessionCheck", "failed", checkRetries, keepAlive, XboxStreamHistory.Reason(e));
                        Trace($"Xbox session check failed ({DescribeSessionFailure(e)}). {peer.TransportDescription()} {peer.ChannelStatesDescription()}.");
                        throw new XboxPlaybackFault("sessionCheck", "The Xbox session check failed.");
                    }
                }
                if (ping is null && Stopwatch.GetElapsedTime(keepAlive) >= nextCheck)
                {
                    ping = CheckSessionAsync(session, keepAliveUseStateCheck, Volatile.Read(ref _voiceRequested) != 0,
                        peer.IsConnected, keepAliveStop.Token);
                    keepAlive = Stopwatch.GetTimestamp();
                }
                try { await Task.Delay(30, workerStop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (workerFault.Task.IsFaulted)
                {
                    await workerFault.Task.ConfigureAwait(false);
                }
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
            peer.TitleChanged -= onTitleChanged;
            if (RustEngineAudio.Enabled && peer is RustMediaPeer closing) closing.AudioRoute(2);
            Volatile.Write(ref _livePeer, null);
            workerStop.Cancel();
            await visionWorker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await telemetryWorker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (StreamHistory?.ConnectionId != null && Stats is { } final)
            {
                long end = Stopwatch.GetTimestamp();
                double seconds = Stopwatch.GetElapsedTime(lastReport, end).TotalSeconds;
                if (seconds >= 0.1)
                {
                    var tail = peer.TakeVideoInterval();
                    StreamHistory.Sample(new(seconds, tail.Fps, tail.MaxGapMs, final.RttMs, final.JitterMs, final.DecodeMs,
                        tail.Packets, tail.Lost, tail.Late, tail.Repaired, peer.TakeDisplayOverruns()), final, end, tail.CounterReset, partial: true);
                }
            }
            // Detach WinUI SwapChainPanel before disposing the GStreamer sink that owns the swap chain.
            if (target.DetachVideo is { } detach)
            {
                try { await detach().WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                catch (Exception e) when (e is OperationCanceledException or TimeoutException) { }
            }
            peer.Dispose();
            // Avoid waiting on the HTTP timeout after the media transport has ended.
            keepAliveStop.Cancel();
            if (voice != null) await ((Task)voice).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ping != null) await ((Task)ping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await FlushTraceAsync().ConfigureAwait(false);
        }
    }

    public void Cancel() { lock (_cancelGate) { if (!_finished) _stop.Cancel(); } }
}
