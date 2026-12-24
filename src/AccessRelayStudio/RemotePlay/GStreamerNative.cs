using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AccessRelayStudio.RemotePlay;

// GStreamer's public C ABI. The action-signal overloads below are the fixed x64
// signatures of the corresponding GObject varargs calls (pointer/integer arguments).
internal static class GStreamerNative
{
    private const string Gst = "relay:gst", Sdp = "relay:sdp", Web = "relay:webrtc", App = "relay:app", Video = "relay:video", GLib = "relay:glib", Obj = "relay:object";
    private const string D3D11 = "relay:d3d11";
    private const string MissingRuntime = "Install the complete GStreamer MSVC x86_64 runtime and restart Studio to use direct Xbox capture.";
    private static readonly Lazy<string> WindowsBin = new(() =>
        WindowsMediaRuntime.FindBin(Path.Combine(AppContext.BaseDirectory, "RemotePlay", "GStreamer"))
            ?? throw new InvalidOperationException(MissingRuntime));

    internal static void CheckInstallation()
    {
        if (OperatingSystem.IsWindows()) _ = WindowsBin.Value;
    }
    internal static bool SingleSlotDecoderWorkaround { get; private set; }
    private static readonly Lazy<bool> Initialized = new(() =>
    {
        if (OperatingSystem.IsWindows())
        {
            // The out-of-process plugin scanner and dynamically loaded codecs also resolve transitive DLLs here.
            Environment.SetEnvironmentVariable("PATH", WindowsBin.Value + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        }
        NativeLibrary.SetDllImportResolver(typeof(GStreamerNative).Assembly, Resolve);
        if (gst_init_check(0, 0, out var error) == 0) throw Error(error, "GStreamer could not initialize.");
        gst_version(out uint major, out uint minor, out _, out _);
        SingleSlotDecoderWorkaround = major == 1 && minor == 26;
        if (major != 1 || minor < 24) throw new NotSupportedException("Direct Xbox capture requires 64-bit GStreamer 1.24 or newer.");
        return true;
    });
    internal static void Initialize()
    {
        try { _ = Initialized.Value; }
        catch (DllNotFoundException) { throw new InvalidOperationException(MissingRuntime); }
    }

    private static nint Resolve(string library, Assembly assembly, DllImportSearchPath? search)
    {
        string? stem = library switch { Gst => "gstreamer-1.0", Web => "gstwebrtc-1.0", Sdp => "gstsdp-1.0",
            App => "gstapp-1.0", Video => "gstvideo-1.0", D3D11 => "gstd3d11-1.0", GLib => "glib-2.0", Obj => "gobject-2.0", _ => null };
        if (stem is null) return 0;
        if (!OperatingSystem.IsWindows()) return NativeLibrary.Load("lib" + stem + ".so.0");
        return NativeLibrary.Load(Path.Combine(WindowsBin.Value, stem + "-0.dll"), assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories);
    }

    internal static Exception Error(nint error, string context)
    {
        if (error != 0) g_error_free(error);
        return new InvalidOperationException(context);
    }
    internal static string Text(nint p) => Marshal.PtrToStringUTF8(p) ?? "";
    [StructLayout(LayoutKind.Sequential)]
    internal struct MiniObject
    {
        private nuint type;
        private int referenceCount, lockState;
        private uint flags;
        private nint copy, dispose, free;
        private uint privateUInt;
        private nint privatePointer;
    }
    // Public GstMessage fields used by GST_MESSAGE_TYPE and GST_MESSAGE_SRC.
    [StructLayout(LayoutKind.Sequential)]
    private struct MessagePrefix
    {
        private MiniObject miniObject;
        public uint Type;
        private ulong timestamp;
        public nint Source;
    }
    private static readonly int TypeOffset = (int)Marshal.OffsetOf<MessagePrefix>(nameof(MessagePrefix.Type));
    private static readonly int SourceOffset = (int)Marshal.OffsetOf<MessagePrefix>(nameof(MessagePrefix.Source));
    internal static uint MessageType(nint message) => (uint)Marshal.ReadInt32(message, TypeOffset);
    // GstQuery starts with the same two fields as GstMessage.
    internal static uint QueryType(nint query) => MessageType(query);
    internal static nint MessageSource(nint message) => Marshal.ReadIntPtr(message, SourceOffset);
    [StructLayout(LayoutKind.Sequential)]
    internal struct Map
    {
        public nint Memory;
        public int Flags;
        public nint Data;
        public nuint Size, MaxSize;
        private nint user0, user1, user2, user3, reserved0, reserved1, reserved2, reserved3;
    }

    [DllImport(Gst)] private static extern int gst_init_check(nint argc, nint argv, out nint error);
    [DllImport(Gst)] private static extern void gst_version(out uint major, out uint minor, out uint micro, out uint nano);
    [DllImport(Gst)] internal static extern nint gst_parse_launch(string pipeline, out nint error);
    [DllImport(Gst)] internal static extern nint gst_element_get_factory(nint element);
    [DllImport(Gst)] internal static extern nuint gst_element_get_type();
    [DllImport(Gst)] internal static extern nint gst_element_factory_find(string name);
    [DllImport(Gst)] internal static extern void gst_util_set_object_arg(nint element, string property, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Gst)] internal static extern nint gst_element_factory_get_metadata(nint factory, string key);
    [DllImport(Gst)] internal static extern nint gst_object_get_name(nint obj);
    [DllImport(Gst)] internal static extern nint gst_bin_get_by_name(nint bin, string name);
    [DllImport(Gst)] internal static extern int gst_bin_recalculate_latency(nint bin);
    [DllImport(Gst)] internal static extern int gst_element_set_state(nint element, int state);
    [DllImport(Gst)] internal static extern ulong gst_element_get_current_running_time(nint element);
    [DllImport(Gst)] internal static extern int gst_pad_get_direction(nint pad);
    [DllImport(Gst)] internal static extern int gst_pad_link(nint source, nint sink);
    [DllImport(Gst)] internal static extern nint gst_element_get_static_pad(nint element, string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int BufferProbe(nint pad, nint info, nint data);
    [DllImport(Gst)] internal static extern uint gst_pad_add_probe(nint pad, uint mask, BufferProbe probe, nint data, nint destroy);
    [DllImport(Gst)] internal static extern void gst_pad_remove_probe(nint pad, uint id);
    [DllImport(Gst)] internal static extern nint gst_pad_probe_info_get_buffer(nint info);
    [DllImport(Gst)] internal static extern nint gst_pad_probe_info_get_query(nint info);
    [DllImport(Gst)] internal static extern nuint gst_buffer_extract(nint buffer, nuint offset, ref byte dest, nuint size);
    [DllImport(Gst)] internal static extern nint gst_pad_get_current_caps(nint pad);
    [DllImport(Gst)] internal static extern nint gst_element_get_bus(nint pipeline);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int BusSyncHandler(nint bus, nint message, nint data);
    [DllImport(Gst)] internal static extern void gst_bus_set_sync_handler(nint bus, BusSyncHandler? handler, nint data, nint destroy);
    [DllImport(Gst)] internal static extern nint gst_bus_timed_pop_filtered(nint bus, ulong timeout, uint types);
    [DllImport(Gst)] internal static extern nint gst_message_get_structure(nint message);
    [DllImport(Gst)] internal static extern void gst_object_unref(nint obj);
    [DllImport(Gst)] internal static extern nint gst_object_ref(nint obj);
    [DllImport(Gst)] internal static extern void gst_mini_object_unref(nint obj);
    [DllImport(Gst)] internal static extern int gst_mini_object_is_writable(nint obj);
    [DllImport(Gst)] internal static extern nint gst_structure_from_string(string value, nint end);
    [DllImport(Gst)] internal static extern void gst_structure_free(nint structure);
    [DllImport(Gst)] internal static extern nint gst_caps_from_string(string caps);
    [DllImport(Gst)] internal static extern nint gst_caps_to_string(nint caps);
    [DllImport(Gst)] internal static extern nuint gst_buffer_get_size(nint buffer);
    [DllImport(Gst)] internal static extern nint gst_buffer_new();
    [DllImport(Gst)] internal static extern void gst_buffer_append_memory(nint buffer, nint memory);
    [DllImport(Gst)] internal static extern void gst_element_set_context(nint element, nint context);
    [DllImport(Gst)] internal static extern nint gst_sample_get_segment(nint sample);
    [DllImport(Gst)] internal static extern ulong gst_segment_to_running_time(nint segment, int format, ulong position);
    [DllImport(Gst)] internal static extern nint gst_caps_get_structure(nint caps, uint index);
    [DllImport(Gst)] internal static extern nint gst_caps_get_features(nint caps, uint index);
    [DllImport(Gst)] internal static extern int gst_caps_features_contains(nint features, string name);
    [DllImport(Gst)] internal static extern int gst_structure_get_int(nint s, string name, out int value);
    [DllImport(Gst)] internal static extern int gst_structure_get_uint(nint s, string name, out uint value);
    [DllImport(Gst)] internal static extern int gst_structure_get_int64(nint s, string name, out long value);
    [DllImport(Gst)] internal static extern int gst_structure_get_uint64(nint s, string name, out ulong value);
    [DllImport(Gst)] internal static extern int gst_structure_get_double(nint s, string name, out double value);
    [DllImport(Gst)] internal static extern nint gst_structure_get_string(nint s, string name);
    [DllImport(Gst)] internal static extern nint gst_structure_get_name(nint s);
    [DllImport(Gst)] internal static extern int gst_structure_n_fields(nint s);
    [DllImport(Gst)] internal static extern nint gst_structure_nth_field_name(nint s, uint index);
    [DllImport(Gst)] internal static extern nint gst_structure_get_value(nint s, string name);
    [DllImport(Gst)] internal static extern nint gst_structure_get_type();
    [DllImport(Gst)] internal static extern nint gst_promise_new();
    [DllImport(Gst)] internal static extern int gst_promise_wait(nint promise);
    [DllImport(Gst)] internal static extern void gst_promise_interrupt(nint promise);
    [DllImport(Gst)] internal static extern nint gst_promise_get_reply(nint promise);
    [DllImport(Gst)] internal static extern nint gst_sample_get_buffer(nint sample);
    [DllImport(Gst)] internal static extern nint gst_buffer_get_type();
    [DllImport(Gst)] internal static extern uint gst_buffer_get_flags(nint buffer);
    [DllImport(Gst)] internal static extern nint gst_buffer_peek_memory(nint buffer, uint index);
    [DllImport(D3D11)] internal static extern int gst_is_d3d11_memory(nint memory);
    [DllImport(D3D11)] internal static extern int gst_d3d11_memory_get_texture_desc(nint memory, out Vision.D3D11ComputeNative.TextureDescription description);
    [DllImport(D3D11)] internal static extern uint gst_d3d11_memory_get_subresource_index(nint memory);
    [DllImport(D3D11)] internal static extern nint gst_d3d11_device_get_device_handle(nint device);
    [DllImport(D3D11)] internal static extern nint gst_d3d11_device_get_device_context_handle(nint device);
    [DllImport(D3D11)] internal static extern nint gst_d3d11_device_new_wrapped(nint device);
    [DllImport(D3D11)] internal static extern nint gst_d3d11_context_new(nint device);
    [DllImport(D3D11)] internal static extern nint gst_d3d11_allocator_alloc_wrapped(nint allocator, nint device, nint texture, nuint size, nint handle, ReleaseBuffer notify);
    [DllImport(D3D11)] internal static extern void gst_d3d11_device_lock(nint device);
    [DllImport(D3D11)] internal static extern void gst_d3d11_device_unlock(nint device);
    [DllImport(Gst)] internal static extern nint gst_buffer_new_allocate(nint allocator, nuint size, nint parameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ReleaseBuffer(nint handle);
    [DllImport(Gst)] internal static extern nint gst_buffer_new_wrapped_full(uint flags, nint data, nuint maxSize,
        nuint offset, nuint size, nint handle, ReleaseBuffer notify);
    [DllImport(Gst)] internal static extern nuint gst_buffer_fill(nint buffer, nuint offset, in byte data, nuint size);
    [DllImport(App)] internal static extern int gst_app_src_push_buffer(nint source, nint buffer);
    [DllImport(App)] internal static extern int gst_app_src_push_sample(nint source, nint sample);
    [DllImport(App)] internal static extern int gst_app_src_end_of_stream(nint source);
    [DllImport(Gst)] internal static extern nint gst_sample_get_caps(nint sample);
    [DllImport(Gst)] internal static extern int gst_buffer_map(nint buffer, out Map map, int flags);
    [DllImport(Gst)] internal static extern void gst_buffer_unmap(nint buffer, ref Map map);
    [DllImport(Video)] internal static extern nint gst_buffer_get_video_meta(nint buffer);
    [DllImport(Video)] internal static extern int gst_is_video_overlay_prepare_window_handle_message(nint message);
    [DllImport(Video)] internal static extern void gst_video_overlay_set_window_handle(nint overlay, nuint window);
    [DllImport(Video)] internal static extern int gst_video_meta_map(nint meta, uint plane, out Map map, out nint data, out int stride, int flags);
    [DllImport(Video)] internal static extern int gst_video_meta_unmap(nint meta, uint plane, ref Map map);
    [DllImport(App)] internal static extern nint gst_app_sink_try_pull_sample(nint sink, ulong timeoutNs);
    [DllImport(App)] internal static extern int gst_app_sink_is_eos(nint sink);
    [DllImport(Sdp)] internal static extern nint gst_sdp_message_as_text(nint message);
    [DllImport(Sdp)] internal static extern int gst_sdp_message_new_from_text([MarshalAs(UnmanagedType.LPUTF8Str)] string text, out nint sdp);
    [DllImport(Web)] internal static extern nint gst_webrtc_session_description_new(int type, nint sdp);
    [DllImport(Web)] internal static extern void gst_webrtc_session_description_free(nint description);
    [DllImport(Web)] internal static extern int gst_webrtc_data_channel_send_string_full(nint channel, [MarshalAs(UnmanagedType.LPUTF8Str)] string message, nint error);
    [DllImport(Web)] internal static extern int gst_webrtc_data_channel_send_data_full(nint channel, nint bytes, nint error);
    [DllImport(GLib)] internal static extern nint g_bytes_new(in byte data, nuint size);
    [DllImport(GLib)] internal static extern nint g_bytes_get_data(nint bytes, out nuint size);
    [DllImport(GLib)] internal static extern void g_bytes_unref(nint data);
    [DllImport(GLib)] internal static extern void g_free(nint p);
    [DllImport(GLib)] internal static extern void g_error_free(nint p);
    [DllImport(GLib)] internal static extern nint g_quark_to_string(uint quark);
    [DllImport(Obj)] internal static extern nint g_value_get_boxed(nint value);
    // decodebin's autoplug-sort signal uses GValueArray even on recent GLib.
    [DllImport(Obj)] internal static extern nint g_value_get_object(nint value);
    [DllImport(Obj)] internal static extern nint g_value_array_get_nth(nint values, uint index);
    [DllImport(Obj)] internal static extern nint g_value_array_new(uint count);
    [DllImport(Obj)] internal static extern nint g_value_array_append(nint values, nint value);
    [DllImport(Obj)] internal static extern void g_value_array_free(nint values);
    [DllImport(Obj)] internal static extern int g_type_check_value_holds(nint value, nint type);
    [DllImport(Obj)] internal static extern int g_type_check_instance_is_a(nint instance, nuint type);
    [DllImport(Obj, EntryPoint = "g_object_get")] internal static extern void Get(nint obj, string name, out int result, nint end);
    [DllImport(Obj, EntryPoint = "g_object_get")] internal static extern void GetPointer(nint obj, string name, out nint result, nint end);
    [DllImport(Obj, EntryPoint = "g_object_get")] internal static extern void GetSize(nint obj, string name, out ulong result, nint end);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void Promise(nint obj, string name, nint arg, nint promise);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void Transceiver(nint obj, string name, int direction, nint caps, out nint result);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void Channel(nint obj, string name, string label, nint config, out nint result);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void Candidate(nint obj, string name, uint index, string candidate);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void ResizeSwapChain(nint sink, string name, uint width, uint height);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] private static extern void SignalAddress(nint obj, string name, string address, out int accepted);

    // Called by local verification peers only, before either description starts
    // candidate gathering. The action has one string parameter and a gboolean result.
    internal static void BindLoopback(nint peer)
    {
        if (peer == 0) throw new InvalidOperationException("Missing local WebRTC peer.");
        // libnice parses the numeric address with getaddrinfo before its first
        // socket. Initialize Winsock without binding a port or sending traffic.
        using var winsock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        GetPointer(peer, "ice-agent", out var agent, 0);
        if (agent == 0) throw new InvalidOperationException("Missing local ICE agent.");
        try
        {
            gst_util_set_object_arg(agent, "ice-tcp", "false");
            SignalAddress(agent, "add-local-ip-address", "127.0.0.1", out int accepted);
            if (accepted == 0) throw new InvalidOperationException("Cannot restrict the test peer to loopback.");
        }
        finally { gst_object_unref(agent); }
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void MessageHandler(nint channel, nint message, nint state);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ElementHandler(nint bin, nint subBin, nint element, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint AutoplugSortHandler(nint bin, nint pad, nint caps, nint factories, nint data);
    [DllImport(Obj, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectAutoplugSort(nint obj, string signal, AutoplugSortHandler callback, nint data, nint destroy, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void QueueHandler(nint queue, nint data);
    [DllImport(Obj, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectQueue(nint obj, string signal, QueueHandler callback, nint data, nint destroy, int flags);
    [DllImport(Obj, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectElement(nint obj, string signal, ElementHandler callback, nint data, nint destroy, int flags);
    [DllImport(Obj)] internal static extern nuint g_signal_connect_data(nint obj, string signal, MessageHandler callback, nint data, nint destroy, int flags);
    [DllImport(Obj)] internal static extern void g_signal_handler_disconnect(nint obj, nuint id);
}
