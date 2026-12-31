using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using static AudioCpp;

/// <summary>One CPU session per process, shared by successive partial and final clips.</summary>
internal sealed class Transcriber : IDisposable
{
    private const int Rate = 16000, MaxSeconds = 30;
    private readonly IntPtr _registry, _loaded, _session;
    private readonly string? _language;
    private GCHandle _family, _backend;

    internal static int Run(string[] args)
    {
        AudioCpp.Load(Argument(args, "--engine"));
        string family = Argument(args, "--family"), model = Argument(args, "--model");
        float[] clip = Wav.ReadReference(Argument(args, "--transcribe"), MaxSeconds, Rate);
        using var transcriber = new Transcriber(family, model);
        byte[] bytes = Encoding.UTF8.GetBytes(transcriber.Read(clip));
        using var output = Console.OpenStandardOutput();
        output.Write(bytes, 0, bytes.Length);
        return 0;
    }

    private static string Argument(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : throw new ArgumentException("Missing " + name + ".");
    }

    // Each request replaces the preceding partial. There is no acoustic state shared between utterances.
    internal static int Serve(string[] args)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        AudioCpp.Load(Argument(args, "--engine"));
        using var model = new Transcriber(Argument(args, "--family"), Argument(args, "--model"), Argument(args, "--language"),
            Array.IndexOf(args, "--benchmark-vulkan") >= 0);
        using var input = new BinaryReader(Console.OpenStandardInput());
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        output.Write(Encoding.ASCII.GetBytes("READY\n"));
        output.Flush();
        while (true)
        {
            int count;
            try { count = input.ReadInt32(); }
            catch (EndOfStreamException) { return 0; }
            if (count < 1 || count > Rate * 12) return 2;
            byte[] bytes = input.ReadBytes(count * sizeof(short));
            if (bytes.Length != count * sizeof(short)) return 2;
            var samples = new float[count];
            for (int i = 0; i < count; i++) samples[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
            byte[] text = Encoding.UTF8.GetBytes(model.Read(samples));
            output.Write(text.Length);
            output.Write(text);
            output.Flush();
        }
    }

    private Transcriber(string family, string model, string? language = null, bool benchmarkVulkan = false)
    {
        try
        {
            _family = GCHandle.Alloc(Utf8(family), GCHandleType.Pinned);
            _backend = GCHandle.Alloc(Utf8(benchmarkVulkan ? "vulkan" : "cpu"), GCHandleType.Pinned);
            Check(audiocpp_registry_create(IntPtr.Zero, out _registry));
            var config = new ModelConfig { Family = _family.AddrOfPinnedObject() };
            Check(audiocpp_model_load(_registry, Utf8(model), ref config, IntPtr.Zero, out _loaded));
            if (audiocpp_model_supports(_loaded, Utf8("asr"), Utf8("offline")) == 0) throw new InvalidOperationException("This model can't write down speech.");
            if (!string.IsNullOrEmpty(language) && language != "auto" && TakesOption(_loaded, "language")) _language = language;
            // Keep the live session below normal priority and reserve at least 3/4 of logical CPUs.
            int threadCap = language == null ? 8 : Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));
            var compute = new BackendConfig { Backend = _backend.AddrOfPinnedObject(), Threads = Math.Max(1, Math.Min(threadCap, Environment.ProcessorCount / 2)) };
            Check(audiocpp_session_create(_loaded, Utf8("asr"), Utf8("offline"), ref compute, IntPtr.Zero, out _session));
        }
        catch { Dispose(); throw; }
    }

    private string Read(float[] clip)
    {
        IntPtr request = audiocpp_request_create(), result = IntPtr.Zero;
        if (request == IntPtr.Zero) throw new OutOfMemoryException();
        try
        {
            Check(audiocpp_request_set_audio(request, clip, (UIntPtr)clip.Length, Rate, 1));
            if (_language != null) Check(audiocpp_request_set_option(request, Utf8("language"), Utf8(_language)));
            Check(audiocpp_session_run(_session, request, out result));
            return Words(result);
        }
        finally
        {
            if (result != IntPtr.Zero) audiocpp_result_free(result);
            audiocpp_request_free(request);
        }
    }

    public void Dispose()
    {
        if (_session != IntPtr.Zero) audiocpp_session_free(_session);
        if (_loaded != IntPtr.Zero) audiocpp_model_free(_loaded);
        if (_registry != IntPtr.Zero) audiocpp_registry_free(_registry);
        if (_family.IsAllocated) _family.Free();
        if (_backend.IsAllocated) _backend.Free();
    }
}
