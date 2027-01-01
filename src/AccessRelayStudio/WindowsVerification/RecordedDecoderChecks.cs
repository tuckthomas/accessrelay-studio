using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Diagnostics;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

// An isolated decoder comparison. This is not a controller destination or a
// Studio session. The same demuxed H.264 and acquisition clock feed both paths.
internal static partial class XboxAbBenchmark
{
    internal static void RecordedDecode(string game, string probe, string backend, string duration, string mode, string output)
    {
        if (backend is not ("gstreamer" or "rust") || mode is not ("plain" or "ring"))
            throw new ArgumentException("Expected gstreamer or rust and plain or ring.");
        if (File.Exists(output)) throw new IOException("Choose a new result path.");
        using var file = File.OpenRead(Path.Combine(game, "game.mp4"));
        var packets = PacketIndex(game, probe, file.Length);
        bool full = duration == "full";
        if (!full)
        {
            if (!int.TryParse(duration, out int seconds) || seconds is < 3 or > 3600)
                throw new ArgumentException("Expected full or an integer number of seconds.");
            int stop = Array.FindIndex(packets, p => p.CaptureOffset >= seconds * Stopwatch.Frequency);
            if (stop < 0) throw new ArgumentException("Use full for the entire run.");
            Array.Resize(ref packets, stop);
        }
        int warm = Array.FindIndex(packets, p => p.CaptureOffset >= (full ? 30 : 1) * Stopwatch.Frequency);
        if (warm < 1 || warm >= packets.Length - 1) throw new InvalidDataException("Insufficient measured frames.");
        Initialize();
        if (backend == "rust" && RustMediaEngineNative.CheckAbi().QpcFrequency != Stopwatch.Frequency)
            throw new InvalidDataException("Decoder clock mismatch.");
        // Compile the shaders and prime the selected decoder with an isolated
        // first IDR. The measured instance starts over at the original first PTS.
        using (var prime = new RecordedPass([packets[0]], backend == "rust"))
            prime.Prime(file);
        var reference = Environment.GetEnvironmentVariable("ACCESSRELAY_VERIFY_NV12");
        using var run = new RecordedPass(packets, backend == "rust",
            string.IsNullOrEmpty(reference) ? null : new PixelOracle(reference, packets.Length));
        run.Play(file, warm, mode == "ring", output, full);
    }

    private sealed class RecordedPass(Packet[] packets, bool rust, PixelOracle? oracle = null) : IDisposable
    {
        private readonly Dictionary<long, int> _index = packets.Select((p, i) => (p, i)).ToDictionary(v => v.p.SourcePts / 100, v => v.i);
        private readonly Stamp[] _samples = new Stamp[packets.Length];
        private readonly byte[] _thumbnail = new byte[416 * 180 * 4];
        private ICapturedFrameSurface? _surface;
        private nint _pipe, _src, _sink, _decoder;
        private Task? _reader;
        private volatile bool _stop;
        private int _unmatched, _duplicates, _delivered;
        private long _epoch;
        private struct Stamp
        {
            internal long Submitted, Decoded, Completed;
            internal int Order;
            internal uint Tier;
            internal string? Fingerprint;
            internal ErrorSample? Error;
        }

        internal void Prime(FileStream file)
        {
            var packet = packets[0];
            var bytes = new byte[packet.Bytes];
            ReadAccessUnit(file, packet, bytes);
            Start();
            _samples[0].Submitted = Stopwatch.GetTimestamp();
            if (rust) DecodeRust(packet, bytes);
            else PushGst(packet, bytes);
            Drain();
            if (_delivered != 1) throw new InvalidDataException("Failed to prime the selected decoder.");
        }

        internal void Play(FileStream file, int warm, bool recording, string output, bool full)
        {
            using var process = Process.GetCurrentProcess();
            using var pacer = new HighResPacer();
            using CompressedShotRing? ring = recording ? new() : null;
            var reusable = new byte[packets.Max(p => p.Bytes)];
            Start();
            _epoch = Stopwatch.GetTimestamp();
            var counters = default(Counters);
            for (int i = 0; i < packets.Length; i++)
            {
                var p = packets[i];
                byte[] bytes = recording ? new byte[p.Bytes] : reusable;
                ReadAccessUnit(file, p, bytes.AsSpan(0, p.Bytes));
                long due = _epoch + p.CaptureOffset;
                while (Stopwatch.GetTimestamp() < due)
                {
                    if (_reader is { IsCompleted: true }) CheckReader();
                    pacer.WaitUntil(due);
                }
                if (i == warm) counters = Counters.Read(process);
                long now = Stopwatch.GetTimestamp();
                ring?.Add(new CompressedShotRing.Picture(p.SourcePts, now, p.Key ? RecordingCaps : null, bytes));
                Volatile.Write(ref _samples[i].Submitted, Stopwatch.GetTimestamp());
                if (rust) DecodeRust(p, bytes);
                else PushGst(p, bytes);
            }

            Drain();
            var end = Counters.Read(process);
            ring?.SourceEnded("End of recorded input.");
            if (_delivered == 0) throw new InvalidDataException("No matched output frames.");
            Save(output, warm, full, recording, pacer.IsHighRes, counters, end);
        }

        private void Drain()
        {
            if (rust)
            {
                for (int i = 0; i < 32; i++)
                {
                    if (!DecodeRust(default, null)) break;
                    if (i == 31) throw new InvalidDataException("Decoder drain did not finish.");
                }
            }
            else
            {
                if (gst_app_src_end_of_stream(_src) != 0) throw new IOException("GStreamer drain failed.");
                _reader!.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
        }

        private void Start()
        {
            if (rust)
            {
                RustMediaEngineNative.ThrowIfFailed(
                    RustMediaEngineNative.ar_media_decoder_create_ex(0, Width, Height, 0, 0, out _decoder),
                    "ar_media_decoder_create_ex");
                return;
            }
            _pipe = XboxColorConversionBenchmark.Parse(
                "appsrc name=source format=time is-live=true max-buffers=8 max-bytes=0 leaky-type=downstream " +
                "caps=\"" + RecordingCaps + "\" ! h264parse ! video/x-h264,alignment=au ! " +
                "d3d12h264dec discard-corrupted-frames=true ! video/x-raw(memory:D3D12Memory),format=NV12 ! " +
                "appsink name=frames max-buffers=1 drop=true sync=false async=false");
            _src = gst_bin_get_by_name(_pipe, "source");
            _sink = gst_bin_get_by_name(_pipe, "frames");
            if (_src == 0 || _sink == 0 || gst_element_set_state(_pipe, 4) == 0)
                throw new IOException("Recorded decoder pipeline failed to start.");
            _reader = Task.Factory.StartNew(ReadGst, TaskCreationOptions.LongRunning);
        }

        private void CheckReader()
        {
            _reader!.GetAwaiter().GetResult();
            throw new IOException("GStreamer ended before the last packet.");
        }

        private void PushGst(Packet p, byte[] bytes)
        {
            if (_reader!.IsCompleted) CheckReader();
            nint buffer = gst_buffer_new_allocate(0, (nuint)p.Bytes, 0);
            if (buffer == 0) throw new IOException("Cannot allocate a packet.");
            if (gst_buffer_fill(buffer, 0, in bytes[0], (nuint)p.Bytes) != (nuint)p.Bytes)
            {
                gst_mini_object_unref(buffer);
                throw new IOException("Short packet copy.");
            }
            XboxStatsCollector.StampBuffer(buffer, p.SourcePts);
            // push_buffer consumes the reference on success or failure.
            if (gst_app_src_push_buffer(_src, buffer) != 0) throw new IOException("Decoder rejected input.");
        }

        private void ReadGst()
        {
            while (!_stop)
            {
                nint sample = gst_app_sink_try_pull_sample(_sink, 100_000_000);
                if (sample == 0)
                {
                    if (gst_app_sink_is_eos(_sink) != 0) return;
                    continue;
                }
                try
                {
                    long decoded = Stopwatch.GetTimestamp();
                    nint buffer = gst_sample_get_buffer(sample);
                    _ = D3D12ClassifiedSurface.Scan(ref _surface, buffer, Width, Height, Rules);
                    Observe(XboxStatsCollector.PresentationTimestamp(buffer), decoded, 0);
                }
                finally { gst_mini_object_unref(sample); }
            }
        }

        private unsafe bool DecodeRust(Packet p, byte[]? data)
        {
            var frame = new RustMediaEngineNative.VideoFrame { StructSize = (uint)Marshal.SizeOf<RustMediaEngineNative.VideoFrame>() };
            int rc;
            fixed (byte* bytes = data)
                rc = RustMediaEngineNative.ar_media_decoder_submit(_decoder, (nint)bytes, (nuint)p.Bytes, p.SourcePts,
                    p.Key ? (byte)1 : (byte)0, 0, ref frame);
            if (rc == RustMediaEngineNative.ErrNotReady) return false;
            RustMediaEngineNative.ThrowIfFailed(rc, "recorded decoder submit");
            try
            {
                long decoded = Stopwatch.GetTimestamp();
                if (frame.Width != Width || frame.Height != Height) throw new InvalidDataException("Recorded dimensions changed.");
                _ = D3D12ClassifiedSurface.ScanResource(ref _surface, frame.D3D12Resource, frame.D3D12Fence,
                    frame.FenceValue, Width, Height, Rules);
                Observe(frame.PtsNs, decoded, frame.DecodeTier);
                return true;
            }
            finally
            {
                if (frame.D3D12Resource != 0) Marshal.Release(frame.D3D12Resource);
                if (frame.D3D12Fence != 0) Marshal.Release(frame.D3D12Fence);
            }
        }

        private void Observe(long pts, long decoded, uint tier)
        {
            if (pts < 0 || !_index.TryGetValue(pts / 100, out int i)) { _unmatched++; return; }
            ref var sample = ref _samples[i];
            long before = Volatile.Read(ref sample.Submitted);
            if (before == 0 || decoded < before) { _unmatched++; return; }
            if (sample.Decoded != 0) { _duplicates++; return; }
            var d12 = (D3D12ClassifiedSurface)_surface!;
            Span<VisionBandResult> metrics = stackalloc VisionBandResult[2];
            _ = d12.TryMeasureBands(BenchBands, BenchPositions, new(.4f, 0, 255, 255, 255, 1, true), null, null, metrics);
            if ((i & 1) == 0)
            {
                d12.CopyThumbnail(new(.125, .25, .65, .5), 416, 180, _thumbnail);
                sample.Error = oracle?.Check(i, _thumbnail);
                if (i % 60 == 0) sample.Fingerprint = Convert.ToHexString(SHA256.HashData(_thumbnail));
            }
            sample.Order = ++_delivered;
            sample.Tier = tier;
            sample.Decoded = decoded;
            sample.Completed = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            _stop = true;
            if (_pipe != 0) gst_element_set_state(_pipe, 1);
            try { _reader?.GetAwaiter().GetResult(); }
            finally
            {
                (_surface as IDisposable)?.Dispose();
                foreach (var item in new[] { _src, _sink, _pipe }) if (item != 0) gst_object_unref(item);
                if (_decoder != 0) _ = RustMediaEngineNative.ar_media_decoder_destroy(_decoder);
            }
        }

        private readonly record struct Counters(long Tick, double CpuSeconds, SystemPerformanceMonitor.CpuTimes? SystemCpu,
            long Allocated, double PauseMs, int Gen0, int Gen1, int Gen2, long PrivateBytes, long WorkingSet)
        {
            internal static Counters Read(Process process)
            {
                process.Refresh();
                return new(Stopwatch.GetTimestamp(), process.TotalProcessorTime.TotalSeconds,
                    SystemPerformanceMonitor.ReadCpuTimes(), GC.GetTotalAllocatedBytes(true),
                    GC.GetTotalPauseDuration().TotalMilliseconds, GC.CollectionCount(0), GC.CollectionCount(1),
                    GC.CollectionCount(2), process.PrivateMemorySize64, process.WorkingSet64);
            }
        }

        private void Save(string path, int warm, bool full, bool ring, bool highRes, Counters start, Counters end)
        {
            using var process = Process.GetCurrentProcess();
            double seconds = Stopwatch.GetElapsedTime(start.Tick, end.Tick).TotalSeconds;
            int delivered = _samples.Skip(warm).Count(s => s.Decoded != 0);
            if (delivered == 0 || seconds <= 0) throw new InvalidDataException("Empty measurement after warmup.");
            double? system = start.SystemCpu is { } before && end.SystemCpu is { } after
                ? SystemPerformanceMonitor.BusyPercent(before, after) : null;
            var summary = new
            {
                backend = rust ? "rust" : "gstreamer", full, ring, highRes,
                pid = Environment.ProcessId, process_start_filetime = process.StartTime.ToFileTimeUtc(),
                frequency = Stopwatch.Frequency, processors = Environment.ProcessorCount,
                startTicks = start.Tick, endTicks = end.Tick, seconds,
                warmupFrames = warm, warmupMissing = warm - (_delivered - delivered), totalDelivered = _delivered,
                primed = true, pixelProbe = oracle != null,
                inputFrames = _samples.Length, delivered, unmatched = _unmatched,
                duplicates = _duplicates, missing = _samples.Length - warm - delivered,
                cpu_pct = 100 * (end.CpuSeconds - start.CpuSeconds) / seconds / Environment.ProcessorCount,
                system_cpu_pct = system, allocated_mib_sec = (end.Allocated - start.Allocated) / seconds / 1048576,
                process_bytes_per_frame = (double)(end.Allocated - start.Allocated) / delivered,
                process_pause_ms = end.PauseMs - start.PauseMs, gen0 = end.Gen0 - start.Gen0,
                gen1 = end.Gen1 - start.Gen1, gen2 = end.Gen2 - start.Gen2,
                privateStart = start.PrivateBytes, privateEnd = end.PrivateBytes,
                workingSetStart = start.WorkingSet, workingSetEnd = end.WorkingSet
            };
            using var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            output.WriteLine(JsonSerializer.Serialize(summary));
            for (int i = 0; i < _samples.Length; i++)
            {
                var entry = _samples[i];
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    sequence = i, target = _epoch + packets[i].CaptureOffset, pts = packets[i].SourcePts,
                    submitted = entry.Submitted, decoded = entry.Decoded, completed = entry.Completed,
                    order = entry.Order, tier = entry.Tier, thumbnail = entry.Fingerprint, pixels = entry.Error
                }));
            }
            Console.WriteLine(JsonSerializer.Serialize(summary));
        }
    }
}
