using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Vision;
using Windows.Graphics.Imaging;

internal static class CaptionVisualChecks
{
    private static void Require(bool value, string test)
    {
        if (!value) throw new InvalidDataException("Caption indicator check failed: " + test);
    }

    private static CapturedCropFrame Sample(int scale, byte background, params string[] states)
    {
        int width = 280 * scale, height = 40 * states.Length * scale;
        byte[] pixels = new byte[width * height * 4];
        Array.Fill(pixels, background);
        for (int row = 0; row < states.Length; row++)
        {
            string state = states[row];
            void Set(int x, int y, byte value)
            {
                int index = ((row * 40 * scale + y) * width + x) * 4;
                pixels[index] = pixels[index + 1] = pixels[index + 2] = value;
                pixels[index + 3] = 255;
            }
            for (int y = 2 * scale; y < 38 * scale; y++)
            for (int x = 4 * scale; x < width - 8; x++) Set(x, y, 35);
            if (state == "empty") continue;
            int h = 20 * scale, right = 24 * scale;
            for (int y = 0; y < h; y++)
            {
                double distance = Math.Abs(y / (double)(h - 1) - .5);
                int spread = (int)Math.Round(h * (distance < .22 ? .54 : .50 - distance));
                for (int x = right - spread; x <= right; x++)
                    Set(x, y + 10 * scale, state == "idle" ? (byte)120 : (byte)240);
                if (distance > .34) continue;
                int wave = (int)Math.Round(h * (.38 - 1.5 * distance * distance));
                for (int i = 0; i < 2 * scale; i++)
                {
                    if (state is "active" or "slash") Set(right + wave + i, y + 10 * scale, 240);
                    if (state == "muted")
                    {
                        int d = (int)Math.Round(h * distance);
                        Set(right + h / 3 + i + d, y + 10 * scale, 240);
                        Set(right + h / 3 + i - d, y + 10 * scale, 240);
                    }
                }
            }
            if (state == "slash")
                for (int y = 0; y < h; y++)
                {
                    int x = right + h / 2 - y;
                    Set(x, y + 10 * scale, 0);
                    pixels[((row * 40 * scale + y + 10 * scale) * width + x) * 4 + 2] = 255;
                }
        }
        return new(pixels, width, height, width * 4, Stopwatch.GetTimestamp());
    }

    internal static void Run(string[] fixtures)
    {
        foreach (byte background in new byte[] { 8, 240 })
        foreach (int scale in new[] { 1, 2 })
        {
            var stack = Sample(scale, background, "active", "idle", "active", "muted", "static", "empty");
            var rows = CaptionIndicator.FindRows(stack, () => false);
            Require(rows.Count == 2 && rows[0].Top < 10 * scale && rows[1].Top > 80 * scale, "lit stacked rows");
            Require(CaptionIndicator.FindRows(stack, () => true).Count == 0, "yield to timed action");
            Require(CaptionIndicator.FindRows(Sample(scale, background, "active"), () => false).Count == 1, "single row");
            Require(CaptionIndicator.FindRows(Sample(scale, background, "idle", "muted", "static", "slash"), () => false).Count == 0,
                "inactive icons");
        }
        static long T(int ms) => ms * Stopwatch.Frequency / 1000;
        var track = new CaptionSpeakerTimeline();
        string[] roster = ["North Star"];
        Require(track.Observe(T(100), ["North 5tar"], "game", roster)!.ActiveSpeakers.Length == 0, "one observation");
        var second = track.Observe(T(350), ["North Stdr", "RiverRun"], "game", roster)!;
        Require(second.ActiveSpeakers.SequenceEqual(roster), "two votes and roster correction");
        Require(track.Speakers(T(60), T(110), 0, 0, 0).SequenceEqual(roster), "short callout onset");
        Require(track.Speakers(T(120), T(200), 0, 180, 0).SequenceEqual(roster), "lag");
        var third = track.Observe(T(600), ["N0rth Star", "RiverRum"], "game", roster)!;
        Require(third.ActiveSpeakers.SequenceEqual(["North Star", "RiverRun"]), "fuzzy match and overlap");
        Require(track.Observe(T(590), [], "game", roster) == null, "reordered observations");
        Require(track.Observe(T(850), [], "game", roster)!.ActiveSpeakers.Length == 2, "single missed frame");
        Require(track.Observe(T(1100), [], "game", roster)!.ActiveSpeakers.Length == 0, "inactive votes");
        Require(track.Speakers(T(1280), T(1500), 0, 0, 650).Length == 2, "holdover");
        Require(track.Speakers(T(1280), T(1500), 500, 0, 0).Length == 2, "lead");
        Require(track.Speakers(T(1501), T(1600), 0, 0, 650).Length == 0, "hold expiry");
        track.Observe(T(12000), [], "game", roster);
        Require(track.Speakers(T(350), T(650), 0, 0, 0).Length == 0, "timeline expiry");
        track.Clear();
        Require(track.Observe(T(10), ["North Star"], "game", roster)!.ActiveSpeakers.Length == 0, "clear");
        Console.WriteLine("PASS caption icon states, stacking, yielding, OCR normalization, skew, voting and expiry.");
        foreach (var path in fixtures) VerifyPrivateCrops(path);
    }

    // Private JSON array of { "Image": "frame.png", "Expected": ["display name"] }
    // in the same directory as the pre-cropped images. Never print OCR or expected names.
    private sealed record Fixture(string Image, string[] Expected);
    private static void VerifyPrivateCrops(string path)
    {
        var engine = CaptionWindowsOcr.CreateEngine() ?? throw new InvalidOperationException("Install a Windows OCR language pack.");
        var fixtures = JsonSerializer.Deserialize<Fixture[]>(File.ReadAllText(path))!;
        Require(fixtures.Length > 0, "empty crop manifest");
        int passed = 0;
        foreach (var fixture in fixtures)
        {
            using var stream = File.OpenRead(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, fixture.Image));
            using var source = stream.AsRandomAccessStream();
            var decoder = BitmapDecoder.CreateAsync(source).AsTask().GetAwaiter().GetResult();
            var data = decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
            int width = checked((int)decoder.PixelWidth), height = checked((int)decoder.PixelHeight);
            var crop = new CapturedCropFrame(data.DetachPixelData(), width, height, width * 4, Stopwatch.GetTimestamp());
            var names = CaptionWindowsOcr.Read(engine, crop, () => false, CancellationToken.None);
            if (names.SequenceEqual(fixture.Expected, StringComparer.OrdinalIgnoreCase)) passed++;
        }
        Console.WriteLine($"Matched {passed} of {fixtures.Length} private Windows OCR crops.");
        Require(passed == fixtures.Length, "private crop mismatch");
    }
}
