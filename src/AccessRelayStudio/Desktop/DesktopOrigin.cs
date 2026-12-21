using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace AccessRelayStudio.Desktop;

internal static class DesktopOrigin
{
    internal const string Host = "studio.accessrelay.test";
    internal const string Origin = "https://" + Host;
    private const string PreviousHost = "studio.local";
    private const string LegacyPage = "https://" + PreviousHost + "/preferences.html";

    // Only start after the first usable frame. The .local lookup can take seconds.
    // An independent, invisible view shares storage with the app but has no command bridge.
    internal static async Task MigrateAsync(CoreWebView2 workspace, Panel owner, string cache,
        bool existing, CancellationToken cancellation)
    {
        string marker = Path.Combine(cache, "studio-origin-v2");
        if (File.Exists(marker)) return;
        try
        {
            if (existing)
            {
                using var timing = BenchmarkTrace.Measure("webview.preferences");
                BenchmarkTrace.Record("webview.preferences.started");
                var values = await ReadLegacyAsync(workspace.Environment, owner, cancellation);
                cancellation.ThrowIfCancellationRequested();
                int copied = 0;
                if (values.Any(value => value != null))
                {
                    // Check and write in a single turn so a setting chosen during the import always wins.
                    var imported = await workspace.ExecuteScriptAsync($$"""
                        (() => {
                            if (location.origin !== '{{Origin}}' || location.pathname !== '/index.html') return false;
                            const values = {{JsonSerializer.Serialize(values)}};
                            let copied = 0;
                            ['accessrelay.theme', 'accessrelay-switch-navigation-v1'].forEach((key, i) => {
                                if (values[i] === null || localStorage.getItem(key) !== null) return;
                                localStorage.setItem(key, values[i]);
                                copied++;
                                window.dispatchEvent(new Event(key + '-imported'));
                            });
                            return copied;
                        })()
                        """);
                    if (!int.TryParse(imported, out copied) || copied is < 0 or > 2)
                        throw new InvalidDataException("Could not restore the interface settings.");
                }
                BenchmarkTrace.Record("webview.preferences.applied", new { copied });
            }
            cancellation.ThrowIfCancellationRequested();
            File.WriteAllText(marker, "2");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { BenchmarkTrace.Record("webview.preferences.cancelled"); }
        catch (Exception error)
        {
            // Keep the old profile and leave the marker absent. A later launch can retry.
            System.Diagnostics.Trace.TraceWarning("Interface settings import deferred ({0}).", error.GetType().Name);
            BenchmarkTrace.Record("webview.preferences.deferred");
        }
    }

    private static async Task<string?[]> ReadLegacyAsync(CoreWebView2Environment environment, Panel owner,
        CancellationToken cancellation)
    {
        var reader = new WebView2 { Visibility = Visibility.Collapsed, IsTabStop = false, IsHitTestVisible = false };
        owner.Children.Add(reader);
        try
        {
            await reader.EnsureCoreWebView2Async(environment);
            cancellation.ThrowIfCancellationRequested();
            var web = reader.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = false;
            web.Settings.AreDefaultScriptDialogsEnabled = false;
            web.NewWindowRequested += (_, args) => args.Handled = true;
            web.DownloadStarting += (_, args) => args.Cancel = true;
            web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            web.SetVirtualHostNameToFolderMapping(PreviousHost, Path.Combine(AppContext.BaseDirectory, "DesktopUi"),
                CoreWebView2HostResourceAccessKind.DenyCors);
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            web.NavigationStarting += (_, args) => args.Cancel = args.Uri != LegacyPage;
            web.NavigationCompleted += (sender, args) => completed.TrySetResult(args.IsSuccess && sender.Source == LegacyPage);
            web.Navigate(LegacyPage);
            if (!await completed.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellation))
                throw new InvalidDataException("Could not open the local interface settings page.");
            var preferences = await web.ExecuteScriptAsync("""
                (() => ['accessrelay.theme', 'accessrelay-switch-navigation-v1'].map(key => {
                    const value = localStorage.getItem(key);
                    return value && value.length <= 4096 ? value : null;
                }))()
                """);
            return JsonSerializer.Deserialize<string?[]>(preferences) is { Length: 2 } values ? values
                : throw new InvalidDataException("Could not read previous interface settings.");
        }
        finally
        {
            try { reader.Close(); }
            finally { owner.Children.Remove(reader); }
        }
    }
}
