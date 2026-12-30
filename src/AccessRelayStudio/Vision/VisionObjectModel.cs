using System.Collections.Immutable;
using System.Numerics.Tensors;
using AccessRelayStudio.Core;
using Microsoft.ML.OnnxRuntime;

namespace AccessRelayStudio.Vision;

/// <summary>Maps model pixels back to the frame. The picture starts at the top left of the input
/// and padding fills the rest, so the mapping needs no offset.</summary>
internal readonly record struct VisionLetterbox(VisionCrop Region, int ContentWidth, int ContentHeight, int InputWidth, int InputHeight)
{
    internal static VisionLetterbox Fit(int frameWidth, int frameHeight, VisionCrop region, int inputWidth, int inputHeight)
    {
        double width = frameWidth * region.Width, height = frameHeight * region.Height;
        double scale = Math.Min(inputWidth / width, inputHeight / height);
        return new(region, Math.Clamp((int)Math.Round(width * scale), 1, inputWidth),
            Math.Clamp((int)Math.Round(height * scale), 1, inputHeight), inputWidth, inputHeight);
    }

    /// <summary>Clip to the picture. A box centered in the padding has no source position.</summary>
    internal VisionCrop? ToSource(double left, double top, double right, double bottom)
    {
        double x = (left + right) / 2, y = (top + bottom) / 2;
        if (!double.IsFinite(left + top + right + bottom) || x < 0 || y < 0 || x > ContentWidth || y > ContentHeight) return null;
        left = Math.Clamp(left / ContentWidth, 0, 1); right = Math.Clamp(right / ContentWidth, 0, 1);
        top = Math.Clamp(top / ContentHeight, 0, 1); bottom = Math.Clamp(bottom / ContentHeight, 0, 1);
        if (right <= left || bottom <= top) return null;
        return new(Region.Left + left * Region.Width, Region.Top + top * Region.Height,
            (right - left) * Region.Width, (bottom - top) * Region.Height);
    }
}

/// <summary>Tightly packed BGRA content, ContentWidth pixels wide. The worker owns the buffer.</summary>
internal readonly record struct VisionObjectImage(byte[] Pixels, VisionLetterbox Fit);

/// <summary>One owner calls Detect. Another thread may call RequestStop.</summary>
internal interface IVisionObjectModel : IDisposable
{
    string ExecutionProvider { get; }
    ImmutableArray<VisionObject> Detect(IReadOnlyList<VisionObjectImage> oldestToNewest, CancellationToken stop);
}

internal sealed class VisionObjectModel : IVisionObjectModel
{
    private readonly VisionObjectManifest _manifest;
    private readonly InferenceSession _session;
    private readonly RunOptions _run = new();
    private readonly float[] _data;
    private readonly OrtValue _input;
    private readonly string[] _inputs, _outputs;
    // One lookup per channel and byte avoids per-pixel normalization.
    private readonly float[][] _levels = new float[3][];
    private readonly int[] _channels;
    private readonly List<(double Left, double Top, double Right, double Bottom, float Score, int Class)> _candidates = [];
    public string ExecutionProvider { get; }

    internal VisionObjectModel(string path, VisionObjectManifest manifest, VisionExecutionProvider provider)
    {
        _manifest = manifest;
        var shape = manifest.Input!;
        ExecutionProvider = provider == VisionExecutionProvider.Cuda ? "CUDAExecutionProvider" : "CPUExecutionProvider";
        if (provider == VisionExecutionProvider.Cuda) VisionModel.PrepareLocalCudaRuntime();
        using var options = VisionAnalysisModels.CaptureOptions(provider);
        _session = new(path, options);
        try
        {
            _inputs = [.. _session.InputNames];
            _outputs = [.. _session.OutputNames];
            long[] expected = [1, 3 * shape.Frames, shape.Height, shape.Width];
            if (_inputs.Length != 1 || _session.InputMetadata[_inputs[0]] is not { IsTensor: true } input || input.ElementType != typeof(float) ||
                !input.Dimensions.Select(d => (long)d).SequenceEqual(expected))
                throw new InvalidDataException($"The detector needs one float input of {string.Join(" x ", expected)}.");
            bool corners = manifest.Output!.Layout == "corners";
            if (_outputs.Length != (corners ? 2 : 1) || _outputs.Any(o => _session.OutputMetadata[o] is not { IsTensor: true } output ||
                output.ElementType != typeof(float) || output.Dimensions.Length != 3 || output.Dimensions[0] != 1))
                throw new InvalidDataException("The detector outputs differ from its manifest.");
            var first = _session.OutputMetadata[_outputs[0]].Dimensions;
            if (corners ? first[2] != 4 || !_session.OutputMetadata[_outputs[1]].Dimensions.SequenceEqual([1, first[1], manifest.Classes.Length])
                : first[1] != 4 + manifest.Classes.Length)
                throw new InvalidDataException("The detector's class count differs from its manifest.");
            _channels = shape.Color == "rgb" ? [2, 1, 0] : [0, 1, 2];
            for (int c = 0; c < 3; c++)
            {
                _levels[c] = new float[256];
                double mean = shape.Mean?[c] ?? 0, deviation = shape.Deviation?[c] ?? 1;
                for (int v = 0; v < 256; v++) _levels[c][v] = (float)((v * shape.Scale - mean) / deviation);
            }
            _data = GC.AllocateUninitializedArray<float>(checked((int)(expected[1] * expected[2] * expected[3])), pinned: true);
            _input = OrtValue.CreateTensorValueFromMemory(_data, expected);
        }
        catch { _run.Dispose(); _session.Dispose(); throw; }
    }

    // The exact host tensor. The export tool checks its own copy against this one.
    internal ReadOnlySpan<float> Prepare(IReadOnlyList<VisionObjectImage> frames)
    {
        var shape = _manifest.Input!;
        if (frames.Count != shape.Frames) throw new ArgumentException("Unexpected frame count.");
        int plane = shape.Width * shape.Height;
        for (int f = 0; f < frames.Count; f++)
        {
            var (pixels, fit) = frames[f];
            if (fit.InputWidth != shape.Width || fit.InputHeight != shape.Height || pixels.Length < fit.ContentWidth * fit.ContentHeight * 4)
                throw new ArgumentException("The image does not match the detector input.");
            for (int c = 0; c < 3; c++)
            {
                var levels = _levels[c];
                var target = _data.AsSpan((f * 3 + c) * plane, plane);
                float padding = levels[shape.Padding];
                for (int y = 0; y < fit.ContentHeight; y++)
                {
                    var row = target.Slice(y * shape.Width, shape.Width);
                    var source = pixels.AsSpan(y * fit.ContentWidth * 4, fit.ContentWidth * 4);
                    for (int x = 0, at = _channels[c]; x < fit.ContentWidth; x++, at += 4) row[x] = levels[source[at]];
                    row[fit.ContentWidth..].Fill(padding);
                }
                target[(fit.ContentHeight * shape.Width)..].Fill(padding);
            }
        }
        return _data;
    }

    public ImmutableArray<VisionObject> Detect(IReadOnlyList<VisionObjectImage> frames, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Prepare(frames);
        try
        {
            using var registration = stop.Register(static run => { try { ((RunOptions)run!).Terminate = true; } catch (ObjectDisposedException) { } }, _run);
            using var results = _session.Run(_run, _inputs, [_input], _outputs);
            return Decode(results.Select(r => r).ToArray(), frames[^1].Fit);
        }
        finally { if (!stop.IsCancellationRequested) _run.Terminate = false; }
    }

    private ImmutableArray<VisionObject> Decode(OrtValue[] outputs, VisionLetterbox fit)
    {
        var rule = _manifest.Output!;
        int classes = _manifest.Classes.Length;
        _candidates.Clear();
        if (rule.Layout == "corners")
        {
            var boxes = outputs[0].GetTensorDataAsSpan<float>();
            var scores = outputs[1].GetTensorDataAsSpan<float>();
            for (int i = 0; i < boxes.Length / 4; i++)
                Add(scores.Slice(i * classes, classes), boxes[i * 4], boxes[i * 4 + 1], boxes[i * 4 + 2], boxes[i * 4 + 3]);
        }
        else
        {
            var values = outputs[0].GetTensorDataAsSpan<float>();
            int count = values.Length / (4 + classes);
            Span<float> scores = stackalloc float[classes];
            for (int i = 0; i < count; i++)
            {
                float best = 0;
                for (int c = 0; c < classes; c++) best = Math.Max(best, scores[c] = values[(4 + c) * count + i]);
                if (!(best >= rule.ScoreThreshold)) continue;
                float x = values[i], y = values[count + i], w = values[2 * count + i], h = values[3 * count + i];
                Add(scores, x - w / 2, y - h / 2, x + w / 2, y + h / 2);
            }
        }
        _candidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        var kept = ImmutableArray.CreateBuilder<VisionObject>();
        foreach (var box in _candidates)
        {
            if (kept.Count == rule.MaximumObjects) break;
            if (fit.ToSource(box.Left, box.Top, box.Right, box.Bottom) is not { } bounds) continue;
            // Suppress in source pixels. Normalized boxes would distort a wide picture.
            if (rule.Suppress && kept.Any(k => k.ClassId == box.Class && Overlap(k.Bounds, bounds) > rule.IouThreshold)) continue;
            kept.Add(new(box.Class, _manifest.Classes[box.Class], Math.Min(box.Score, 1), bounds));
        }
        return kept.ToImmutable();

        void Add(ReadOnlySpan<float> scores, double left, double top, double right, double bottom)
        {
            int best = TensorPrimitives.IndexOfMax(scores);
            if (best < 0 || !(scores[best] >= rule.ScoreThreshold) || !float.IsFinite(scores[best])) return;
            _candidates.Add((left, top, right, bottom, scores[best], best));
        }
    }

    private static double Overlap(VisionCrop a, VisionCrop b)
    {
        double area = Math.Max(0, Math.Min(a.Left + a.Width, b.Left + b.Width) - Math.Max(a.Left, b.Left))
            * Math.Max(0, Math.Min(a.Top + a.Height, b.Top + b.Height) - Math.Max(a.Top, b.Top));
        return area / Math.Max(1e-12, a.Width * a.Height + b.Width * b.Height - area);
    }

    public void Dispose() { _input.Dispose(); _run.Dispose(); _session.Dispose(); }
}
