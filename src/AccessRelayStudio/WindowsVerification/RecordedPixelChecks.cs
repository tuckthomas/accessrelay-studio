// Optional numeric check against independently decoded NV12. Read the small
// reference set before starting the measured period. No pixels enter the log.
internal static partial class XboxAbBenchmark
{
    private readonly record struct ErrorSample(int Different, int AboveOne, int Peak, long Total);

    private sealed class PixelOracle
    {
        private const int Stride = 10;
        private readonly byte[][] _expected;
        private const int W = 416, H = 180;
        internal PixelOracle(string path, int count)
        {
            using var input = File.OpenRead(path);
            int required = (count + Stride - 1) / Stride;
            byte[] planes = new byte[Width * Height * 3 / 2];
            if (required > 600 || input.Length != (long)planes.Length * required)
                throw new InvalidDataException("Supply one 1440p NV12 reference per ten frames of a short probe.");
            _expected = new byte[required][];
            for (int i = 0; i < required; i++)
            {
                input.ReadExactly(planes);
                _expected[i] = ConvertFrame(planes);
            }
        }

        // Same crop, nearest source texel and limited-range BT.709 conversion
        // as D3D12ClassifiedSurface.CopyThumbnail. Report single-level
        // differences separately so floating point rounding stays visible.
        private static byte[] ConvertFrame(ReadOnlySpan<byte> planes)
        {
            static byte Clip(float value) => (byte)Math.Clamp(MathF.Round(value), 0, 255);
            var result = new byte[W * H * 3];
            for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int u = (int)(Width * .125f + (x + .5f) * (Width * .65f / W));
                int v = (int)(Height * .25f + (y + .5f) * (Height * .5f / H));
                int chroma = Width * Height + (v / 2) * Width + (u & ~1);
                float luma = 1.16438356f * (planes[v * Width + u] - 16);
                float cb = planes[chroma] - 128, cr = planes[chroma + 1] - 128;
                int dest = (y * W + x) * 3;
                result[dest] = Clip(luma + 2.11240179f * cb);
                result[dest + 1] = Clip(luma - .21324861f * cb - .53290933f * cr);
                result[dest + 2] = Clip(luma + 1.79274107f * cr);
            }
            return result;
        }

        internal ErrorSample? Check(int sequence, byte[] actual)
        {
            if (sequence % Stride != 0) return null;
            var expected = _expected[sequence / Stride];
            int different = 0, aboveOne = 0, peak = 0;
            long total = 0;
            for (int p = 0; p < W * H; p++)
            for (int c = 0; c < 3; c++)
            {
                int delta = Math.Abs(expected[p * 3 + c] - actual[p * 4 + c]);
                if (delta != 0) different++;
                if (delta > 1) aboveOne++;
                peak = Math.Max(peak, delta);
                total += delta;
            }
            return new(different, aboveOne, peak, total);
        }
    }
}
