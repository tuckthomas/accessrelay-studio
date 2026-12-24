using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>The part of audio.cpp's C interface (audiocpp.h, ABI 0.2) that voice conversion uses.</summary>
internal static class AudioCpp
{
    private const string Library = "audiocpp";
    private const int NotAvailable = 7;

    internal static void Load(string directory)
    {
        // Resolve the engine's own runtime libraries from its folder.
        string path = Path.Combine(Path.GetFullPath(directory), "audiocpp.dll");
        if (LoadLibraryEx(path, IntPtr.Zero, 0x8) == IntPtr.Zero) // LOAD_WITH_ALTERED_SEARCH_PATH
            throw new InvalidOperationException("The voice engine could not load. " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        uint version = audiocpp_abi_version();
        if (version >> 16 != 0 || (version >> 8 & 0xff) < 2) throw new InvalidOperationException("The voice engine version is not supported.");
    }

    internal static void Check(int status)
    {
        if (status != 0) throw new InvalidOperationException(Text(audiocpp_last_error()));
    }

    /// <summary>Copies a result's audio, or returns null when it has none.</summary>
    internal static float[]? Audio(IntPtr result, out int rate)
    {
        rate = 0;
        if (result == IntPtr.Zero) return null;
        int status = audiocpp_result_audio(result, out var samples, out var frames, out rate, out int channels);
        if (status == NotAvailable) return null;
        Check(status);
        ulong count = frames.ToUInt64();
        if (count == 0) return null;
        if (samples == IntPtr.Zero || channels != 1 || count > 48000 * 20) throw new InvalidDataException("The voice engine returned an unexpected audio block.");
        var copy = new float[(int)count];
        Marshal.Copy(samples, copy, 0, copy.Length);
        return copy;
    }

    /// <summary>Copies a spoken result as mono, or returns null when it has no audio. Speech can be longer than a live block, and some models return stereo.</summary>
    internal static float[]? Speech(IntPtr result, int maxSeconds, out int rate)
    {
        int status = audiocpp_result_audio(result, out var samples, out var frames, out rate, out int channels);
        if (status == NotAvailable) return null;
        Check(status);
        ulong count = frames.ToUInt64();
        if (count == 0) return null;
        if (samples == IntPtr.Zero || channels is < 1 or > 8 || rate is < 8000 or > 192000 || count > (ulong)rate * (ulong)maxSeconds)
            throw new InvalidDataException("The voice engine returned unexpected speech.");
        var all = new float[checked((int)count * channels)];
        Marshal.Copy(samples, all, 0, all.Length);
        if (channels == 1) return all;
        var mono = new float[(int)count];
        for (int index = 0; index < all.Length; index++) mono[index / channels] += all[index] / channels;
        return mono;
    }

    /// <summary>The words a speech to text model heard, or an empty string for none.</summary>
    internal static string Words(IntPtr result)
    {
        int status = audiocpp_result_text(result, out var text, out _);
        if (status == NotAvailable) return "";
        Check(status);
        return text == IntPtr.Zero ? "" : Text(text).Trim();
    }

    /// <summary>Whether the loaded model declares this option for a request. Some families refuse options that they don't declare.</summary>
    internal static bool TakesOption(IntPtr model, string name)
    {
        ulong count = audiocpp_model_option_count(model, 0).ToUInt64();
        for (ulong index = 0; index < count; index++)
            if (audiocpp_model_option(model, 0, new UIntPtr(index), out var found, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0
                && Text(found) == name) return true;
        return false;
    }

    internal static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + "\0");

    private static string Text(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return "The voice engine failed.";
        int length = 0;
        while (length < 4096 && Marshal.ReadByte(pointer, length) != 0) length++;
        var bytes = new byte[length];
        Marshal.Copy(pointer, bytes, 0, length);
        return Encoding.UTF8.GetString(bytes);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ModelConfig { internal IntPtr Family, Config, Weights, Spec; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct BackendConfig { internal IntPtr Backend; internal int Device, Threads; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern uint audiocpp_abi_version();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr audiocpp_last_error();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_registry_create(IntPtr config, out IntPtr registry);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void audiocpp_registry_free(IntPtr registry);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_model_load(IntPtr registry, byte[] path, ref ModelConfig config, IntPtr options, out IntPtr model);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void audiocpp_model_free(IntPtr model);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr audiocpp_options_create();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_options_set(IntPtr options, byte[] key, byte[] value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void audiocpp_options_free(IntPtr options);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_session_create(IntPtr model, byte[] task, byte[] mode, ref BackendConfig backend, IntPtr options, out IntPtr session);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_session_run(IntPtr session, IntPtr request, out IntPtr result);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void audiocpp_session_free(IntPtr session);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr audiocpp_request_create();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void audiocpp_request_free(IntPtr request);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_request_set_audio(IntPtr request, float[] samples, UIntPtr frames, int rate, int channels);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_request_set_voice_audio(IntPtr request, float[] samples, UIntPtr frames, int rate, int channels);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_request_set_option(IntPtr request, byte[] key, byte[] value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int audiocpp_result_audio(IntPtr result, out IntPtr samples, out UIntPtr frames, out int rate, out int channels);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int audiocpp_result_text(IntPtr result, out IntPtr text, out IntPtr language);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void audiocpp_result_free(IntPtr result);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_stream_start(IntPtr session, IntPtr request);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_stream_push(IntPtr session, float[] samples, UIntPtr frames, int rate, int channels, long start, out IntPtr streamEvent);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_stream_next_event(IntPtr session, out IntPtr streamEvent);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr audiocpp_event_as_result(IntPtr streamEvent);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void audiocpp_event_free(IntPtr streamEvent);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_model_supports(IntPtr model, byte[] task, byte[] mode);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern UIntPtr audiocpp_model_option_count(IntPtr model, int scope);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int audiocpp_model_option(IntPtr model, int scope, UIntPtr index, out IntPtr name, IntPtr valueName, IntPtr description, IntPtr defaultValue, IntPtr minimum, IntPtr maximum, IntPtr required);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int audiocpp_request_set_text(IntPtr request, byte[] text, byte[]? language);
}
