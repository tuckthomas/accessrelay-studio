using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using static AudioCpp;

/// <summary>Writes down the words in one short clip with a downloaded speech to text model, then ends.
/// The words go to standard output as UTF-8. It uses the processor, which is quick enough and leaves the graphics card to the game.</summary>
internal static class Transcriber
{
    private const int Rate = 16000, MaxSeconds = 30;

    internal static int Run(string[] args)
    {
        AudioCpp.Load(Argument(args, "--engine"));
        string family = Argument(args, "--family"), model = Argument(args, "--model");
        float[] clip = Wav.ReadReference(Argument(args, "--transcribe"), MaxSeconds, Rate);
        byte[] bytes = Encoding.UTF8.GetBytes(Read(family, model, clip));
        using var output = Console.OpenStandardOutput();
        output.Write(bytes, 0, bytes.Length);
        return 0;
    }

    private static string Argument(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : throw new ArgumentException("Missing " + name + ".");
    }

    private static string Read(string family, string model, float[] clip)
    {
        IntPtr registry = IntPtr.Zero, loaded = IntPtr.Zero, session = IntPtr.Zero, request = IntPtr.Zero, result = IntPtr.Zero;
        var familyName = GCHandle.Alloc(Utf8(family), GCHandleType.Pinned);
        var backendName = GCHandle.Alloc(Utf8("cpu"), GCHandleType.Pinned);
        try
        {
            Check(audiocpp_registry_create(IntPtr.Zero, out registry));
            var config = new ModelConfig { Family = familyName.AddrOfPinnedObject() };
            Check(audiocpp_model_load(registry, Utf8(model), ref config, IntPtr.Zero, out loaded));
            if (audiocpp_model_supports(loaded, Utf8("asr"), Utf8("offline")) == 0) throw new InvalidOperationException("This model can't write down speech.");
            var compute = new BackendConfig { Backend = backendName.AddrOfPinnedObject(), Threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2)) };
            Check(audiocpp_session_create(loaded, Utf8("asr"), Utf8("offline"), ref compute, IntPtr.Zero, out session));
            request = audiocpp_request_create();
            if (request == IntPtr.Zero) throw new OutOfMemoryException();
            Check(audiocpp_request_set_audio(request, clip, (UIntPtr)clip.Length, Rate, 1));
            Check(audiocpp_session_run(session, request, out result));
            return Words(result);
        }
        finally
        {
            if (result != IntPtr.Zero) audiocpp_result_free(result);
            if (request != IntPtr.Zero) audiocpp_request_free(request);
            if (session != IntPtr.Zero) audiocpp_session_free(session);
            if (loaded != IntPtr.Zero) audiocpp_model_free(loaded);
            if (registry != IntPtr.Zero) audiocpp_registry_free(registry);
            familyName.Free();
            backendName.Free();
        }
    }
}
