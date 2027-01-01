using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AccessRelayStudio.Core;

// Installed game extensions are trusted code. Contract 38 identifies the native
// entry points explicitly. The original bytes are checked before mapping the image.
internal sealed unsafe class NativeVisionRuntime : System.Runtime.ConstrainedExecution.CriticalFinalizerObject, IGamePluginFactory
{
    internal const string Entry = "AccessRelayNativeV2";
    internal const int RequiredContract = 38;
    [StructLayout(LayoutKind.Sequential)]
    internal struct Frame
    {
        internal int Width, Height, Stride;
        internal byte* Pixels;
        internal nuint Length;
        internal uint* Mask;
        internal nuint Words;
        internal byte* Tiles;
        internal nuint TileCount;
        internal delegate* unmanaged[Cdecl]<int, int> Ensure;
        internal delegate* unmanaged[Cdecl]<int, int, int, int, void> Queue;
        internal delegate* unmanaged[Cdecl]<double*, int, float*, int, float*, int, int*, int> Measure;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Reply { internal nint Session; internal byte* Data; internal nuint Length; }

    private readonly nint _module;
    private readonly string _manifestHash;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte*, nuint, Frame*, Reply*, int> _call;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, void> _free;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _close;

    internal NativeVisionRuntime(GamePackDefinition pack)
    {
        _manifestHash = pack.ManifestSha256;
        var runtime = pack.Manifest.Runtime!;
        var asset = pack.Manifest.Assets.Single(a => a.Kind == GamePackAssetKind.Runtime && a.Path == runtime.Assembly);
        using var checkedCopy = CheckedImage(pack, asset);
        string image = checkedCopy.Name;
        var module = NativeLibrary.Load(image, typeof(NativeVisionRuntime).Assembly, DllImportSearchPath.System32);
        try
        {
            _call = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, nuint, Frame*, Reply*, int>)NativeLibrary.GetExport(module, "ar_vision_call_v2");
            _free = (delegate* unmanaged[Cdecl]<byte*, nuint, void>)NativeLibrary.GetExport(module, "ar_vision_free_v2");
            _close = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(module, "ar_vision_close_v2");
            _module = module;
        }
        catch { NativeLibrary.Free(module); throw; }
    }

    internal static FileStream CheckedImage(GamePackDefinition pack, GamePackAsset asset)
    {
        string path = Path.GetFullPath(pack.ResourcePath(asset));
        GamePackDefinition.RejectLinks(pack.DirectoryPath, path);
        using var file = File.OpenRead(path);
        if (file.Length != asset.Bytes || !Convert.ToHexStringLower(SHA256.HashData(file)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Native implementation changed after installation.");
        // Windows locks an image until the last session exits. Keep activation,
        // package refresh and removal independent of that lifetime. Never execute
        // a cached image until its hash has been rechecked under a read lock.
        var cache = Directory.CreateDirectory(StudioDataPaths.ExperimentalRoot is { } root
            ? Path.Combine(root, "NativeVision")
            : Path.Combine(Path.GetTempPath(), "AccessRelayStudio", "NativeVision")).FullName;
        var image = Path.Combine(cache, asset.Sha256.ToLowerInvariant() + ".dll");
        if (!File.Exists(image))
        {
            var temporary = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                file.Position = 0;
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.CopyTo(output);
                try { File.Move(temporary, image); }
                catch (IOException) when (File.Exists(image)) { }
            }
            finally { File.Delete(temporary); }
        }
        GamePackDefinition.RejectLinks(cache, image);
        var checkedCopy = File.OpenRead(image);
        try
        {
            if (checkedCopy.Length != asset.Bytes || !Convert.ToHexStringLower(SHA256.HashData(checkedCopy)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Native implementation cache failed its integrity check.");
            return checkedCopy;
        }
        catch { checkedCopy.Dispose(); throw; }
    }

    // Every session holds the runtime alive through its final close call.
    ~NativeVisionRuntime() { if (_module != 0) NativeLibrary.Free(_module); }

    public IVisionGamePlugin Create(GamePluginContext context)
    {
        using var factory = new Session(this, 0);
        var plugin = factory.Open("$open", new {
            context.PackageDirectory, context.ProfileDirectory, context.DataDirectory, context.AppDirectory,
            defaultProfileDirectory = StudioDataPaths.ExperimentalRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio"),
            ticksPerSecond = Stopwatch.Frequency
        });
        try { return new NativeVisionPlugin(plugin); }
        catch { plugin.Dispose(); throw; }
    }

    internal static readonly JsonSerializerOptions Json = CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        // These fields are intentionally excluded from persisted diagnostic rows.
        // A live extension needs both within the borrowed observation.
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(VisionSignalContext))
                Restore(info, "pose", o => ((VisionSignalContext)o).Pose);
            if (info.Type == typeof(VisionTriggerSample))
                Restore(info, "movementHistory", o => ((VisionTriggerSample)o).MovementHistory);
        });
        return new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            TypeInfoResolver = resolver
        };
        static void Restore(JsonTypeInfo info, string name, Func<object,object?> get)
        {
            var field = info.Properties.Single(f => f.Name == name);
            field.Get = get;
            field.ShouldSerialize = (_, value) => value is not null;
        }
    }

    internal sealed class Session : IDisposable
    {
        private readonly NativeVisionRuntime _runtime;
        internal string ManifestHash => _runtime._manifestHash;
        private readonly object _gate = new();
        private readonly ArrayBufferWriter<byte> _buffer = new(1024);
        private readonly Utf8JsonWriter _writer;
        private nint _handle;
        private bool _disposed;
        [ThreadStatic] private static Session? _borrower;
        private IVisionClassifiedFrame? _frame;
        private Exception? _readError;
        internal Session(NativeVisionRuntime runtime, nint handle)
        {
            _runtime = runtime;
            _handle = handle;
            _writer = new(_buffer);
        }
        ~Session() => Close();
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                Close();
                _writer.Dispose();
            }
            GC.SuppressFinalize(this);
        }
        private void Close()
        {
            if (_handle != 0) _runtime._close(_handle);
            _handle = 0;
            GC.KeepAlive(_runtime);
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Ensure(int tile)
        {
            var owner = _borrower;
            if (owner?._frame is not IVisionTileFrame frame || owner._readError != null) return 0;
            try { frame.EnsureTile(tile); return 1; }
            catch (Exception e) { owner._readError = e; return 0; }
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Queue(int left, int top, int right, int bottom)
        {
            var owner = _borrower;
            if (owner?._frame == null || owner._readError != null) return;
            try { owner._frame.QueueRegion(left, top, right, bottom); }
            catch (Exception e) { owner._readError = e; }
        }

        // A single reverse call dispatches up to 4096 candidates. These two
        // homogeneous record structs contain only doubles and ints respectively.
        // Optional rules use fixed offsets so no CLR nullable layout crosses the ABI.
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Measure(double* curves, int count, float* samples, int rows, float* p, int flags, int* scores)
        {
            var owner = _borrower;
            if (owner?._frame is not IVisionBandFrame gpu || owner._readError != null ||
                count is < 1 or > 4096 || rows is < 0 or > 32 || (rows > 0 && samples == null) ||
                curves == null || p == null || scores == null || (flags & ~15) != 0) return 0;
            try
            {
                var bands = new ReadOnlySpan<VisionBand>(curves, count);
                var results = new Span<VisionBandResult>(scores, count);
                VisionBandFill? fill = (flags & 4) == 0 ? null :
                    new(p[28],p[29],p[30],p[31],p[32],p[33],(int)p[34],p[35],p[36]);
                if ((flags & 8) != 0)
                    return gpu.TryMeasureBandEdges(bands, p[37], p[38], p[39], p[40], fill, results) ? 1 : 0;
                VisionBandBorder? border = (flags & 1) == 0 ? null :
                    new(p[7],p[8],p[9],p[10],p[11],p[12],(int)p[13],(int)p[14],p[15],p[16],p[17]);
                VisionBandContrast? contrast = (flags & 2) == 0 ? null :
                    new(p[18],p[19],p[20],p[21],p[22],p[23],p[24],p[25],p[26],p[27]);
                var filter = new VisionBandFilter(p[0],p[1],p[2],p[3],p[4],(int)p[5],p[6] != 0, border);
                return gpu.TryMeasureBands(bands, new ReadOnlySpan<float>(samples, rows),
                    filter, contrast, fill, results) ? 1 : 0;
            }
            catch (Exception e) { owner._readError = e; return 0; }
        }

        internal T OpenNative<T>(object settings, Func<nint, nint, byte[], T> open)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_handle == 0 || !NativeLibrary.TryGetExport(_runtime._module, "ar_vision_provider_v3", out var provider))
                    throw new InvalidDataException("This add-on cannot run on the Experimental vision engine. Install the matching native package.");
                byte[] configuration = JsonSerializer.SerializeToUtf8Bytes(settings, Json);
                try { return open(provider, _handle, configuration); }
                finally { GC.KeepAlive(_runtime); }
            }
        }

        internal Session Open(string op, object parameters) => Invoke<Session>(op, parameters, open:true);
        internal JsonElement Call(string op, object? parameters = null) => Invoke<JsonElement>(op, parameters);
        internal static int CheckedReplyLength(nuint length, bool hasData, bool opened, nint session)
        {
            if (length > 64 * 1024 * 1024 || (length > 0 && !hasData))
                throw new InvalidDataException("Invalid native reply length.");
            if (opened && session == 0) throw new InvalidDataException("Missing native session.");
            return (int)length;
        }
        internal T Invoke<T>(string op, object? parameters = null, ReadOnlySpan<byte> pixels = default,
            int width = 0, int height = 0, int stride = 0, IVisionClassifiedFrame? classified = null, bool open = false)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                bool hasImage = classified is not null || !pixels.IsEmpty;
                if (hasImage && (width is <= 0 or > 16384 || height is <= 0 or > 16384 ||
                    stride < width * 4 || (classified is null && pixels.Length < checked(stride * height))))
                    throw new InvalidDataException("Invalid plugin frame.");
                long started = BenchmarkTrace.Enabled && (hasImage || NativeCallWindow.Measuring) ? Stopwatch.GetTimestamp() : 0;
                long allocated = started == 0 ? 0 : GC.GetAllocatedBytesForCurrentThread();
                _buffer.ResetWrittenCount();
                _writer.Reset(_buffer);
                if (parameters is null) { _writer.WriteStartObject(); _writer.WriteEndObject(); }
                else JsonSerializer.Serialize(_writer, parameters, Json);
                _writer.Flush();
                Span<byte> name = stackalloc byte[96];
                name[Encoding.UTF8.GetBytes(op, name[..^1])] = 0;
                ReadOnlySpan<uint> mask = classified is null ? default : classified.Mask;
                if (classified is not null && mask.Length != ((width + 7) / 8) * height)
                    throw new InvalidDataException("Invalid plugin mask.");
                var tileFrame = classified as IVisionTileFrame;
                if (classified != null && tileFrame == null)
                    throw new InvalidDataException("Classified capture did not provide a shared pixel buffer.");
                ReadOnlySpan<byte> storage = tileFrame is null ? pixels : tileFrame.PixelStorage;
                ReadOnlySpan<byte> tiles = tileFrame is null ? default : tileFrame.TileStates;
                if (tileFrame != null && (storage.Length < checked(stride * height) ||
                    (!tiles.IsEmpty && tiles.Length != ((width + 63) / 64) * ((height + 63) / 64))))
                    throw new InvalidDataException("Invalid shared frame storage.");
                Reply result = default;
                var previous = _borrower;
                try
                {
                    _borrower = this;
                    _frame = classified;
                    _readError = null;
                    int status;
                    fixed (byte* input = _buffer.WrittenSpan, operation = name, bytes = storage, states = tiles)
                    fixed (uint* words = mask)
                    {
                        Frame image = new() { Width = width, Height = height, Stride = stride, Pixels = bytes,
                            Length = storage.IsEmpty ? 0 : (nuint)checked(stride * height),
                            Mask = words, Words = (nuint)mask.Length };
                        if (tileFrame != null)
                        {
                            image.Tiles = states;
                            image.TileCount = (nuint)tiles.Length;
                            if (!tiles.IsEmpty) { image.Ensure = &Ensure; image.Queue = &Queue; }
                            if (classified is IVisionBandFrame) image.Measure = &Measure;
                        }
                        status = _runtime._call(_handle, operation, input, (nuint)_buffer.WrittenCount, hasImage ? &image : null, &result);
                    }
                    if (_readError is { } error) throw new InvalidDataException("Native frame read failed.", error);
                    int length = CheckedReplyLength(result.Length, result.Data != null, open && status == 0, result.Session);
                    var payload = new ReadOnlySpan<byte>(result.Data, length);
                    if (status != 0) throw new InvalidOperationException(payload.IsEmpty
                        ? "Native plugin rejected the request." : Encoding.UTF8.GetString(payload));
                    if (open)
                    {
                        var child = new Session(_runtime, result.Session);
                        result.Session = 0;
                        return (T)(object)child;
                    }
                    return JsonSerializer.Deserialize<T>(payload, Json)!;
                }
                finally
                {
                    _borrower = previous;
                    _frame = null;
                    _readError = null;
                    if (result.Data != null) _runtime._free(result.Data, result.Length);
                    if (result.Session != 0) _runtime._close(result.Session);
                    if (started != 0)
                    {
                        // No user data, images or JSON fields cross into the trace. Aggregate before I/O.
                        NativeCallWindow.Add(op, started, _buffer.WrittenCount, (long)result.Length,
                            GC.GetAllocatedBytesForCurrentThread() - allocated);
                    }
                    GC.KeepAlive(this);
                }
            }
        }
    }
}
