using System.Text.Json;
using AccessRelayStudio.Diagnostics;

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
        Check(report.Schema == 2 && json.RootElement.EnumerateObject().Select(p => p.Name).SequenceEqual(new[] {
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
        foreach (var invalid in new[] { "{}", "{", clean.Replace("\"schema\": 2", "\"schema\": 3"),
            clean.Replace("\"renderer\"", "\"raw log\""), clean.Insert(1, "\"token\":\"private\","),
            clean.Insert(1, "\"enabled\":true,"), new string('x', 9000) })
        {
            File.WriteAllText(path, invalid);
            Check(!store.Read().Enabled, "Damaged or unknown preferences must fail closed.");
        }
        var legacy = clean.Replace("\"schema\": 2", "\"schema\": 1");
        File.WriteAllText(path, legacy);
        Check(store.Read() is { Enabled: true, Performance.Schema: 1, Failure.Schema: 1 }, "Lost v1 local preference or reports.");
        session.PlaybackInterrupted("untrusted details");
        Check(!(await session.CollectAsync("failure", CancellationToken.None)).Valid(), "Unexpected category created a report.");
        session.PlaybackInterrupted("channelAssociation");
        session.PlaybackInterrupted("mediaStalled");
        var playback = await session.CollectAsync("failure", CancellationToken.None);
        Check(playback is { InterfaceFailures: 0, LastFailure: null, Playback: { Interruptions: 2, LastInterruption: "mediaStalled" } }
            && playback.Valid() && !(playback with { Schema = 1 }).Valid()
            && !(playback with { Playback = new(0, "media") }).Valid()
            && !(playback with { Playback = new(1, "untrusted details") }).Valid(), "Invalid playback failure accounting.");
        using var interruption = JsonDocument.Parse(playback.Encode());
        Check(interruption.RootElement.GetProperty("playback").EnumerateObject().Select(p => p.Name)
            .SequenceEqual(new[] { "interruptions", "lastInterruption" }), "Unexpected playback report fields.");
        store.Keep(playback);
        Check(store.Read() is { Schema: 2, Performance.Schema: 1 } updated && updated.Failure == playback,
            "Playback failure replaced the wrong report or lost the previous version.");
        var updatedJson = File.ReadAllText(path);
        foreach (string invalid in new[] { updatedJson.Replace("mediaStalled", "raw log"),
            updatedJson.Replace("\"schema\": 2", "\"schema\": 1"), updatedJson.Replace("\"interruptions\": 2", "\"interruptions\": 0") })
        {
            File.WriteAllText(path, invalid);
            Check(!store.Read().Enabled, "Untrusted playback details accepted.");
        }
        File.WriteAllText(path, updatedJson);
        store.Enable(false);
        store.Keep(performance);
        Check(!store.Read().Enabled && !File.Exists(path), "Opt-out must clear retained reports and reject late samples.");

        const string contact = "support@example.invalid";
        var combined = report with { Playback = playback.Playback };
        var review = DiagnosticPreview.Create(combined, contact);
        foreach (var unsafeContact in new string?[] { null, "bad", contact + "?cc=a@b.test", contact + "\r\nBcc: hidden", contact + ",extra@b.test" })
            Check(DiagnosticPreview.Create(report, unsafeContact).Recipient == null, "Unsafe recipient accepted.");
        foreach (var (id, consent) in new[] { (Guid.NewGuid(), true), (review.Id, false) })
        {
            try { review.Draft(id, consent); throw new Exception("Email must require consent to this preview."); }
            catch (InvalidOperationException) { }
        }
        var uri = review.Draft(review.Id, true);
        Check(uri.StartsWith("mailto:" + contact + "?subject=") && uri.Split('&').Length == 2
            && Uri.UnescapeDataString(uri.Split("&body=")[1]).Replace("\r\n", "\n") == combined.Encode()
            && !uri.Contains("%0D%0D") && uri.Length < 1900, "Draft must match the reviewed JSON with no extra headers.");
        using var cancel = new CancellationTokenSource();
        var pending = session.CollectAsync("performance", cancel.Token);
        cancel.Cancel();
        try { await pending; throw new Exception("Collection should cancel on close or opt-out."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("SUCCESS Diagnostic scope, CPU, interface and playback failures, v1 migration, local opt-in, revocation, cancellation, recipient and draft body.");
    }
}
