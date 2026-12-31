using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;

namespace AccessRelayStudio.Vision;

internal static class CaptionWindowsOcr
{
    internal static OcrEngine? CreateEngine() =>
        OcrEngine.TryCreateFromLanguage(new Language("en-US")) ?? OcrEngine.TryCreateFromUserProfileLanguages();

    internal static string[] Read(OcrEngine engine, CapturedCropFrame crop, Func<bool> shouldYield, CancellationToken stop)
    {
        List<string> names = [];
        foreach (var box in CaptionIndicator.FindRows(crop, shouldYield))
        {
            if (shouldYield()) return [];
            int scale = box.Height < 32 ? 2 : 1;
            byte[] pixels = CaptionIndicator.TextPixels(crop, box, scale);
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(CryptographicBuffer.CreateFromByteArray(pixels),
                BitmapPixelFormat.Bgra8, box.Width * scale, box.Height * scale, BitmapAlphaMode.Ignore);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(350);
            var operation = engine.RecognizeAsync(bitmap).AsTask(timeout.Token);
            while (!operation.IsCompleted && !stop.WaitHandle.WaitOne(15))
                if (shouldYield()) { timeout.Cancel(); break; }
            var result = operation.GetAwaiter().GetResult();
            if (result.Lines.Count == 1) names.Add(result.Lines[0].Text);
        }
        return names.ToArray();
    }
}
