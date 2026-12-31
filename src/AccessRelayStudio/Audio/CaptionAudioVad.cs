using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;

namespace AccessRelayStudio.Audio;

/// <summary>Streaming window of the same pyannote segmentation 3.0 bundled with SpeakerHost.</summary>
internal sealed class CaptionAudioVad : IDisposable
{
    private InferenceSession? _model;
    private readonly Action<string> _warn;
    internal CaptionAudioVad(Action<string> warn)
    {
        _warn = warn;
        try
        {
            using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            _model = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "Assets", "SpeakerDetection", "segmentation.onnx"), options);
        }
        catch (Exception) { Degrade(); }
    }

    internal bool Speech(float[] context, bool speaking)
    {
        if (_model == null) return true; // still subject to energy and hangover gates
        try
        {
            using var input = OrtValue.CreateTensorValueFromMemory(context, [1, 1, context.Length]);
            using var options = new RunOptions();
            using var result = _model.Run(options, ["x"], [input], ["y"]);
            var logits = result.First().GetTensorDataAsSpan<float>();
            // Seven log-softmax powerset classes: empty, A/B/C, AB/AC/BC.
            // Score the newest ~100 ms only. The remaining context warms the bidirectional LSTM.
            int votes = 0;
            for (int i = logits.Length - 6 * 7; i < logits.Length; i += 7)
                if (1 - MathF.Exp(logits[i]) >= (speaking ? .36f : .58f)) votes++;
            return votes >= (speaking ? 2 : 3);
        }
        catch (Exception) { Degrade(); return true; }
    }

    private void Degrade()
    {
        _model?.Dispose();
        _model = null;
        _warn("Speech detection model unavailable. Captions are using the energy gate.");
    }
    public void Dispose() => _model?.Dispose();
}

/// <summary>One source per state machine, with globally distinct IDs even for simultaneous local and remote speech.</summary>
internal sealed class CaptionAudioSegmenter(Func<float[], bool, bool> speech, Action<CaptionAudioChunk> emit,
    CaptionAudioReference? reference, bool omitEcho)
{
    private const int Rate = 16_000, Block = Rate / 10, PreRoll = 2 * Block;
    private static long _sequence;
    private readonly float[] _context = new float[8 * Block];
    private readonly short[] _block = new short[Block], _preRoll = new short[PreRoll], _pcm = new short[9 * Rate];
    private int _fill, _prior, _count, _voiced, _quiet, _self, _partial;
    private long _id, _start, _lastPacket;
    private double _noise = 40, _power;
    internal long LastSpeechTicks { get; private set; }
    private static long Ticks(int samples) => samples * Stopwatch.Frequency / Rate;

    internal void Append(ReadOnlySpan<short> data, long end)
    {
        CheckGap(end - Ticks(data.Length));
        _lastPacket = end;
        while (!data.IsEmpty)
        {
            int n = Math.Min(_block.Length - _fill, data.Length);
            data[..n].CopyTo(_block.AsSpan(_fill));
            _fill += n;
            data = data[n..];
            if (_fill < Block) continue;
            Process(end - Ticks(data.Length));
            _fill = 0;
        }
    }

    internal void CheckGap(long now)
    {
        if (_lastPacket == 0 || now - _lastPacket < 4 * Ticks(Block)) return;
        if (_fill > 0)
        {
            _block.AsSpan(_fill).Clear();
            Process(_lastPacket + Ticks(Block - _fill));
        }
        if (_count > 0) Publish(true);
        _lastPacket = _fill = _prior = 0;
        Array.Clear(_context);
    }

    private void Process(long end)
    {
        _context.AsSpan(Block).CopyTo(_context);
        double power = 0;
        for (int i = 0; i < Block; i++)
        {
            _context[_context.Length - Block + i] = _block[i] / 32768f;
            power += (double)_block[i] * _block[i];
        }
        power /= Block;
        double rms = Math.Sqrt(power);
        bool active = _count != 0;
        bool voice = rms >= Math.Max(active ? 52 : 78, _noise * (active ? 1.10 : 1.35)) && speech(_context, active);
        bool echo = voice && reference?.Matches(_block, end) == true;
        if (echo && omitEcho)
        {
            // Local speech already has its own source. Don't duplicate it in incoming pre-roll.
            Array.Clear(_block);
            voice = false;
        }
        if (!voice && !active)
        {
            _noise += .06 * (Math.Clamp(rms, 30, 1000) - _noise);
            if (_prior == PreRoll) _preRoll.AsSpan(Block).CopyTo(_preRoll);
            _prior = Math.Min(PreRoll, _prior + Block);
            _block.CopyTo(_preRoll, _prior - Block);
            return;
        }
        if (!active)
        {
            _id = Interlocked.Increment(ref _sequence);
            _start = end - Ticks(Block + _prior);
            _preRoll.AsSpan(0, _prior).CopyTo(_pcm);
            _count = _prior;
            _prior = 0;
        }
        _block.CopyTo(_pcm, _count);
        _count += Block;
        _partial++;
        if (voice)
        {
            _quiet = 0;
            _voiced++;
            if (echo) _self++;
            _power += power;
            LastSpeechTicks = Math.Max(_start + Ticks(_count), end);
        }
        else _quiet++;
        if (_quiet >= 4 || _count >= _pcm.Length) Publish(true);
        else if (_partial >= 5 && voice) Publish(false);
    }

    private void Publish(bool final)
    {
        // Do not include hangover in the speech-end timestamp or speaker attribution window.
        int samples = _count - _quiet * Block;
        double snr = 10 * Math.Log10(Math.Max(1, _power / _voiced) / (_noise * _noise));
        emit(new(_id, _start, _start + Ticks(samples), _pcm[..samples], final,
            reference == null || _self * 2 > _voiced, snr, _voiced * 100));
        _partial = 0;
        if (!final) return;
        _prior = Math.Min(_quiet * Block, PreRoll);
        _pcm.AsSpan(_count - _prior, _prior).CopyTo(_preRoll);
        _count = _voiced = _quiet = _self = 0;
        _power = 0;
    }
}

/// <summary>Compare waveforms over unknown audio/transport delay. Activity alone is not an echo.</summary>
internal sealed class CaptionAudioReference
{
    private readonly float[] _history = new float[3200]; // 1.6 seconds at 2 kHz
    private int _used, _partial, _sum;
    private long _last;

    internal void Add(ReadOnlySpan<short> samples, long end)
    {
        if (end - _last > Stopwatch.Frequency / 2) _partial = _sum = _used = 0;
        _last = end;
        int n = (_partial + samples.Length) / 8;
        if (_used + n > _history.Length)
        {
            int drop = _used + n - _history.Length;
            _history.AsSpan(drop).CopyTo(_history);
            _used -= drop;
        }
        foreach (short sample in samples)
        {
            _sum += sample;
            if (++_partial < 8) continue;
            _history[_used++] = _sum / 8f;
            _partial = _sum = 0;
        }
    }

    internal bool Matches(ReadOnlySpan<short> block, long end)
    {
        if (_used < 200 || end - _last > Stopwatch.Frequency) return false;
        Span<float> query = stackalloc float[200];
        double q = 0;
        for (int i = 0; i < query.Length; i++)
        {
            int sum = 0;
            for (int j = 0; j < 8; j++) sum += block[8 * i + j];
            query[i] = sum / 8f;
            q += query[i] * query[i];
        }
        if (q < 200 * 40 * 40) return false;
        double energy = 0;
        for (int i = 0; i < _used; i++)
        {
            energy += _history[i] * _history[i];
            int start = i + 1 - query.Length;
            if (start < 0) continue;
            if (energy > 200 * 40 * 40)
            {
                float dot = System.Numerics.Tensors.TensorPrimitives.Dot(query, _history.AsSpan(start, query.Length));
                if (dot > 0 && dot * dot > .46 * energy * q) return true;
            }
            energy -= _history[start] * _history[start];
        }
        return false;
    }
}
