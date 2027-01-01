using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;

// Private, versioned corpus for the ignored Rust CPU parity and timing check.
// No captured pixels, models, controller, capture window or GPU device.
internal static class RustImageReference
{
    private static readonly float[] Mean = [.13f, -.21f, .37f], Deviation = [.31f, .53f, 1.71f];
    private static readonly VisionCrop Full = new(0, 0, 1, 1), Player = new(.137, .213, .681, .537);
    private const int Repetitions = 100;
    private enum Mode { Temporal, Pose, Hand }

    internal static void Write(string path)
    {
        using var file = new FileStream(Path.GetFullPath(path), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(file);
        writer.Write("ARIMG001"u8);
        foreach (var (w, h) in new[] { (2, 3), (53, 41), (337, 193) })
        foreach (var (tw, th) in new[] { (1, 1), (37, 43), (160, 160) })
        foreach (var crop in new[] { Full, Player })
            Emit(writer, Mode.Temporal, w, h, tw, th, crop);
        foreach (int side in new[] { 416, 640 })
        foreach (var crop in new[] { Full, Player })
            Emit(writer, Mode.Pose, 2560, 1440, side, side, crop);
        foreach (var crop in new[] { Full, Player })
            Emit(writer, Mode.Hand, 337, 193, 224, 224, crop);
        Console.WriteLine("Wrote 24 CPU reference tensors with 100 timing samples per case.");
    }

    private static void Emit(BinaryWriter writer, Mode mode, int w, int h, int tw, int th, VisionCrop crop)
    {
        var pixels = GpuPreprocessingChecks.Image(w, h);
        using var frame = new CapturedVisionFrame(pixels, w, h, 1, 1, 1, static () => { });
        var output = new float[3 * tw * th];
        var scratch = mode == Mode.Pose ? new byte[4 * tw * th] : Array.Empty<byte>();
        var plan = mode == Mode.Temporal ? new RgbSamplingPlan(w, h, crop, tw, th, Mean, Deviation) : null;
        void Prepare()
        {
            if (mode == Mode.Pose)
            {
                var (width, height) = VisionPoseWorker.Prepare(frame, crop, scratch, tw);
                double ratio = Math.Min((double)tw / width, (double)th / height);
                Array.Fill(output, 114f);
                VisionAnalysisModels.Resize(scratch, width, height, width * 4, Full,
                    Math.Clamp((int)(width * ratio), 1, tw), Math.Clamp((int)(height * ratio), 1, th),
                    output, tw, th, 1, 0);
            }
            else if (mode == Mode.Hand)
                VisionAnalysisModels.ResizeRgb(pixels, w, h, w * 4, crop, tw, th, output, tw, th, 1f / 255f, 0);
            else
                plan!.Fill(pixels, w * 4, output);
        }

        for (int i = 0; i < 12; i++) Prepare();
        var microseconds = new double[Repetitions];
        for (int i = 0; i < Repetitions; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Prepare();
            microseconds[i] = (Stopwatch.GetTimestamp() - start) * 1_000_000d / Stopwatch.Frequency;
        }
        if (plan != null)
        {
            var direct = new float[output.Length];
            FramePreprocessor.FillRgb(pixels, w, h, w * 4, crop, tw, th, Mean, Deviation, direct);
            if (!direct.AsSpan().SequenceEqual(output))
                throw new InvalidDataException("The cached and direct reference RGB paths disagree.");
        }
        if (output.Any(x => !float.IsFinite(x))) throw new InvalidDataException("Nonfinite reference tensor.");
        writer.Write((int)mode);
        writer.Write(w); writer.Write(h); writer.Write(tw); writer.Write(th);
        writer.Write(crop == Full ? 0 : 1);
        writer.Write(MemoryMarshal.AsBytes(microseconds.AsSpan()));
        writer.Write(MemoryMarshal.AsBytes(output.AsSpan()));
    }
}
