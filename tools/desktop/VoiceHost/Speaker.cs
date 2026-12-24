using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using static AudioCpp;

/// <summary>Turns typed text into speech with one downloaded model, in a saved voice when there is one.
/// Writes READY, then answers each text (a byte count and that much UTF-8) with a sample rate, a sample count and that many float samples.
/// A rate of 0 means the text failed: a byte count and a UTF-8 message follow, and the model stays loaded.</summary>
internal sealed class Speaker : IDisposable
{
    internal const int MaxTextBytes = 16 * 1024;
    private const int MaxSeconds = 300, ReferenceRate = 16000, ReferenceSeconds = 30;
    private readonly IntPtr _registry, _model, _session;
    private readonly float[]? _reference;
    private readonly string? _transcript;

    private Speaker(string family, string model, string backend, float[]? reference, string? transcript)
    {
        _reference = reference;
        try
        {
            Check(audiocpp_registry_create(IntPtr.Zero, out _registry));
            // The engine uses the description inside the file, or its own copy for files without one.
            var config = new ModelConfig { Family = Constant(family) };
            Check(audiocpp_model_load(_registry, Utf8(model), ref config, IntPtr.Zero, out _model));
            string task = reference != null && audiocpp_model_supports(_model, Utf8("clon"), Utf8("offline")) != 0 ? "clon" : "tts";
            if (audiocpp_model_supports(_model, Utf8(task), Utf8("offline")) == 0) throw new InvalidOperationException("This model can't speak typed text.");
            if (!string.IsNullOrWhiteSpace(transcript) && TakesOption(_model, "reference_text")) _transcript = transcript;
            var compute = new BackendConfig { Backend = Constant(backend), Threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2)) };
            Check(audiocpp_session_create(_model, Utf8(task), Utf8("offline"), ref compute, IntPtr.Zero, out _session));
        }
        catch { Dispose(); throw; }
    }

    internal static int Serve(string[] args)
    {
        string? Value(string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        string Needed(string name) => Value(name) ?? throw new ArgumentException("Missing " + name + ".");

        AudioCpp.Load(Needed("--engine"));
        string family = Needed("--family"), model = Needed("--model");
        float[]? reference = Value("--reference") is { } clip ? Wav.ReadReference(clip, ReferenceSeconds, ReferenceRate) : null;
        using var speaker = Open(family, model, Value("--backend") == "cpu", reference, Value("--transcript"));
        using var input = new BinaryReader(Console.OpenStandardInput());
        using var output = new BinaryWriter(new BufferedStream(Console.OpenStandardOutput(), 1 << 16));
        output.Write(Encoding.ASCII.GetBytes("READY\n"));
        output.Flush();
        while (true)
        {
            int length;
            try { length = input.ReadInt32(); }
            catch (EndOfStreamException) { return 0; }
            if (length < 1 || length > MaxTextBytes) throw new InvalidDataException("The text is too long.");
            string text = Encoding.UTF8.GetString(input.ReadBytes(length));
            try
            {
                float[] samples = speaker.Say(text, out int rate);
                var bytes = new byte[samples.Length * sizeof(float)];
                Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                output.Write(rate);
                output.Write(samples.Length);
                output.Write(bytes);
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
            {
                byte[] message = Encoding.UTF8.GetBytes(error.Message);
                output.Write(0);
                output.Write(message.Length);
                output.Write(message);
            }
            output.Flush();
        }
    }

    private static Speaker Open(string family, string model, bool cpu, float[]? reference, string? transcript)
    {
        if (cpu) return new Speaker(family, model, "cpu", reference, transcript);
        try { return new Speaker(family, model, "vulkan", reference, transcript); }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine("Vulkan setup: " + error.Message + " Trying the processor.");
            return new Speaker(family, model, "cpu", reference, transcript);
        }
    }

    private float[] Say(string text, out int rate)
    {
        IntPtr request = audiocpp_request_create(), result = IntPtr.Zero;
        if (request == IntPtr.Zero) throw new OutOfMemoryException();
        try
        {
            Check(audiocpp_request_set_text(request, Utf8(text), null));
            if (_reference != null) Check(audiocpp_request_set_voice_audio(request, _reference, (UIntPtr)_reference.Length, ReferenceRate, 1));
            if (_transcript != null) Check(audiocpp_request_set_option(request, Utf8("reference_text"), Utf8(_transcript)));
            Check(audiocpp_session_run(_session, request, out result));
            float[] samples = Speech(result, MaxSeconds, out rate) ?? throw new InvalidDataException("The model returned no speech.");
            for (int index = 0; index < samples.Length; index++)
                samples[index] = float.IsNaN(samples[index]) || float.IsInfinity(samples[index]) ? 0 : Math.Max(-1, Math.Min(1, samples[index]));
            return samples;
        }
        finally
        {
            if (result != IntPtr.Zero) audiocpp_result_free(result);
            audiocpp_request_free(request);
        }
    }

    // Two short names, kept for the life of this process.
    private static IntPtr Constant(string value)
    {
        byte[] bytes = Utf8(value);
        IntPtr pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return pointer;
    }

    public void Dispose()
    {
        if (_session != IntPtr.Zero) audiocpp_session_free(_session);
        if (_model != IntPtr.Zero) audiocpp_model_free(_model);
        if (_registry != IntPtr.Zero) audiocpp_registry_free(_registry);
    }
}
