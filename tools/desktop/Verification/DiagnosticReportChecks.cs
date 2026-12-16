using System.Text.Json;
using EliteScriptStudio.Diagnostics;

internal static class DiagnosticReportChecks
{
    internal static async Task RunAsync(string directory)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        var delayed = new DiagnosticSession(() => []);
        await Task.Delay(60);
        var opening = System.Diagnostics.Stopwatch.StartNew();
        delayed.BeginEditorAttempt();
        long first = delayed.FirstFrame(null);
        Check(first <= opening.ElapsedMilliseconds, "Player Home dwell counted as a slow editor launch.");
        await Task.Delay(20);
        delayed.BeginEditorAttempt();
        Check(delayed.FirstFrame(null) == first, "Reopening the editor changed the captured first frame.");

        var session = new DiagnosticSession(() => []);
        session.FirstFrame("124.0.12.3 dev");
        var report = await session.CollectAsync("manual", CancellationToken.None);
        Check(report.WebViewVersion == "124.0.12.3" && report.FirstFrameMs != null
            && report.Resources is { Scope: "studio", CpuPercent: >= 0 and <= 100, Processes: 1, PrivateCommitMiB: > 0 },
            "Missing manual resource sample.");
        using var json = JsonDocument.Parse(report.Encode());
        Check(json.RootElement.EnumerateObject().Select(p => p.Name).SequenceEqual(new[] {
            "schema", "kind", "studioVersion", "windowsBuild", "webViewVersion", "logicalProcessors",
            "firstFrameMs", "interfaceFailures", "lastFailure", "resources" })
            && json.RootElement.GetProperty("resources").EnumerateObject().Select(p => p.Name).SequenceEqual(new[] {
                "scope", "processes", "intervalMs", "cpuPercent", "privateCommitMiB", "handles", "threads" }),
            "Diagnostic field list changed. Review disclosure and version the format before adding fields.");

        var broken = new DiagnosticSession(() => throw new Exception("C:\\private\\data"));
        broken.FirstFrame("unexpected-build-tag");
        broken.Failure("gpu");
        broken.Failure("renderer");
        var failure = await broken.CollectAsync("failure", CancellationToken.None);
        Check(failure is { InterfaceFailures: 2, LastFailure: "renderer", WebViewVersion: null, Resources.CpuPercent: null }
            && !failure.Encode().Contains("private\\") && !(failure with { LastFailure = "C:\\private" }).Valid()
            && !(failure with { StudioVersion = "1.0+private" }).Valid(), "Failure details escaped the allowlist.");

        var store = new DiagnosticStore(directory);
        store.Keep(failure);
        Check(!store.Read().Enabled && !Directory.Exists(directory), "Retention must default to off.");
        store.Enable(true);
        var performance = report with { Kind = "performance" };
        store.Keep(performance);
        store.Keep(failure);
        store.Keep(failure with { InterfaceFailures = 3 });
        var saved = new DiagnosticStore(directory).Read();
        Check(saved.Enabled && saved.Performance == performance && saved.Failure?.InterfaceFailures == 3
            && Directory.GetFiles(directory).Length == 1, "Keep only the latest pair.");
        var path = Directory.GetFiles(directory).Single();
        var clean = File.ReadAllText(path);
        foreach (var invalid in new[] { "{}", "{", clean.Replace("\"schema\": 1", "\"schema\": 2"),
            clean.Replace("\"renderer\"", "\"raw log\""), clean.Insert(1, "\"token\":\"private\","),
            clean.Insert(1, "\"enabled\":true,"), new string('x', 9000) })
        {
            File.WriteAllText(path, invalid);
            Check(!store.Read().Enabled, "Damaged or unknown preferences must fail closed.");
        }
        File.WriteAllText(path, clean);
        store.Enable(false);
        store.Keep(performance);
        Check(!store.Read().Enabled && !File.Exists(path), "Opt-out must clear retained reports and reject late samples.");

        const string contact = "support@example.invalid";
        var review = DiagnosticPreview.Create(report, contact);
        foreach (var unsafeContact in new string?[] { null, "bad", contact + "?cc=a@b.test", contact + "\r\nBcc: hidden", contact + ",extra@b.test" })
            Check(DiagnosticPreview.Create(report, unsafeContact).Recipient == null, "Unsafe recipient accepted.");
        foreach (var (id, consent) in new[] { (Guid.NewGuid(), true), (review.Id, false) })
        {
            try { review.Draft(id, consent); throw new Exception("Email must require consent to this preview."); }
            catch (InvalidOperationException) { }
        }
        var uri = review.Draft(review.Id, true);
        Check(uri.StartsWith("mailto:" + contact + "?subject=") && uri.Split('&').Length == 2
            && Uri.UnescapeDataString(uri.Split("&body=")[1]).Replace("\r\n", "\n") == report.Encode()
            && !uri.Contains("%0D%0D") && uri.Length < 1900, "Draft must match the reviewed JSON with no extra headers.");
        using var cancel = new CancellationTokenSource();
        var pending = session.CollectAsync("performance", cancel.Token);
        cancel.Cancel();
        try { await pending; throw new Exception("Collection should cancel on close or opt-out."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("SUCCESS Diagnostic scope, CPU, failure fallback, local opt-in, revocation, cancellation, recipient and draft body.");
    }
}
