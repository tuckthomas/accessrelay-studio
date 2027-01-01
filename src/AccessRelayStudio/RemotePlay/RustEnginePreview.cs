using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_engine_preview_v1(ulong id, ulong generation, uint flags,
        ref byte data, nuint size, out nuint length, ref byte pixels, nuint capacity, out nuint copied);
}

internal sealed record EngineDisplay(long Epoch, long Sequence, long Capture, int Width, int Height,
    VisionSignalObservation? Signal, VisionRegionObservation? Tracking, VisionPoseSample? Pose,
    VisionSceneView? Scene, VisionObjectState ObjectState, VisionObjectDetections? Objects,
    VisionGuideFrame? Guides, VisionPreview? Picture);

internal sealed partial class RustEngineSession
{
    private const int PacketLimit = 384 * 1024;
    private const int PixelLimit = 3840 * 2160;
    internal EngineDisplay? Presentation(in VisionSnapshot status, bool pixels, bool overlay)
    {
        long pixelCount = (long)status.Width * status.Height;
        int room = pixels && pixelCount is > 0 and <= PixelLimit ? checked((int)pixelCount * 4) : 0;
        byte[] frame = room == 0 ? [] : ArrayPool<byte>.Shared.Rent(room);
        var storage = ArrayPool<byte>.Shared.Rent(PacketLimit);
        try
        {
            ThrowIfFailed(ar_engine_preview_v1(Id, _generation, (pixels ? 1u : 0) | (overlay ? 2u : 0),
                ref storage[0], PacketLimit, out nuint length, ref MemoryMarshal.GetArrayDataReference(frame),
                (nuint)room, out nuint copied), nameof(ar_engine_preview_v1));
            if (length == 0) return null;
            if (length > PacketLimit || copied > (nuint)room) throw new InvalidDataException("Preview exceeded its buffers.");
            var reader = new DisplayReader(storage.AsSpan(0, (int)length));
            var view = reader.Read((long)_generation, frame, (int)copied);
            if (view.Picture is not null) frame = [];
            if ((ulong)view.Epoch != status.SourceEpoch || view.Width != status.Width || view.Height != status.Height)
            {
                view.Picture?.Dispose();
                return null;
            }
            return view;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(storage);
            if (frame.Length != 0) ArrayPool<byte>.Shared.Return(frame);
        }
    }

    // Versioned bounded display data. No provider or capture storage crosses this boundary.
    private ref struct DisplayReader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _left = bytes;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static InvalidDataException Invalid() => new("Invalid native display packet.");
        private ReadOnlySpan<byte> Take(int size)
        {
            if ((uint)size > _left.Length) throw Invalid();
            var value = _left[..size];
            _left = _left[size..];
            return value;
        }
        private int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private long Tick() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        private double Number()
        {
            double value = BinaryPrimitives.ReadDoubleLittleEndian(Take(8));
            return double.IsFinite(value) ? value : throw Invalid();
        }
        private int Count(int max)
        {
            int n = Int();
            return (uint)n <= (uint)max ? n : throw Invalid();
        }
        private bool Present() => Count(1) != 0;
        private string Text() => Utf8.GetString(Take(Count(1024)));
        private VisionCrop Region() => new(Number(), Number(), Number(), Number());
        private VisionPoint Point() => new(Number(), Number());
        private VisionKeypoint[] Joints(int max)
        {
            var joints = new VisionKeypoint[Count(max)];
            for (int i = 0; i < joints.Length; i++) joints[i] = new(Number(), Number(), Number(), Number());
            return joints;
        }
        private VisionPersonPose[] People()
        {
            var people = new VisionPersonPose[Count(64)];
            for (int i = 0; i < people.Length; i++) people[i] = new(Region(), Number(), Joints(17));
            return people;
        }

        private VisionSignalObservation? Signal(long sequence, long at, int width, int height)
        {
            if (!Present()) return null;
            int flags = Int();
            var region = Region();
            double progress = Number(), target = Number(), speed = Number(), forecast = Number(),
                confidence = Number(), uncertainty = Number(), load = Number(), duration = Number();
            long backup = Tick();
            int samples = Int();
            string message = Text(), limit = Text();
            return new(sequence, at, (flags & 1) != 0, region.Width > 0 && region.Height > 0 ? region : null,
                progress, target, speed, (flags & 2) != 0 ? forecast : null, confidence, uncertainty, message,
                samples, CaptureWidth: width, CaptureHeight: height, InvalidateAttempt: (flags & 4) != 0)
            {
                ContinueCommittedAction = (flags & 8) != 0, WithdrawPendingForecast = (flags & 16) != 0,
                BackupAnchorTimestamp = (flags & 32) != 0 ? backup : null,
                StrokeDurationMs = (flags & 128) != 0 ? duration : null, ContextLoad = load,
                ForecastLimit = limit.Length == 0 ? null : limit
            };
        }

        private VisionRegionObservation? Tracking(long sequence, int backend)
        {
            if (!Present()) return null;
            int flags = Int();
            var region = Region(); var meter = Region(); var body = Region(); var feedback = Region();
            double confidence = Number(), courtConfidence = Number();
            string message = Text();
            double identityConfidence = Number();
            long verified = Tick();
            string expected = Text(), observed = Text(), recognized = Text();
            bool matchCase = Present();
            var joints = Joints(17);
            var points = new VisionPoint[Count(64)];
            for (int i = 0; i < points.Length; i++) points[i] = Point();
            var people = People();
            var lines = new VisionTextRegion[Count(256)];
            for (int i = 0; i < lines.Length; i++) lines[i] = new(Text(), Number(), Region());
            return new(sequence, (flags & 1) != 0, region, (flags & 2048) != 0 ? meter : null,
                points, confidence, message, (flags & 262144) != 0
                    ? new VisionPlayerIdentity(expected, observed, matchCase, identityConfidence, verified, recognized) : null,
                joints.Length == 0 ? null : joints, (flags & 4096) != 0 ? feedback : null,
                (flags & 32768) != 0, courtConfidence, (flags & 16384) != 0,
                (flags & 8192) != 0 ? body : null, BackendName(backend), lines, people);
        }

        private VisionPoseSample? Pose(long generation)
        {
            if (!Present()) return null;
            long token = Tick(), at = Tick();
            double analysis = Number();
            string provider = Text();
            var people = People();
            VisionHandPose[]? hands = null;
            if (Present())
            {
                string side = Int() == 2 ? "Right" : "Left";
                var crop = Region();
                double score = Number(), handedness = Number();
                var points = Joints(21);
                int flags = Int();
                var ball = new VisionBallObservation(Number(), Number(), Number(), Number(), Number(), Number());
                hands = [new(side, crop, score, handedness, points, Ball: (flags & 1) != 0 ? ball : null)];
            }
            return new(generation, token, at, people, analysis, provider, hands);
        }

        private VisionSceneView? Scene()
        {
            if (!Present()) return null;
            long timestamp = Tick();
            var people = People();
            int n = Count(96);
            var kept = new List<VisionScenePerson>(n);
            for (int i = 0; i < n; i++)
            {
                int id = checked((int)Tick()), role = Int(), index = Int(), flags = Int();
                double separation = Number(), speed = Number();
                if ((uint)index >= people.Length || !Enum.IsDefined((VisionSceneRole)role)) continue;
                kept.Add(new(id, (VisionSceneRole)role, (flags & 1) != 0, people[index])
                {
                    Separation = (flags & 4) != 0 ? separation : null, ClosingSpeed = (flags & 8) != 0 ? speed : null
                });
            }
            return new(timestamp, kept.ToArray(), new { category = Text() });
        }

        private VisionGuideFrame? Guides(int width, int height, long capture)
        {
            int n = Count(16);
            if (n == 0) return null;
            long at = Tick();
            if (at < 1 || at > capture) throw Invalid();
            var paths = new VisionGuidePath[n];
            int remaining = 128;
            for (int i = 0; i < paths.Length; i++)
            {
                int style = Count(15);
                bool fill = (style & 8) != 0;
                int size = Count(remaining);
                if ((style & 3) > 2 || size < (fill ? 3 : 2)) throw Invalid();
                remaining -= size;
                var points = new VisionPoint[size];
                for (int j = 0; j < size; j++)
                {
                    var point = Point();
                    if (point.X is < -4 or > 5 || point.Y is < -4 or > 5) throw Invalid();
                    points[j] = point;
                }
                paths[i] = new((VisionGuideInk)(style & 3), points, (style & 4) != 0, fill);
            }
            return new(width, height, at, paths);
        }

        internal EngineDisplay Read(long generation, byte[] pixels, int copied)
        {
            if (Int() != 2) throw Invalid();
            long epoch = Tick(), sequence = Tick(), at = Tick();
            int width = Count(16384), height = Count(16384), backend = Int();
            if (epoch < 1 || sequence < 1 || at < 1 || width < 1 || height < 1 || width * height > PixelLimit ||
                copied != 0 && copied != width * height * 4) throw Invalid();
            var signal = Signal(sequence, at, width, height);
            var tracking = Tracking(sequence, backend);
            var pose = Pose(generation);
            var scene = Scene();
            var state = (VisionObjectState)Count(5);
            VisionObjectDetections? objects = null;
            if (state == VisionObjectState.Current)
            {
                string model = Text();
                long captured = Tick(), frame = Tick(), completed = Tick();
                var items = new VisionObject[Count(256)];
                for (int i = 0; i < items.Length; i++) items[i] = new(Int(), Text(), Number(), Region());
                objects = new(model, captured, epoch, frame, [.. items])
                {
                    CompletedTicks = completed, ProcessingMs = Stopwatch.GetElapsedTime(captured, completed).TotalMilliseconds
                };
            }
            var guides = Guides(width, height, at);
            if (!_left.IsEmpty) throw Invalid();
            return new(epoch, sequence, at, width, height, signal, tracking, pose, scene, state, objects,
                guides,
                copied == 0 ? null : new(pixels, width, height, width * 4, sequence, at, tracking, signal));
        }
    }

    internal static string BackendName(int backend) => backend switch
    {
        1 => "Native Direct3D 12", 2 => "Native Direct3D 11", 3 => "Native software decoder",
        4 => "Native window capture", _ => "Native capture"
    };
}
