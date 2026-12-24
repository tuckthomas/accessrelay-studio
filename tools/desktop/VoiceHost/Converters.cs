using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using static AudioCpp;

/// <summary>Changes 160 ms blocks of 48 kHz speech into the reference voice.</summary>
internal abstract class Converter : IDisposable
{
    internal const int AppRate = LiveWindow.Rate, BlockSamples = LiveWindow.Block;
    private readonly IntPtr _registry, _model;
    protected readonly IntPtr Session, Request;

    /// <param name="options">Session options, as name and value.</param>
    protected Converter(string family, string model, string mode, string backend, int threads, float[] reference, int referenceRate,
        params (string Name, string Value)[] options)
    {
        try
        {
            Check(audiocpp_registry_create(IntPtr.Zero, out _registry));
            var config = new ModelConfig { Family = Constant(family), Spec = Constant("embedded") };
            Check(audiocpp_model_load(_registry, Utf8(model), ref config, IntPtr.Zero, out _model));
            var compute = new BackendConfig { Backend = Constant(backend), Threads = threads };
            IntPtr settings = audiocpp_options_create();
            try
            {
                foreach (var option in options) Check(audiocpp_options_set(settings, Utf8(option.Name), Utf8(option.Value)));
                Check(audiocpp_session_create(_model, Utf8("vc"), Utf8(mode), ref compute, settings, out Session));
            }
            finally { audiocpp_options_free(settings); }
            Request = audiocpp_request_create();
            if (Request == IntPtr.Zero) throw new OutOfMemoryException();
            Check(audiocpp_request_set_voice_audio(Request, reference, (UIntPtr)reference.Length, referenceRate, 1));
        }
        catch { Dispose(); throw; }
    }

    internal static Converter Open(string family, string model, string reference, bool cpu)
    {
        switch (family)
        {
            case "meanvc2":
                var speech = Wav.ReadReference(reference, 10, MeanVc2.ModelRate);
                if (cpu) return Prepare(new MeanVc2(model, "cpu", speech));
                try { return Prepare(new MeanVc2(model, "vulkan", speech)); }
                catch (InvalidOperationException error)
                {
                    Console.Error.WriteLine("Vulkan setup: " + error.Message + " Trying the processor.");
                    return Prepare(new MeanVc2(model, "cpu", speech));
                }
            case "miocodec":
                var voice = Wav.ReadReference(reference, 3, MioCodec.ModelRate);
                try { return Prepare(new MioCodec(model, cpu ? "cpu" : "vulkan", voice)); }
                catch (InvalidOperationException error) when (error.Message.Contains("Vulkan backend requested")) { throw NeedsGpu(error); }
            default:
                var (samples, rate) = Wav.Read(reference, WholeClip.ReferenceSeconds(family));
                try { return Prepare(new WholeClip(family, model, cpu ? "cpu" : "vulkan", samples, rate)); }
                catch (InvalidOperationException error) when (error.Message.Contains("Vulkan backend requested")) { throw NeedsGpu(error); }
        }
    }

    private static InvalidOperationException NeedsGpu(Exception error) =>
        new InvalidOperationException("This model needs a graphics card with a working Vulkan driver. Install the latest driver for your GPU.", error);

    // The first blocks compile shaders and allocate memory. Do that before reporting ready.
    private static Converter Prepare(Converter converter)
    {
        try
        {
            for (int block = 0; block < 4; block++) converter.Run(converter.WarmUp());
            converter.Reset();
            return converter;
        }
        catch { converter.Dispose(); throw; }
    }

    internal abstract float[] Run(float[] input);
    protected virtual float[] WarmUp() => new float[BlockSamples];
    protected abstract void Reset();

    public void Dispose()
    {
        if (Request != IntPtr.Zero) audiocpp_request_free(Request);
        if (Session != IntPtr.Zero) audiocpp_session_free(Session);
        if (_model != IntPtr.Zero) audiocpp_model_free(_model);
        if (_registry != IntPtr.Zero) audiocpp_registry_free(_registry);
    }

    // A handful of short names, kept for the life of this process.
    private static IntPtr Constant(string value)
    {
        byte[] bytes = Utf8(value);
        IntPtr pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return pointer;
    }

    protected static float Finite(float sample) => LiveWindow.Finite(sample);

    internal static void Resample(float[] input, int start, int length, int from, float[] output, int offset, int count, int to)
    {
        for (int index = 0; index < count; index++)
        {
            long position = (long)index * from;
            int low = (int)Math.Min(position / to, length - 1), high = Math.Min(low + 1, length - 1);
            float fraction = position % to / (float)to;
            output[offset + index] = input[start + low] + (input[start + high] - input[start + low]) * fraction;
        }
    }
}

internal sealed class MeanVc2(string model, string backend, float[] reference)
    : Converter("meanvc2", model, "streaming", backend, 4, reference, ModelRate)
{
    internal const int ModelRate = 16000;
    private readonly List<float> _output = new List<float>();
    private long _position;
    private bool _started;

    protected override void Reset() { Check(audiocpp_stream_start(Session, Request)); _position = 0; _started = true; }

    internal override float[] Run(float[] input)
    {
        if (!_started) Reset();
        for (int index = 0; index < input.Length; index++) input[index] = Finite(input[index]);
        _output.Clear();
        Check(audiocpp_stream_push(Session, input, (UIntPtr)input.Length, AppRate, 1, _position, out var item));
        _position += input.Length;
        if (item != IntPtr.Zero) Append(item);
        // A push can queue more audio than the event it returns.
        while (true)
        {
            Check(audiocpp_stream_next_event(Session, out item));
            if (item == IntPtr.Zero) break;
            Append(item);
        }
        return _output.ToArray();
    }

    private void Append(IntPtr item)
    {
        float[]? samples;
        int rate;
        try { samples = Audio(audiocpp_event_as_result(item), out rate); }
        finally { audiocpp_event_free(item); }
        if (samples == null) return;
        if (rate != ModelRate || _output.Count + samples.Length * 3 > AppRate) throw new InvalidDataException("MeanVC2 returned an unexpected audio block.");
        var block = new float[samples.Length * 3];
        Resample(samples, 0, samples.Length, ModelRate, block, 0, block.Length, AppRate);
        foreach (float sample in block) _output.Add(Finite(sample));
    }
}

internal sealed class MioCodec(string model, string backend, float[] reference)
    : Converter("miocodec", model, "offline", backend, 6, reference, ModelRate, ("miocodec.weight_type", "native"))
{
    internal const int ModelRate = 44100;
    private const int ModelBlock = BlockSamples * ModelRate / AppRate, Hop = ModelRate / 25;
    private const int Window = (ModelBlock * 2 + Hop - 1) / Hop * Hop;
    // Each block is converted together with the one before it, for context.
    private readonly float[] _context = new float[BlockSamples * 2], _source = new float[Window];
    private float _last;

    protected override void Reset() { Array.Clear(_context, 0, _context.Length); _last = 0; }

    internal override float[] Run(float[] input)
    {
        Array.Copy(_context, BlockSamples, _context, 0, BlockSamples);
        for (int index = 0; index < BlockSamples; index++) _context[BlockSamples + index] = Finite(input[index]);
        Resample(_context, 0, _context.Length, AppRate, _source, 0, ModelBlock * 2, ModelRate);
        Check(audiocpp_request_set_audio(Request, _source, (UIntPtr)_source.Length, ModelRate, 1));
        Check(audiocpp_session_run(Session, Request, out var result));
        float[]? samples;
        int rate;
        try { samples = Audio(result, out rate); }
        finally { audiocpp_result_free(result); }
        if (samples == null || samples.Length < ModelBlock * 2 || rate != ModelRate) throw new InvalidDataException("MioCodec returned an unexpected audio format.");
        var output = new float[BlockSamples];
        Resample(samples, ModelBlock, samples.Length - ModelBlock, ModelRate, output, 0, output.Length, AppRate);

        // Blend the first millisecond from the previous block's end to hide the seam.
        const int ramp = AppRate / 1000;
        float step = _last - Finite(output[0]);
        for (int index = 0; index < output.Length; index++)
            output[index] = Finite(output[index] + (index < ramp ? step * (1 - index / (float)ramp) : 0));
        _last = output[output.Length - 1];
        return output;
    }
}

/// <summary>Runs a model that converts whole clips on a moving window of live speech.</summary>
internal sealed class WholeClip : Converter
{
    private sealed class Plan
    {
        internal int ModelRate, ContextBlocks, GuardMs;
        /// <summary>The engine studies the reference again for every block, so a longer one costs time.</summary>
        internal int ReferenceSeconds;
        internal (string Name, string Value)[] Request = new (string, string)[0];
    }

    // A fixed seed keeps the noise the same from block to block, so neighbouring results match.
    private static Plan For(string family) => family switch
    {
        "tone_color_vc" => new Plan { ModelRate = 22050, ContextBlocks = 5, GuardMs = 30, ReferenceSeconds = 10, Request = new[] { ("seed", "1234") } },
        // This route is the one that Seed-VC's authors use for live speech.
        "seed_vc" => new Plan { ModelRate = 22050, ContextBlocks = 9, GuardMs = 30, ReferenceSeconds = 5,
            Request = new[] { ("route", "v1_xlsr_hift_vc"), ("num_inference_steps", "8"), ("seed", "1234") } },
        "chatterbox" => new Plan { ModelRate = 16000, ContextBlocks = 9, GuardMs = 50, ReferenceSeconds = 5,
            Request = new[] { ("num_inference_steps", "6"), ("seed", "1234") } },
        _ => throw new ArgumentException("This voice model family is not supported.")
    };
    internal static int ReferenceSeconds(string family) => For(family).ReferenceSeconds;

    private readonly Plan _plan;
    private readonly LiveWindow _window;

    internal WholeClip(string family, string model, string backend, float[] reference, int referenceRate)
        : base(family, model, "offline", backend, 6, Resampler.Convert(reference, referenceRate, For(family).ModelRate, 0,
            (int)((long)reference.Length * For(family).ModelRate / referenceRate)), For(family).ModelRate)
    {
        _plan = For(family);
        _window = new LiveWindow(_plan.ContextBlocks, _plan.GuardMs);
        foreach (var option in _plan.Request) Check(audiocpp_request_set_option(Request, Utf8(option.Name), Utf8(option.Value)));
    }

    protected override void Reset() => _window.Reset();

    // Silence would skip the model, so warm it up with a quiet buzz.
    protected override float[] WarmUp()
    {
        var sound = new float[BlockSamples];
        for (int index = 0; index < sound.Length; index++) sound[index] = (index % 320 / 320f - 0.5f) * 0.2f;
        return sound;
    }

    internal override float[] Run(float[] input)
    {
        if (!_window.Push(input)) return _window.Take(null, AppRate);
        float[] source = _window.Source(_plan.ModelRate);
        Check(audiocpp_request_set_audio(Request, source, (UIntPtr)source.Length, _plan.ModelRate, 1));
        Check(audiocpp_session_run(Session, Request, out var result));
        float[]? samples;
        int rate;
        try { samples = Audio(result, out rate); }
        finally { audiocpp_result_free(result); }
        if (samples == null || rate < 16000 || rate > AppRate) throw new InvalidDataException("The voice model returned an unexpected audio format.");
        return _window.Take(samples, rate);
    }
}

internal static class Wav
{
    internal static float[] ReadReference(string path, int seconds, int rate)
    {
        var (input, sourceRate) = Read(path, seconds);
        var output = new float[(int)((long)input.Length * rate / sourceRate)];
        Converter.Resample(input, 0, input.Length, sourceRate, output, 0, output.Length, rate);
        return output;
    }

    /// <summary>Reads the start of a saved voice, which Studio stores as 16-bit mono PCM.</summary>
    internal static (float[] Samples, int Rate) Read(string path, int seconds)
    {
        var file = new FileInfo(path);
        if (file.Length < 44 || file.Length > 8 * 1024 * 1024) throw new InvalidDataException("The reference voice must be a short WAV file.");
        byte[] bytes = File.ReadAllBytes(path);
        if (BitConverter.ToUInt32(bytes, 0) != 0x46464952 || BitConverter.ToUInt32(bytes, 8) != 0x45564157)
            throw new InvalidDataException("The reference voice is not a readable WAV file.");
        int sourceRate = 0, start = 0, length = 0;
        for (long chunk = 12; chunk + 8 <= bytes.Length;)
        {
            uint kind = BitConverter.ToUInt32(bytes, (int)chunk), size = BitConverter.ToUInt32(bytes, (int)chunk + 4);
            chunk += 8;
            if (size > bytes.Length - chunk) throw new InvalidDataException("The reference voice file is incomplete.");
            if (kind == 0x20746d66 && size >= 16) // "fmt "
            {
                if (BitConverter.ToUInt16(bytes, (int)chunk) != 1 || BitConverter.ToUInt16(bytes, (int)chunk + 2) != 1 || BitConverter.ToUInt16(bytes, (int)chunk + 14) != 16)
                    throw new InvalidDataException("The reference voice must be 16-bit mono PCM.");
                sourceRate = BitConverter.ToInt32(bytes, (int)chunk + 4);
            }
            else if (kind == 0x61746164 && start == 0) { start = (int)chunk; length = (int)size; } // "data"
            chunk += size + (size & 1);
        }
        if (sourceRate < 8000 || sourceRate > 96000 || length / 2 < sourceRate / 2) throw new InvalidDataException("The reference voice has no usable speech.");
        var input = new float[Math.Min(length / 2, sourceRate * seconds)];
        for (int index = 0; index < input.Length; index++) input[index] = BitConverter.ToInt16(bytes, start + index * 2) / 32768f;
        return (input, sourceRate);
    }
}
