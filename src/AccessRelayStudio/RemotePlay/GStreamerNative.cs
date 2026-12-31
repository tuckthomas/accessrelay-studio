using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AccessRelayStudio.RemotePlay;

// GStreamer's public C ABI. The action-signal overloads below are the fixed x64
// signatures of the corresponding GObject varargs calls (pointer/integer arguments).
internal static partial class GStreamerNative
{
    private const string Gst = "relay:gst", Sdp = "relay:sdp", Web = "relay:webrtc", App = "relay:app", Video = "relay:video", GLib = "relay:glib", Obj = "relay:object";
    private const string D3D11 = "relay:d3d11", D3D12 = "relay:d3d12";
    private const string MissingRuntime = "Install the complete GStreamer MSVC x86_64 runtime and restart Studio to use direct Xbox capture.";
    private static readonly Lazy<string> WindowsBin = new(() =>
        WindowsMediaRuntime.FindBin(Path.Combine(AppContext.BaseDirectory, "RemotePlay", "GStreamer"))
            ?? throw new InvalidOperationException(MissingRuntime));

    internal static string RecordingBin
    {
        get { Initialize(); return WindowsBin.Value; }
    }

    internal static void CheckInstallation()
    {
        if (OperatingSystem.IsWindows()) _ = WindowsBin.Value;
    }
    internal static bool SingleSlotDecoderWorkaround { get; private set; }
    private static (uint Major, uint Minor, uint Micro, uint Nano) _version;
    internal static (uint Major, uint Minor, uint Micro, uint Nano) Version()
    {
        Initialize();
        return _version;
    }
    private static readonly Lazy<bool> Initialized = new(() =>
    {
        if (OperatingSystem.IsWindows())
        {
            string bin = WindowsBin.Value;
            // Scope DLL resolution via the safe loader directory list instead of prepending PATH
            // (which could let GStreamer's OpenSSL/zlib shadow Studio or ONNX Runtime DLLs).
            // Append to PATH only for out-of-process gst-plugin-scanner transitive discovery.
            SetDefaultDllDirectories(0x00001000 /* LOAD_LIBRARY_SEARCH_DEFAULT_DIRS */);
            _ = AddDllDirectory(bin);
            string current = Environment.GetEnvironmentVariable("PATH") ?? "";
            bool present = current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Any(entry => string.Equals(entry.TrimEnd('\\', '/'), bin.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (!present)
                Environment.SetEnvironmentVariable("PATH", current.Length == 0 ? bin : current + Path.PathSeparator + bin);
        }
        RegisterExtraResolver(null);
        if (gst_init_check(0, 0, out var error) == 0) throw Error(error, "GStreamer could not initialize.");
        gst_version(out uint major, out uint minor, out uint micro, out uint nano);
        _version = (major, minor, micro, nano);
        SingleSlotDecoderWorkaround = major == 1 && minor == 26;
        if (major != 1 || minor < 24) throw new NotSupportedException("Direct Xbox capture requires 64-bit GStreamer 1.24 or newer.");
        VerifyAbi();
        return true;
    });

    private static void VerifyAbi()
    {
        nint buffer = gst_buffer_new();
        if (buffer == 0) throw new NotSupportedException("GStreamer buffer ABI probe failed.");
        try
        {
            if (XboxStatsCollector.PresentationTimestamp(buffer) != -1)
                throw new NotSupportedException("GStreamer GstBuffer PTS offset does not match this runtime.");
            const long sentinel = 123_456_789L;
            XboxStatsCollector.StampBuffer(buffer, sentinel);
            if (XboxStatsCollector.PresentationTimestamp(buffer) != sentinel)
                throw new NotSupportedException("GStreamer GstBuffer PTS write/read mismatch.");
        }
        finally { gst_mini_object_unref(buffer); }

        if (gst_sdp_message_new_from_text("v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n", out nint sdp) != 0 || sdp == 0)
            throw new NotSupportedException("GStreamer SDP ABI probe failed.");
        nint desc = gst_webrtc_session_description_new(1, sdp);
        if (desc == 0) throw new NotSupportedException("GStreamer WebRTC session description ABI probe failed.");
        try
        {
            if (!GStreamerPeer.DescriptionText(desc).Contains("v=0", StringComparison.Ordinal))
                throw new NotSupportedException("GStreamer GstWebRTCSessionDescription layout mismatch.");
        }
        finally { gst_webrtc_session_description_free(desc); }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint AddDllDirectory(string newDirectory);
    internal static void Initialize()
    {
        try { _ = Initialized.Value; }
        catch (DllNotFoundException) { throw new InvalidOperationException(MissingRuntime); }
    }

    private static int _resolverInstalled;
    private static readonly object ResolverGate = new();
    private static Func<string, Assembly, DllImportSearchPath?, nint>[] _extraResolvers = [];

    internal static void RegisterExtraResolver(Func<string, Assembly, DllImportSearchPath?, nint>? extra)
    {
        lock (ResolverGate)
        {
            if (extra is not null && !_extraResolvers.Contains(extra))
                _extraResolvers = [.._extraResolvers, extra];
            if (Interlocked.Exchange(ref _resolverInstalled, 1) == 0)
                NativeLibrary.SetDllImportResolver(typeof(GStreamerNative).Assembly, DispatchResolve);
        }
    }

    private static nint DispatchResolve(string library, Assembly assembly, DllImportSearchPath? search)
    {
        nint gst = Resolve(library, assembly, search);
        if (gst != 0) return gst;
        foreach (var extra in Volatile.Read(ref _extraResolvers))
        {
            nint handle = extra(library, assembly, search);
            if (handle != 0) return handle;
        }
        return 0;
    }

    private static nint Resolve(string library, Assembly assembly, DllImportSearchPath? search)
    {
        string? stem = library switch { Gst => "gstreamer-1.0", Web => "gstwebrtc-1.0", Sdp => "gstsdp-1.0",
            App => "gstapp-1.0", Video => "gstvideo-1.0", D3D11 => "gstd3d11-1.0", D3D12 => "gstd3d12-1.0", GLib => "glib-2.0", Obj => "gobject-2.0", _ => null };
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

    [LibraryImport(Gst)] private static partial int gst_init_check(nint argc, nint argv, out nint error);
    [LibraryImport(Gst)] private static partial void gst_version(out uint major, out uint minor, out uint micro, out uint nano);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_parse_launch(string pipeline, out nint error);
    [LibraryImport(Gst)] internal static partial nint gst_element_get_factory(nint element);
    [LibraryImport(Gst)] internal static partial nuint gst_element_get_type();
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_element_factory_find(string name);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gst_util_set_object_arg(nint element, string property, string value);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_element_factory_get_metadata(nint factory, string key);
    [LibraryImport(Gst)] internal static partial nint gst_object_get_name(nint obj);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_bin_get_by_name(nint bin, string name);
    [LibraryImport(Gst)] internal static partial int gst_bin_recalculate_latency(nint bin);
    [LibraryImport(Gst)] internal static partial int gst_element_set_state(nint element, int state);
    [LibraryImport(Gst)] internal static partial ulong gst_element_get_current_running_time(nint element);
    [LibraryImport(Gst)] internal static partial int gst_pad_get_direction(nint pad);
    [LibraryImport(Gst)] internal static partial int gst_pad_link(nint source, nint sink);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_element_get_static_pad(nint element, string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int BufferProbe(nint pad, nint info, nint data);
    [DllImport(Gst, EntryPoint = "gst_pad_add_probe")] internal static extern uint gst_pad_add_ingress_probe(nint pad, uint mask, nint probe, nint data, nint destroy);
    [DllImport(Gst)] internal static extern uint gst_pad_add_probe(nint pad, uint mask, BufferProbe probe, nint data, nint destroy);
    [LibraryImport(Gst)] internal static partial void gst_pad_remove_probe(nint pad, uint id);
    [LibraryImport(Gst)] internal static partial nint gst_pad_probe_info_get_buffer(nint info);
    [LibraryImport(Gst)] internal static partial nint gst_pad_probe_info_get_query(nint info);
    [LibraryImport(Gst)] internal static partial nuint gst_buffer_extract(nint buffer, nuint offset, ref byte dest, nuint size);
    [LibraryImport(Gst)] internal static partial nint gst_pad_get_current_caps(nint pad);
    [LibraryImport(Gst)] internal static partial nint gst_element_get_bus(nint pipeline);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int BusSyncHandler(nint bus, nint message, nint data);
    [DllImport(Gst)] internal static extern void gst_bus_set_sync_handler(nint bus, BusSyncHandler? handler, nint data, nint destroy);
    [LibraryImport(Gst)] internal static partial nint gst_bus_timed_pop_filtered(nint bus, ulong timeout, uint types);
    [LibraryImport(Gst)] internal static partial nint gst_message_get_structure(nint message);
    [LibraryImport(Gst)] internal static partial void gst_object_unref(nint obj);
    [LibraryImport(Gst)] internal static partial nint gst_object_ref(nint obj);
    [LibraryImport(Gst)] internal static partial void gst_mini_object_unref(nint obj);
    [LibraryImport(Gst)] internal static partial int gst_mini_object_is_writable(nint obj);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_structure_from_string(string value, nint end);
    [LibraryImport(Gst)] internal static partial void gst_structure_free(nint structure);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_caps_from_string(string caps);
    [LibraryImport(Gst)] internal static partial nint gst_caps_to_string(nint caps);
    [LibraryImport(Gst)] internal static partial nuint gst_buffer_get_size(nint buffer);
    [LibraryImport(Gst)] internal static partial nint gst_buffer_new();
    [LibraryImport(Gst)] internal static partial void gst_buffer_append_memory(nint buffer, nint memory);
    [LibraryImport(Gst)] internal static partial void gst_element_set_context(nint element, nint context);
    [LibraryImport(Gst)] internal static partial nint gst_sample_get_segment(nint sample);
    [LibraryImport(Gst)] internal static partial ulong gst_segment_to_running_time(nint segment, int format, ulong position);
    [LibraryImport(Gst)] internal static partial nint gst_caps_get_structure(nint caps, uint index);
    [LibraryImport(Gst)] internal static partial nint gst_caps_get_features(nint caps, uint index);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_caps_features_contains(nint features, string name);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_structure_get_int(nint s, string name, out int value);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_structure_get_uint(nint s, string name, out uint value);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_structure_get_int64(nint s, string name, out long value);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_structure_get_uint64(nint s, string name, out ulong value);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_structure_get_double(nint s, string name, out double value);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_structure_get_string(nint s, string name);
    [LibraryImport(Gst)] internal static partial nint gst_structure_get_name(nint s);
    [LibraryImport(Gst)] internal static partial int gst_structure_n_fields(nint s);
    [LibraryImport(Gst)] internal static partial nint gst_structure_nth_field_name(nint s, uint index);
    [LibraryImport(Gst, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gst_structure_get_value(nint s, string name);
    [LibraryImport(Gst)] internal static partial nint gst_structure_get_type();
    [LibraryImport(Gst)] internal static partial nint gst_promise_new();
    [LibraryImport(Gst)] internal static partial int gst_promise_wait(nint promise);
    [LibraryImport(Gst)] internal static partial void gst_promise_interrupt(nint promise);
    [LibraryImport(Gst)] internal static partial nint gst_promise_get_reply(nint promise);
    [LibraryImport(Gst)] internal static partial nint gst_sample_get_buffer(nint sample);
    [LibraryImport(Gst)] internal static partial nint gst_buffer_get_type();
    [LibraryImport(Gst)] internal static partial uint gst_buffer_get_flags(nint buffer);
    [LibraryImport(Gst)] internal static partial nint gst_buffer_peek_memory(nint buffer, uint index);
    [LibraryImport(D3D11)] internal static partial int gst_is_d3d11_memory(nint memory);
    [LibraryImport(D3D11)] internal static partial int gst_d3d11_memory_get_texture_desc(nint memory, out Vision.D3D11ComputeNative.TextureDescription description);
    [LibraryImport(D3D11)] internal static partial uint gst_d3d11_memory_get_subresource_index(nint memory);
    [LibraryImport(D3D11)] internal static partial nint gst_d3d11_device_get_device_handle(nint device);
    [LibraryImport(D3D11)] internal static partial nint gst_d3d11_device_get_device_context_handle(nint device);
    [LibraryImport(D3D11)] internal static partial nint gst_d3d11_device_new_wrapped(nint device);
    [LibraryImport(D3D11)] internal static partial nint gst_d3d11_context_new(nint device);
    [DllImport(D3D11)] internal static extern nint gst_d3d11_allocator_alloc_wrapped(nint allocator, nint device, nint texture, nuint size, nint handle, ReleaseBuffer notify);
    [LibraryImport(D3D11)] internal static partial void gst_d3d11_device_lock(nint device);
    [LibraryImport(D3D11)] internal static partial void gst_d3d11_device_unlock(nint device);
    [LibraryImport(D3D12)] internal static partial int gst_is_d3d12_memory(nint memory);
    [LibraryImport(D3D12)] internal static partial nint gst_d3d12_memory_get_resource_handle(nint memory); // transfer none
    [LibraryImport(D3D12)] internal static partial uint gst_d3d12_memory_get_plane_count(nint memory);
    [LibraryImport(D3D12)] internal static partial int gst_d3d12_memory_get_subresource_index(nint memory, uint plane, out uint index);
    [LibraryImport(D3D12)] internal static partial int gst_d3d12_memory_get_fence(nint memory, out nint fence, out ulong fenceValue); // transfer full
    [LibraryImport(D3D12)] internal static partial int gst_d3d12_memory_sync(nint memory);
    [LibraryImport(Gst)] internal static partial nint gst_buffer_new_allocate(nint allocator, nuint size, nint parameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ReleaseBuffer(nint handle);
    [DllImport(Gst)] internal static extern nint gst_buffer_new_wrapped_full(uint flags, nint data, nuint maxSize,
        nuint offset, nuint size, nint handle, ReleaseBuffer notify);
    [LibraryImport(Gst)] internal static partial nuint gst_buffer_fill(nint buffer, nuint offset, in byte data, nuint size);
    [LibraryImport(App)] internal static partial int gst_app_src_push_buffer(nint source, nint buffer);
    [LibraryImport(App)] internal static partial int gst_app_src_push_sample(nint source, nint sample);
    [LibraryImport(App)] internal static partial int gst_app_src_end_of_stream(nint source);
    [LibraryImport(Gst)] internal static partial nint gst_sample_get_caps(nint sample);
    [LibraryImport(Gst)] internal static partial int gst_buffer_map(nint buffer, out Map map, int flags);
    [LibraryImport(Gst)] internal static partial void gst_buffer_unmap(nint buffer, ref Map map);
    [LibraryImport(Video)] internal static partial nint gst_buffer_get_video_meta(nint buffer);
    [LibraryImport(Video)] internal static partial int gst_is_video_overlay_prepare_window_handle_message(nint message);
    [LibraryImport(Video)] internal static partial void gst_video_overlay_set_window_handle(nint overlay, nuint window);
    [LibraryImport(Video)] internal static partial int gst_video_meta_map(nint meta, uint plane, out Map map, out nint data, out int stride, int flags);
    [LibraryImport(Video)] internal static partial int gst_video_meta_unmap(nint meta, uint plane, ref Map map);
    [LibraryImport(App)] internal static partial nint gst_app_sink_try_pull_sample(nint sink, ulong timeoutNs);
    [LibraryImport(App)] internal static partial int gst_app_sink_is_eos(nint sink);
    [LibraryImport(Sdp)] internal static partial nint gst_sdp_message_as_text(nint message);
    [LibraryImport(Sdp, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_sdp_message_new_from_text(string text, out nint sdp);
    [LibraryImport(Web)] internal static partial nint gst_webrtc_session_description_new(int type, nint sdp);
    [LibraryImport(Web)] internal static partial void gst_webrtc_session_description_free(nint description);
    [LibraryImport(Web, StringMarshalling = StringMarshalling.Utf8)] internal static partial int gst_webrtc_data_channel_send_string_full(nint channel, string message, nint error);
    [LibraryImport(Web)] internal static partial int gst_webrtc_data_channel_send_data_full(nint channel, nint bytes, nint error);
    [LibraryImport(GLib)] internal static partial nint g_bytes_new(in byte data, nuint size);
    [LibraryImport(GLib)] internal static partial nint g_bytes_get_data(nint bytes, out nuint size);
    [LibraryImport(GLib)] internal static partial void g_bytes_unref(nint data);
    [LibraryImport(GLib)] internal static partial void g_free(nint p);
    [LibraryImport(GLib)] internal static partial void g_error_free(nint p);
    [LibraryImport(GLib)] internal static partial nint g_quark_to_string(uint quark);
    [LibraryImport(Obj)] internal static partial nint g_value_get_boxed(nint value);
    // decodebin's autoplug-sort signal uses GValueArray even on recent GLib.
    [LibraryImport(Obj)] internal static partial nint g_value_get_object(nint value);
    [LibraryImport(Obj)] internal static partial nint g_value_array_get_nth(nint values, uint index);
    [LibraryImport(Obj)] internal static partial nint g_value_array_new(uint count);
    [LibraryImport(Obj)] internal static partial nint g_value_array_append(nint values, nint value);
    [LibraryImport(Obj)] internal static partial void g_value_array_free(nint values);
    [LibraryImport(Obj)] internal static partial int g_type_check_value_holds(nint value, nint type);
    [LibraryImport(Obj)] internal static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [DllImport(Obj, EntryPoint = "g_object_get")] internal static extern void Get(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, out int result, nint end);
    [DllImport(Obj, EntryPoint = "g_object_get")] internal static extern void GetPointer(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, out nint result, nint end);
    [DllImport(Obj, EntryPoint = "g_object_get")] internal static extern void GetSize(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, out ulong result, nint end);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void Promise(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint arg, nint promise);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void Transceiver(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int direction, nint caps, out nint result);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void Channel(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string label, nint config, out nint result);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void Candidate(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint index, [MarshalAs(UnmanagedType.LPUTF8Str)] string candidate);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] internal static extern void ResizeSwapChain(nint sink, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint width, uint height);
    [DllImport(Obj, EntryPoint = "g_signal_emit_by_name")] private static extern void SignalAddress(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string address, out int accepted);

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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void NotifyHandler(nint obj, nint pspec, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint AutoplugSortHandler(nint bin, nint pad, nint caps, nint factories, nint data);
    [DllImport(Obj, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectAutoplugSort(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, AutoplugSortHandler callback, nint data, nint destroy, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int SampleHandler(nint sink, nint state);
    [DllImport(Obj, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectSample(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, SampleHandler callback, nint data, nint destroy, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void QueueHandler(nint queue, nint data);
    [DllImport(Obj, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectQueue(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, QueueHandler callback, nint data, nint destroy, int flags);
    [DllImport(Obj, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectElement(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, ElementHandler callback, nint data, nint destroy, int flags);
    [DllImport(Obj, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectNotify(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, NotifyHandler callback, nint data, nint destroy, int flags);
    [DllImport(Obj)] internal static extern nuint g_signal_connect_data(nint obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, MessageHandler callback, nint data, nint destroy, int flags);
    [LibraryImport(Obj)] internal static partial void g_signal_handler_disconnect(nint obj, nuint id);
}
