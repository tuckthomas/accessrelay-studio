using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AccessRelayStudio.Core;
using Microsoft.ML.OnnxRuntime;

namespace AccessRelayStudio.Vision;

/// <summary>Native ONNX person/pose, hand-landmark and horizontal-text inference. Game adapters own association and region policy.</summary>
internal sealed class VisionAnalysisModels : IVisionAnalysisModels
{
    private readonly Runner? _pose;
    private readonly Runner? _hand;
    private readonly Runner? _detector, _recognizer;
    private readonly string[] _characters = [];
    private bool[] _visited = [];
    private int[] _queue = [];
    public string ExecutionProvider { get; }
    internal int PoseSize { get; } = RtmoModel.Tiny.Size;
    internal bool HasHandModel => _hand is not null;
    internal VisionAnalysisModels(VisionCaptureModelSet models, VisionExecutionProvider provider, string? assetRoot = null,
        bool loadPose = true, bool poseOnly = false, RtmoSelection? rtmo = null)
    {
        ExecutionProvider = provider == VisionExecutionProvider.Cuda ? "CUDAExecutionProvider+CPU-operators" : "CPUExecutionProvider";
        if (models.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new InvalidDataException("Invalid capture model set.");
        string root = assetRoot is null ? Path.Combine(AppContext.BaseDirectory, "CaptureModels", models.Id) : Path.GetFullPath(assetRoot);
        string Verified(string name, string expected)
        {
            string path = name == "pose.onnx" ? SharedPoseStore.ForInference(root, expected) : Path.Combine(root, name);
            if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 128 * 1024 * 1024)
                throw new InvalidDataException($"The installed capture model {name} is missing or has an invalid size.");
            using var stream = File.OpenRead(path);
            if (!Convert.ToHexStringLower(SHA256.HashData(stream)).Equals(expected, StringComparison.Ordinal))
                throw new InvalidDataException("Capture model integrity check failed: " + name);
            return path;
        }
        if (provider == VisionExecutionProvider.Cuda) VisionModel.PrepareLocalCudaRuntime();
        if (loadPose)
        {
            if (rtmo is not null && models.PoseSha256 == RtmoModel.Tiny.Hash)
            {
                var selected = RtmoModel.Require(rtmo.Model.Id);
                if (!SharedPoseStore.Verified(rtmo.Library.Root, selected.Asset))
                    throw new InvalidDataException($"The installed {selected.Id} model is missing or damaged.");
                PoseSize = selected.Size;
                _pose = new(rtmo.Library.PathFor(selected), provider);
            }
            else _pose = new(Verified("pose.onnx", models.PoseSha256), provider);
        }
        if (loadPose && !string.IsNullOrWhiteSpace(models.HandSha256) && File.Exists(Path.Combine(root, "hand.onnx")))
        {
            try { _hand = new(Verified("hand.onnx", models.HandSha256), provider); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OnnxRuntimeException)
            {
                Trace.TraceWarning("Optional hand model unavailable ({0}). Continuing body pose.", e.GetType().Name);
            }
        }
        if (poseOnly) return;
        try
        {
            _detector = new(Verified("text-det.onnx", models.TextDetectorSha256), provider);
            try
            {
                _recognizer = new(Verified("text-rec.onnx", models.TextRecognizerSha256), provider);
                if (!_recognizer.Session.ModelMetadata.CustomMetadataMap.TryGetValue("character", out string? alphabet))
                    throw new InvalidDataException("The text recognizer has no bound alphabet.");
                _characters = ["", .. alphabet.TrimEnd('\r', '\n').Split('\n').Select(c => c.TrimEnd('\r')), " "];
            }
            catch { _recognizer?.Dispose(); _detector.Dispose(); throw; }
        }
        catch { _hand?.Dispose(); _pose?.Dispose(); throw; }
    }
    public VisionPersonPose[] DetectPeople(ReadOnlySpan<byte> bgra, int width, int height, int stride, VisionCrop? searchRegion = null)
    {
        if (_pose is null) throw new InvalidOperationException("Pose detection is unavailable because the pose model was not loaded.");
        var region = searchRegion ?? new(0, 0, 1, 1); region.Validate();
        int size = PoseSize; double ratio = Math.Min(size / (width * region.Width), size / (height * region.Height));
        int rw = Math.Clamp((int)(width * region.Width * ratio), 1, size), rh = Math.Clamp((int)(height * region.Height * ratio), 1, size);
        var input = _pose.Input(size, size); input.Fill(114);
        Resize(bgra, width, height, stride, region, rw, rh, input, size, size, 1, 0);
        using var result = _pose.Run();
        var outputs = result.ToArray();
        if (outputs.Length != 2) throw new InvalidDataException("Expected RTMO boxes and keypoints.");
        var det = outputs[0].GetTensorDataAsSpan<float>(); var joints = outputs[1].GetTensorDataAsSpan<float>();
        if (det.Length % 5 != 0 || joints.Length != det.Length / 5 * VisionSharedModels.BodyPoseKeypoints * 3)
            throw new InvalidDataException("The person/pose outputs do not match the reviewed 17-keypoint contract.");
        var people = new List<VisionPersonPose>();
        for (int i = 0; i < det.Length / 5; i++)
        {
            float score = det[i * 5 + 4]; if (!float.IsFinite(score) || score < (searchRegion is null ? .45 : .25)) continue;
            double left = Math.Clamp(region.Left + det[i * 5] / (ratio * width), 0, 1), top = Math.Clamp(region.Top + det[i * 5 + 1] / (ratio * height), 0, 1);
            double right = Math.Clamp(region.Left + det[i * 5 + 2] / (ratio * width), 0, 1), bottom = Math.Clamp(region.Top + det[i * 5 + 3] / (ratio * height), 0, 1);
            if (right - left < .01 || bottom - top < .025) continue;
            var pose = new VisionKeypoint[VisionSharedModels.BodyPoseKeypoints];
            for (int k = 0; k < pose.Length; k++)
            {
                int p = (i * pose.Length + k) * 3;
                pose[k] = new(region.Left + joints[p] / (ratio * width), region.Top + joints[p + 1] / (ratio * height), joints[p + 2]);
            }
            if (pose.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Confidence))) continue;
            people.Add(new(new(left, top, right - left, bottom - top), score, pose));
        }
        var kept = new List<VisionPersonPose>();
        foreach (var person in people.OrderByDescending(p => p.Confidence))
        { if (kept.All(p => IntersectionOverUnion(p.Bounds, person.Bounds) < .45 && !IsDuplicatePose(p, person, width, height))) kept.Add(person); if (kept.Count == 40) break; }
        return kept.ToArray();
    }

    // Live acquisition owns its own runner and never shares it with OCR.
    // Unregister the cancellation callback before reusing it on the next press.
    internal VisionPersonPose[] DetectLive(ReadOnlySpan<byte> bgra, int width, int height, CancellationToken stop)
    {
        if (_pose is null) throw new InvalidOperationException("Missing pose model.");
        try
        {
            using var registration = stop.Register(_pose.Stop);
            stop.ThrowIfCancellationRequested();
            return DetectPeople(bgra, width, height, width * 4, new(0, 0, 1, 1));
        }
        finally { _pose.Resume(); }
    }

    internal VisionHandPose? DetectHandFromPatch(ReadOnlySpan<byte> patchBgra, int patchWidth, int patchHeight, int patchStride,
        VisionCrop patchCrop, VisionCrop handCrop, string side, CancellationToken stop)
    {
        if (_hand is null || patchWidth <= 0 || patchHeight <= 0 || patchCrop.Width <= 0 || patchCrop.Height <= 0)
            return null;
        double localLeft = Math.Clamp((handCrop.Left - patchCrop.Left) / patchCrop.Width, 0, 0.99);
        double localTop = Math.Clamp((handCrop.Top - patchCrop.Top) / patchCrop.Height, 0, 0.99);
        double localWidth = Math.Clamp(handCrop.Width / patchCrop.Width, 0.01, 1 - localLeft);
        double localHeight = Math.Clamp(handCrop.Height / patchCrop.Height, 0.01, 1 - localTop);
        VisionCrop localCrop = new(localLeft, localTop, localWidth, localHeight);
        localCrop.Validate();

        const int handSize = 224;
        long started = Stopwatch.GetTimestamp();
        try
        {
            using var registration = stop.Register(_hand.Stop);
            stop.ThrowIfCancellationRequested();
            var input = _hand.Input(handSize, handSize);
            ResizeRgb(patchBgra, patchWidth, patchHeight, patchStride, localCrop, handSize, handSize, input, handSize, handSize, 1f / 255f, 0f);
            using var result = _hand.Run();
            var outputs = result.ToArray();
            if (outputs.Length < 3) return null;
            var xyz = outputs[0].GetTensorDataAsSpan<float>();
            var scoreSpan = outputs[1].GetTensorDataAsSpan<float>();
            var handedSpan = outputs[2].GetTensorDataAsSpan<float>();
            if (xyz.Length < 63 || scoreSpan.IsEmpty || handedSpan.IsEmpty) return null;
            float score = scoreSpan[0], handedness = handedSpan[0];
            if (!float.IsFinite(score) || !float.IsFinite(handedness)) return null;

            var keypoints = new VisionKeypoint[21];
            for (int k = 0; k < 21; k++)
            {
                float px = xyz[k * 3], py = xyz[k * 3 + 1], pz = xyz[k * 3 + 2];
                if (!float.IsFinite(px) || !float.IsFinite(py)) return null;
                double gx = Math.Clamp(handCrop.Left + (px / handSize) * handCrop.Width, 0, 1);
                double gy = Math.Clamp(handCrop.Top + (py / handSize) * handCrop.Height, 0, 1);
                double gz = float.IsFinite(pz) ? pz / handSize : 0;
                keypoints[k] = new(gx, gy, score, gz);
            }
            var ball = DetectBallInCrop(patchBgra, patchWidth, patchHeight, patchStride, patchCrop, handCrop, keypoints);
            return new VisionHandPose(side, handCrop, score, handedness, keypoints, Stopwatch.GetElapsedTime(started).TotalMilliseconds, ball);
        }
        finally { _hand.Resume(); }
    }

    private static VisionBallObservation? DetectBallInCrop(ReadOnlySpan<byte> patchBgra, int patchWidth, int patchHeight, int patchStride,
        VisionCrop patchCrop, VisionCrop handCrop, VisionKeypoint[] keypoints)
    {
        int x0 = Math.Clamp((int)Math.Floor(((handCrop.Left - patchCrop.Left) / patchCrop.Width) * patchWidth), 0, patchWidth - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(((handCrop.Left + handCrop.Width - patchCrop.Left) / patchCrop.Width) * patchWidth), x0 + 1, patchWidth);
        int y0 = Math.Clamp((int)Math.Floor(((handCrop.Top - patchCrop.Top) / patchCrop.Height) * patchHeight), 0, patchHeight - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(((handCrop.Top + handCrop.Height - patchCrop.Top) / patchCrop.Height) * patchHeight), y0 + 1, patchHeight);

        int cw = x1 - x0, ch = y1 - y0;
        if (cw < 16 || ch < 16) return null;

        int step = cw > 140 ? 2 : 1;
        long count = 0, samples = 0;
        double sumX = 0, sumY = 0;
        for (int y = y0; y < y1; y += step)
        {
            int row = y * patchStride;
            for (int x = x0; x < x1; x += step)
            {
                samples++;
                int i = row + x * 4;
                int b = patchBgra[i], g = patchBgra[i + 1], r = patchBgra[i + 2];
                // Held sphere/object tone: rich warm orange/copper (avoid neutral floor, dark clothing, or neon HUD).
                if (r < 95 || b > 95 || g < 22 || g > r - 12 || r - b < 36) continue;
                int max = r, min = Math.Min(g, b);
                if ((max - min) * 100 < 35 * max) continue;
                count++;
                sumX += x;
                sumY += y;
            }
        }
        if (samples < 64 || count < Math.Max(8, samples / 60)) return null;

        double avgPxX = sumX / count, avgPxY = sumY / count;
        double cx = patchCrop.Left + (avgPxX / patchWidth) * patchCrop.Width;
        double cy = patchCrop.Top + (avgPxY / patchHeight) * patchCrop.Height;
        double normArea = (double)(count * step * step) / (cw * ch);
        double radiusNorm = Math.Sqrt(normArea / Math.PI) * handCrop.Width;
        double conf = Math.Clamp(normArea * 6.5, 0.05, 1.0);

        double palmX = (keypoints[0].X + keypoints[5].X + keypoints[9].X + keypoints[13].X + keypoints[17].X) * 0.2;
        double palmY = (keypoints[0].Y + keypoints[5].Y + keypoints[9].Y + keypoints[13].Y + keypoints[17].Y) * 0.2;
        double aspectY = handCrop.Width > 0 && handCrop.Height > 0 ? handCrop.Width / handCrop.Height : 1.0;
        double invScale = handCrop.Width > 0 ? 1.0 / handCrop.Width : 1.0;

        double palmDist = Math.Sqrt(Math.Pow(cx - palmX, 2) + Math.Pow((cy - palmY) * aspectY, 2)) * invScale;
        double tipDist = double.PositiveInfinity;
        foreach (int idx in (ReadOnlySpan<int>)[4, 8, 12, 16])
        {
            double d = Math.Sqrt(Math.Pow(cx - keypoints[idx].X, 2) + Math.Pow((cy - keypoints[idx].Y) * aspectY, 2)) * invScale;
            if (d < tipDist) tipDist = d;
        }
        return new VisionBallObservation(cx, cy, radiusNorm, conf, palmDist, double.IsFinite(tipDist) ? tipDist : null);
    }

    // A raised-arm detection can have a very different box from another detection of
    // that same skeleton. Supplement the existing box suppression with conservative
    // joint agreement before the plugin checks identity ambiguity.
    internal static bool IsDuplicatePose(VisionPersonPose first, VisionPersonPose second, int width, int height)
    {
        if (width <= 0 || height <= 0 || first.Keypoints.Length != 17 || second.Keypoints.Length != 17) return false;
        double scale = Math.Min(first.Bounds.Height, second.Bounds.Height);
        if (!double.IsFinite(scale) || scale <= 0) return false;
        int shared = 0, torso = 0;
        double sum = 0, maximum = 0, torsoMaximum = 0, aspect = width / (double)height;
        for (int i = 0; i < 17; i++)
        {
            var a = first.Keypoints[i]; var b = second.Keypoints[i];
            if (!(a.Confidence >= .35 && b.Confidence >= .35)) continue;
            double dx = (a.X - b.X) * aspect, dy = a.Y - b.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy) / scale;
            if (!double.IsFinite(distance)) return false;
            shared++; sum += distance; maximum = Math.Max(maximum, distance);
            if (i is 5 or 6 or 11 or 12) { torso++; torsoMaximum = Math.Max(torsoMaximum, distance); }
        }
        return shared >= 12 && torso == 4 && sum / shared <= .025 && maximum <= .1 && torsoMaximum <= .03;
    }
    public VisionTextRegion[] ReadText(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (_detector is null || _recognizer is null) throw new InvalidOperationException("Text detection was not loaded.");
        double scale = Math.Min(1, 1536d / Math.Max(width, height));
        int tw = Math.Max(32, (int)Math.Round(width * scale / 32) * 32), th = Math.Max(32, (int)Math.Round(height * scale / 32) * 32);
        var input = _detector.Input(tw, th);
        Resize(bgra, width, height, stride, new(0, 0, 1, 1), tw, th, input, tw, th, 1 / 127.5f, -1);
        using var result = _detector.Run();
        var detectorOutput = result.First();
        var shape = detectorOutput.GetTensorTypeAndShape().Shape;
        if (shape.Length != 4 || shape[0] != 1 || shape[1] != 1 || shape[2] > 1536 || shape[3] > 1536)
            throw new InvalidDataException("Unsupported text detector output.");
        int mh = (int)shape[2], mw = (int)shape[3];
        var values = detectorOutput.GetTensorDataAsSpan<float>();
        if (_visited.Length != mw * mh) { _visited = new bool[mw * mh]; _queue = new int[mw * mh]; }
        Array.Clear(_visited);
        var visited = _visited; var queue = _queue;
        ReadOnlySpan<int> offsets = [-1, 1, -mw, mw]; var boxes = new List<(VisionCrop Box, double Score)>();
        for (int start = 0; start < values.Length; start++)
        {
            if (visited[start] || values[start] < .3) continue;
            int head = 0, tail = 1, minX = start % mw, maxX = minX, minY = start / mw, maxY = minY; double score = 0;
            queue[0] = start; visited[start] = true;
            while (head < tail)
            {
                int index = queue[head++], x = index % mw, y = index / mw; score += values[index];
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                foreach (int offset in offsets)
                {
                    int n = index + offset;
                    if (n < 0 || n >= values.Length || (Math.Abs(offset) == 1 && n / mw != y) || visited[n] || values[n] < .3) continue;
                    visited[n] = true; queue[tail++] = n;
                }
            }
            if (tail < 8 || score / tail < .55 || maxX - minX < 4 || maxY - minY < 2) continue;
            double margin = Math.Max(2, (maxY - minY) * .55);
            double l = Math.Max(0, minX - margin) / mw, t = Math.Max(0, minY - margin) / mh;
            double r = Math.Min(mw, maxX + 1 + margin) / mw, b = Math.Min(mh, maxY + 1 + margin) / mh;
            if (r - l < (b - t) * .7 || b - t > .12) continue;
            boxes.Add((new(l, t, r - l, b - t), score / tail));
        }
        var lines = new List<VisionTextRegion>();
        foreach (var (box, _) in boxes.OrderByDescending(b => b.Box.Width).Take(64))
        {
            const int recWidth = 320, recHeight = 48;
            int resized = Math.Min(recWidth, Math.Max(1, (int)Math.Ceiling(recHeight * box.Width * width / (box.Height * height))));
            var recInput = _recognizer.Input(recWidth, recHeight); recInput.Clear();
            Resize(bgra, width, height, stride, box, resized, recHeight, recInput, recWidth, recHeight, 1 / 127.5f, -1);
            using var recognized = _recognizer.Run();
            var recognizedOutput = recognized.First();
            var dims = recognizedOutput.GetTensorTypeAndShape().Shape;
            if (dims.Length != 3 || dims[0] != 1 || dims[2] != _characters.Length) throw new InvalidDataException("Text alphabet/output mismatch.");
            var probabilities = recognizedOutput.GetTensorDataAsSpan<float>();
            int classes = _characters.Length, previous = -1, count = 0; double confidence = 0; var text = new StringBuilder();
            for (int step = 0; step < probabilities.Length / classes; step++)
            {
                int best = 0; float value = probabilities[step * classes];
                for (int c = 1; c < classes; c++) if (probabilities[step * classes + c] > value) { best = c; value = probabilities[step * classes + c]; }
                if (best != 0 && best != previous) { text.Append(_characters[best]); confidence += value; count++; }
                previous = best;
            }
            if (count > 0 && confidence / count >= .65) lines.Add(new(text.ToString().Trim(), confidence / count, box));
        }
        return lines.ToArray();
    }
    private static void ResizeRgb(ReadOnlySpan<byte> bgra, int width, int height, int stride, VisionCrop crop, int rw, int rh,
        Span<float> target, int tw, int th, float scale, float offset)
    {
        for (int y = 0; y < rh; y++) for (int x = 0; x < rw; x++)
        {
            double sx = (crop.Left + (x + .5) / rw * crop.Width) * width - .5, sy = (crop.Top + (y + .5) / rh * crop.Height) * height - .5;
            int ix = (int)Math.Floor(sx), iy = (int)Math.Floor(sy); float dx = (float)(sx - ix), dy = (float)(sy - iy);
            int x0 = Math.Clamp(ix, 0, width - 1), x1 = Math.Clamp(ix + 1, 0, width - 1), y0 = Math.Clamp(iy, 0, height - 1), y1 = Math.Clamp(iy + 1, 0, height - 1);
            for (int c = 0; c < 3; c++)
            {
                int srcChannel = 2 - c;
                float a = bgra[y0 * stride + x0 * 4 + srcChannel] * (1 - dx) + bgra[y0 * stride + x1 * 4 + srcChannel] * dx;
                float b = bgra[y1 * stride + x0 * 4 + srcChannel] * (1 - dx) + bgra[y1 * stride + x1 * 4 + srcChannel] * dx;
                target[c * tw * th + y * tw + x] = (a * (1 - dy) + b * dy) * scale + offset;
            }
        }
    }
    private static void Resize(ReadOnlySpan<byte> bgra, int width, int height, int stride, VisionCrop crop, int rw, int rh,
        Span<float> target, int tw, int th, float scale, float offset)
    {
        for (int y = 0; y < rh; y++) for (int x = 0; x < rw; x++)
        {
            double sx = (crop.Left + (x + .5) / rw * crop.Width) * width - .5, sy = (crop.Top + (y + .5) / rh * crop.Height) * height - .5;
            int ix = (int)Math.Floor(sx), iy = (int)Math.Floor(sy); float dx = (float)(sx - ix), dy = (float)(sy - iy);
            int x0 = Math.Clamp(ix, 0, width - 1), x1 = Math.Clamp(ix + 1, 0, width - 1), y0 = Math.Clamp(iy, 0, height - 1), y1 = Math.Clamp(iy + 1, 0, height - 1);
            for (int c = 0; c < 3; c++)
            {
                float a = bgra[y0 * stride + x0 * 4 + c] * (1 - dx) + bgra[y0 * stride + x1 * 4 + c] * dx;
                float b = bgra[y1 * stride + x0 * 4 + c] * (1 - dx) + bgra[y1 * stride + x1 * 4 + c] * dx;
                target[c * tw * th + y * tw + x] = (a * (1 - dy) + b * dy) * scale + offset;
            }
        }
    }
    private static double IntersectionOverUnion(VisionCrop a, VisionCrop b)
    {
        double area = Math.Max(0, Math.Min(a.Left + a.Width, b.Left + b.Width) - Math.Max(a.Left, b.Left))
            * Math.Max(0, Math.Min(a.Top + a.Height, b.Top + b.Height) - Math.Max(a.Top, b.Top));
        return area / Math.Max(1e-10, a.Width * a.Height + b.Width * b.Height - area);
    }
    private sealed class Runner : IDisposable
    {
        internal InferenceSession Session { get; }
        private readonly RunOptions _run = new();
        private readonly string[] _inputs, _outputs;
        private OrtValue? _input;
        private float[] _data = [];
        private int _width, _height;
        internal Runner(string path, VisionExecutionProvider provider)
        {
            using var options = CaptureOptions(provider); Session = new(path, options);
            _inputs = Session.InputNames.ToArray(); _outputs = Session.OutputNames.ToArray();
            if (_inputs.Length != 1) throw new InvalidDataException("The capture model requires one input.");
        }
        private static SessionOptions CaptureOptions(VisionExecutionProvider provider)
        {
            if (provider == VisionExecutionProvider.Cpu) return VisionModel.CreateSessionOptions(provider);
            if (!OrtEnv.Instance().GetAvailableProviders().Contains("CUDAExecutionProvider")) throw new InvalidOperationException("CUDA capture detection is unavailable. Select CPU explicitly.");
            using var cuda = new OrtCUDAProviderOptions();
            cuda.UpdateOptions(new Dictionary<string, string> { ["device_id"] = "0", ["gpu_mem_limit"] = "1073741824", ["cudnn_conv_algo_search"] = "HEURISTIC" });
            // Detection exports contain shape/NMS operators assigned to CPU by ORT.
            // This explicit mixed-operator policy applies to acquisition, not release-model acceptance.
            var options = SessionOptions.MakeSessionOptionWithCudaProvider(cuda);
            options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            options.IntraOpNumThreads = 2; options.InterOpNumThreads = 1; options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
            return options;
        }
        internal Span<float> Input(int width, int height)
        {
            if (_input is null || width != _width || height != _height)
            {
                _input?.Dispose(); _data = GC.AllocateUninitializedArray<float>(3 * width * height, pinned: true);
                _input = OrtValue.CreateTensorValueFromMemory(_data, [1, 3, height, width]); _width = width; _height = height;
            }
            return _data;
        }
        internal IDisposableReadOnlyCollection<OrtValue> Run() => Session.Run(_run, _inputs, [_input!], _outputs);
        internal void Stop() { try { _run.Terminate = true; } catch (ObjectDisposedException) { } }
        internal void Resume() => _run.Terminate = false;
        public void Dispose() { _input?.Dispose(); _run.Dispose(); Session.Dispose(); }
    }
    public void RequestStop() { _pose?.Stop(); _hand?.Stop(); _detector?.Stop(); _recognizer?.Stop(); }
    public void Dispose() { _recognizer?.Dispose(); _detector?.Dispose(); _hand?.Dispose(); _pose?.Dispose(); }
}
