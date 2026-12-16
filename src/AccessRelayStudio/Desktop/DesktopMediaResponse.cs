using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace EliteScriptStudio.Desktop;

internal static class DesktopMediaResponse
{
    internal static async Task SendAsync(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args,
        Func<Uri, DesktopMedia?> read)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var uri = new Uri(args.Request.Uri);
            var media = args.Request.Method == "GET" && uri.Scheme == "https" && (uri.Host == "media.accessrelay.test"
                || (uri.Host == "plugins.accessrelay.test" && uri.AbsolutePath.StartsWith("/plugins/", StringComparison.Ordinal)))
                && uri.IsDefaultPort ? read(uri) : null;
            if (media is null)
            { args.Response = sender.Environment.CreateWebResourceResponse(null, 404, "Not found", "Cache-Control: no-store\r\n"); return; }
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            { writer.WriteBytes(media.Bytes); await writer.StoreAsync(); writer.DetachStream(); }
            stream.Seek(0);
            args.Response = sender.Environment.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: " + media.ContentType
                + "\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: " + DesktopOrigin.Origin + "\r\nX-Content-Type-Options: nosniff\r\n");
        }
        catch { args.Response = sender.Environment.CreateWebResourceResponse(null, 404, "Not found", "Cache-Control: no-store\r\n"); }
        finally { deferral.Complete(); }
    }
}

/// <summary>At most one in-flight copy for each trusted WebView. No filename,
/// resource path or controller data comes from the requesting document.</summary>
internal sealed class SharedPreviewWriter
{
    private bool _pending;

    internal async Task SendAsync(CoreWebView2 web, string id, DesktopMedia? media, Func<bool> current)
    {
        if (_pending || media?.ContentType != "image/bmp" || media.Bytes.Length is < 58 or > 16777216 || !current())
            throw new InvalidOperationException("No shareable gameplay preview.");
        _pending = true;
        try
        {
            using var buffer = web.Environment.CreateSharedBuffer((ulong)media.Bytes.Length);
            using (var stream = buffer.OpenStream())
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(media.Bytes);
                if (await writer.StoreAsync() != media.Bytes.Length) throw new IOException("Incomplete gameplay preview.");
                writer.DetachStream();
            }
            if (!current()) return;
            web.PostSharedBufferToScript(buffer, CoreWebView2SharedBufferAccess.ReadOnly,
                System.Text.Json.JsonSerializer.Serialize(new { type = "gameplayPreview", id }));
        }
        finally { _pending = false; }
    }
}
