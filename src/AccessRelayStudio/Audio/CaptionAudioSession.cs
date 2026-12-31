using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using NAudio.Wave;

namespace AccessRelayStudio.Audio;

internal sealed record CaptionAudioChunk(long Id, long StartCaptureTicks, long EndCaptureTicks, short[] Pcm,
    bool IsFinal, bool IsSelf, double SnrDb, int VoicedMs);

/// <summary>One explicit source at a time. No disk spool, microphone capture or playback device.</summary>
internal sealed class CaptionAudioSession : IDisposable
{
    private static CaptionAudioSession? _current;
    internal static event Action? XboxChanged;
    internal static bool HasListener => Volatile.Read(ref _current) != null;
    internal static bool WantsXbox => Volatile.Read(ref _current) is { _loopback: false };
    private readonly record struct Packet(short[] Samples, long End, bool Outbound);
    private readonly Channel<Packet> _queue = CreateRing<Packet>();
    internal static Channel<T> CreateRing<T>() => Channel.CreateBounded<T>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        AllowSynchronousContinuations = false,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly bool _loopback, _includeSelf;
    private readonly Action<CaptionAudioChunk> _onChunk;
    private readonly Action<string> _onError;
    private WasapiLoopbackCapture? _capture;
    private long _speech;
    private int _disposed;
    internal long LastSpeechTicks => Volatile.Read(ref _speech);

    internal CaptionAudioSession(bool loopback, Action<CaptionAudioChunk> onChunk, Action<string> onError,
        bool includeSelf = false)
    {
        _loopback = loopback;
        _includeSelf = includeSelf;
        _onChunk = onChunk;
        _onError = onError;
        if (Interlocked.CompareExchange(ref _current, this, null) != null)
            throw new InvalidOperationException("Close the existing caption source first.");
        try
        {
            if (loopback)
            {
                // Shared mode converts the endpoint's mix to mono PCM. Loopback is opt-in.
                _capture = new WasapiLoopbackCapture { WaveFormat = new WaveFormat(16_000, 16, 1) };
                _capture.DataAvailable += Loopback;
                _capture.RecordingStopped += Stopped;
                _capture.StartRecording();
            }
            else XboxChanged?.Invoke();
            new Thread(Pump) { IsBackground = true, Name = "Caption VAD", Priority = ThreadPriority.BelowNormal }.Start();
        }
        catch { Dispose(); throw; }
    }

    private void Loopback(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded is > 0 and <= 32000 && e.BytesRecorded % 2 == 0)
            _queue.Writer.TryWrite(new(MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, e.BytesRecorded)).ToArray(),
                Stopwatch.GetTimestamp(), false));
    }

    private void Stopped(object? sender, StoppedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 0)
            _ = Task.Run(() => _onError("PC caption audio stopped. Reconnect the playback device and restart captions."));
    }

    internal static void OfferXbox(ReadOnlySpan<short> samples, long ticks)
    {
        if (Volatile.Read(ref _current) is { _loopback: false } session)
            session._queue.Writer.TryWrite(new(samples.ToArray(), ticks, false));
    }

    // Called after routing, mute, effects and conversion. Never infer ownership from
    // outbound activity alone. Two teammates may be talking at the same time.
    internal static void OfferOutbound(ReadOnlySpan<float> samples)
    {
        if (Volatile.Read(ref _current) is not { } session || samples.Length is < 3 or > 48_000) return;
        var pcm = new short[samples.Length / 3];
        for (int i = 0, j = 0; i < pcm.Length; i++, j += 3)
            pcm[i] = (short)(Math.Clamp((samples[j] + samples[j + 1] + samples[j + 2]) / 3f, -1f, 1f) * short.MaxValue);
        session._queue.Writer.TryWrite(new(pcm, Stopwatch.GetTimestamp(), true));
    }

    private void Pump()
    {
        try
        {
            using var vad = new CaptionAudioVad(_onError);
            var reference = new CaptionAudioReference();
            void Emit(CaptionAudioChunk chunk)
            {
                if (Volatile.Read(ref _disposed) == 0) _onChunk(chunk);
            }
            var incoming = new CaptionAudioSegmenter(vad.Speech, Emit, reference, _includeSelf);
            var local = _includeSelf ? new CaptionAudioSegmenter(vad.Speech, Emit, null, false) : null;
            while (Volatile.Read(ref _disposed) == 0)
            {
                // Loopback and the outbound voice route stop delivering packets during silence.
                var pending = _queue.Reader.WaitToReadAsync().AsTask();
                while (!pending.Wait(50))
                {
                    long now = Stopwatch.GetTimestamp();
                    incoming.CheckGap(now);
                    local?.CheckGap(now);
                }
                if (!pending.Result) return;
                while (Volatile.Read(ref _disposed) == 0 && _queue.Reader.TryRead(out var packet))
                {
                    if (packet.Outbound)
                    {
                        reference.Add(packet.Samples, packet.End);
                        local?.Append(packet.Samples, packet.End);
                    }
                    else
                    {
                        incoming.Append(packet.Samples, packet.End);
                        Volatile.Write(ref _speech, incoming.LastSpeechTicks);
                    }
                    // A continuous inbound stream must still close a quiet outbound utterance, and vice versa.
                    incoming.CheckGap(packet.End);
                    local?.CheckGap(packet.End);
                }
            }
        }
        catch (Exception) when (Volatile.Read(ref _disposed) != 0) { }
        catch (Exception) { _onError("Caption audio processing stopped. Restart captions."); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.CompareExchange(ref _current, null, this);
        _queue.Writer.TryComplete();
        if (!_loopback) XboxChanged?.Invoke();
        if (_capture is { } capture)
        {
            capture.DataAvailable -= Loopback;
            capture.RecordingStopped -= Stopped;
            try { capture.StopRecording(); }
            catch (COMException) { }
            finally { capture.Dispose(); }
        }
    }
}

// NAudio's SampleToWaveProvider can use a byte[] masquerading as float[].
// Buffer.BlockCopy avoids relying on the array's reported element type.
internal sealed class CaptionAudioMonitor(ISampleProvider source) : ISampleProvider
{
    private float[] _copy = [];
    public WaveFormat WaveFormat => source.WaveFormat;
    public int Read(float[] buffer, int offset, int count)
    {
        int n = source.Read(buffer, offset, count);
        if (n > 0 && CaptionAudioSession.HasListener)
        {
            if (_copy.Length < n) _copy = new float[n];
            Buffer.BlockCopy(buffer, offset * sizeof(float), _copy, 0, n * sizeof(float));
            CaptionAudioSession.OfferOutbound(_copy.AsSpan(0, n));
        }
        return n;
    }
}
