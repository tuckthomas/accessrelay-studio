using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;

// Paired with vision/model/ocr/checks.rs. No desktop capture. Rasterize once so the
// managed and native recognizers see identical antialiasing, colors and edges.
internal static class RecordedOcrChecks
{
    private const int Width = 475, Height = 345, TargetWidth = 480, TargetHeight = 352;
    private const int Warmups = 2, Passes = 10, ResizePasses = 40;
    private sealed record Sample(byte[] Pixels, string[] Labels);

    internal static void Write(string captureModelsDirectory, string outputFile)
    {
        var root = Path.GetFullPath(captureModelsDirectory);
        byte[] Digest(string name)
        {
            using var file = File.OpenRead(Path.Combine(root, name));
            if (file.Length is <= 0 or > 128 * 1024 * 1024) throw new InvalidDataException("Unexpected OCR model size.");
            return SHA256.HashData(file);
        }
        var detector = Digest("text-det.onnx");
        var recognizer = Digest("text-rec.onnx");
        var set = new VisionCaptureModelSet("ocr-check", "", Convert.ToHexStringLower(detector), Convert.ToHexStringLower(recognizer));
        using var models = new VisionAnalysisModels(set, VisionExecutionProvider.Cpu, root, loadPose: false);
        Sample[] samples =
        [
            Render(26, 700, 0x102034, 0xFFFFFF, "READY", "SETTINGS", "FINISH"),
            Render(25, 400, 0xFAFAF8, 0x101820, "Ready", "Quick Start", "Pause"),
            Render(23, 600, 0x202126, 0xFFE280, "LEVEL 12", "SCORE 100", "NEXT"),
            Render(21, 400, 0x23364B, 0xBCD8F2, "Continue", "Options", "Restart"),
            Render(26, 700, 0x102034, 0xFFFFFF)
        ];
        VisionTextRegion[] Read(Sample sample) => models.ReadText(sample.Pixels, Width, Height, Width * 4);
        var tensor = new float[3 * TargetWidth * TargetHeight];
        void Resize(Sample sample) => VisionAnalysisModels.Resize(sample.Pixels, Width, Height, Width * 4,
            new(0, 0, 1, 1), TargetWidth, TargetHeight, tensor, TargetWidth, TargetHeight, 1 / 127.5f, -1);

        using var stream = new FileStream(Path.GetFullPath(outputFile), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        writer.Write("AROCR001"u8);
        writer.Write(detector);
        writer.Write(recognizer);
        writer.Write(Math.Clamp(Environment.ProcessorCount, 1, 4));
        writer.Write(Width); writer.Write(Height); writer.Write(TargetWidth); writer.Write(TargetHeight);
        writer.Write(samples.Length);
        int hits = 0, recognized = 0, labels = 0, exact = 0;
        foreach (var sample in samples)
        {
            var lines = Read(sample);
            int matches = sample.Labels.Intersect(lines.Select(line => line.Text), StringComparer.Ordinal).Count();
            hits += matches;
            labels += sample.Labels.Length;
            recognized += lines.Length;
            if (matches == sample.Labels.Length && matches == lines.Length) exact++;
            if (sample.Labels.Length == 0 && lines.Length != 0) throw new InvalidDataException("False OCR result on blank input.");
            writer.Write(sample.Pixels);
            writer.Write(sample.Labels.Length);
            foreach (var label in sample.Labels) WriteText(label);
            writer.Write(lines.Length);
            foreach (var line in lines)
            {
                WriteText(line.Text);
                writer.Write(line.Confidence);
                writer.Write(line.Bounds.Left); writer.Write(line.Bounds.Top);
                writer.Write(line.Bounds.Width); writer.Write(line.Bounds.Height);
            }

            // Read the buffers left by the real inference pass. Keep the baseline
            // unmodified and reflection, corpus I/O and verification out of timings.
            var input = Buffer("_detector");
            Resize(sample);
            if (!tensor.AsSpan().SequenceEqual(input)) throw new InvalidDataException("OCR detector preprocessing changed.");
            writer.Write(MemoryMarshal.AsBytes(input.AsSpan()));
            var visited = Field<bool[]>(models, "_visited");
            writer.Write(visited.Length);
            writer.Write(MemoryMarshal.AsBytes(visited.AsSpan()));
            // The recognizer runner reuses one buffer for all candidate boxes.
            // On a blank frame it can still contain the preceding frame's data.
            if (lines.Length > 0)
            {
                var last = Buffer("_recognizer");
                if (last.Length != 320 * 48 * 3) throw new InvalidDataException("Unexpected OCR recognition tensor.");
                writer.Write(MemoryMarshal.AsBytes(last.AsSpan()));
            }
        }
        if (hits == 0) throw new InvalidDataException("OCR matched none of the rendered lines.");
        Console.WriteLine($"managed OCR exact_lines={hits}/{labels} emitted={recognized} exact_frames={exact}/{samples.Length}");
        writer.Flush();
        Measure("detector_resize", ResizePasses, Resize);
        Measure("full_ocr", Passes, sample => Read(sample));

        float[] Buffer(string owner) => Field<float[]>(Field<object>(models, owner), "_data");
        static T Field<T>(object instance, string name) =>
            instance.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(instance) is T data
                ? data : throw new InvalidDataException("Missing managed OCR buffer " + name);
        void WriteText(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
        void Measure(string name, int passes, Action<Sample> action)
        {
            using var process = Process.GetCurrentProcess();
            var elapsed = new double[passes * samples.Length];
            for (int i = 0; i < Warmups; i++) foreach (var sample in samples) action(sample);
            var cpu = process.TotalProcessorTime;
            for (int i = 0; i < elapsed.Length; i++)
            {
                var sample = samples[i % samples.Length];
                long start = Stopwatch.GetTimestamp();
                action(sample);
                elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            }
            double cpuUs = (process.TotalProcessorTime - cpu).TotalMicroseconds / elapsed.Length;
            Array.Sort(elapsed);
            double median = elapsed[(elapsed.Length - 1) / 2], p95 = elapsed[(int)Math.Ceiling(.95 * elapsed.Length) - 1];
            writer.Write(passes); writer.Write(cpuUs); writer.Write(median); writer.Write(p95);
            Console.WriteLine(FormattableString.Invariant($"managed {name} n={elapsed.Length} process_cpu_us/frame={cpuUs:F2} wall_us_p50={median:F2} wall_us_p95={p95:F2}"));
        }
    }

    // The negative DIB height selects top-down BGRA. A memory DC never reads
    // the screen. Explicit pixel heights avoid display DPI and window layout.
    private static Sample Render(int height, int weight, uint background, uint ink, params string[] labels)
    {
        static uint ColorRef(uint rgb) => (rgb >> 16) | (rgb & 0x00ff00) | ((rgb & 255) << 16);
        var info = new BitmapInfo { HeaderBytes = 40, Width = Width, Height = -Height, Planes = 1, Bits = 32 };
        nint dc = CreateCompatibleDC(0), bitmap = 0, font = 0;
        if (dc == 0) throw new InvalidOperationException("No memory DC for OCR fixtures.");
        try
        {
            bitmap = CreateDIBSection(dc, ref info, 0, out var bits, 0, 0);
            font = CreateFontW(-height, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
            if (bitmap == 0 || bits == 0 || font == 0 || SelectObject(dc, bitmap) == 0 || SelectObject(dc, font) == 0 ||
                SetBkColor(dc, ColorRef(background)) == uint.MaxValue || SetTextColor(dc, ColorRef(ink)) == uint.MaxValue)
                throw new InvalidOperationException("Could not initialize OCR rasterizer.");
            var pixels = new byte[Width * Height * 4];
            MemoryMarshal.Cast<byte, uint>(pixels.AsSpan()).Fill(0xff000000u | background);
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            for (int index = 0; index < labels.Length; index++)
                if (!TextOutW(dc, 35 + 52 * index, 37 + 103 * index, labels[index], labels[index].Length))
                    throw new InvalidOperationException("Could not render OCR fixture.");
            if (!GdiFlush()) throw new InvalidOperationException("Could not flush OCR fixture.");
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return new Sample(pixels, labels);
        }
        finally
        {
            DeleteDC(dc);
            if (font != 0) DeleteObject(font);
            if (bitmap != 0) DeleteObject(bitmap);
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 44)]
    private struct BitmapInfo
    {
        public int HeaderBytes, Width, Height;
        public ushort Planes, Bits;
    }

    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint item);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint item);
    [DllImport("gdi32")] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32")] private static extern uint SetBkColor(nint dc, uint color);
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [DllImport("gdi32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeout, uint charset, uint output, uint clip, uint quality, uint family, string name);
    [DllImport("gdi32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool TextOutW(nint dc, int x, int y, string text, int count);
}
