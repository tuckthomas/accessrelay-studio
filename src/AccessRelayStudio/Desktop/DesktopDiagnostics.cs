using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace AccessRelayStudio;

public sealed partial class DesktopWindow
{
    private readonly DiagnosticSession _session;
    private readonly DiagnosticStore _reports = new(DesktopEnvironment.DataDirectory("Diagnostics") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "Diagnostics"));
    private DiagnosticPreview? _review;
    private CancellationTokenSource? _reportTimer;
    private bool _frameReceived, _collecting;
    private bool _storageFailed;

    private static string? ReportContact()
    {
        if (DesktopEnvironment.IsVerification) return null;
        try
        {
            var file = new FileInfo(Path.Combine(AppContext.BaseDirectory, "diagnostics-contact.txt"));
            return file.Exists && file.Length <= 256 ? File.ReadAllText(file.FullName).Trim() : null;
        }
        catch (Exception) { return null; }
    }

    private object DiagnosticState()
    {
        var saved = _reports.Read();
        return new { saved.Enabled, performance = saved.Performance != null, failure = saved.Failure != null,
            storageFailed = _storageFailed, verification = DesktopEnvironment.IsVerification };
    }

    private void InterfaceReady()
    {
        if (_frameReceived || !_ready) return;
        _frameReceived = true;
        string? version = null;
        try { version = _web?.Environment.BrowserVersionString; } catch (Exception) { }
        long frameMs = _session.FirstFrame(version);
        if (Core.BenchmarkTrace.Enabled) Core.BenchmarkTrace.Record("desktop.firstFrame", new { elapsedMs = frameMs });
        if (_reports.Read().Enabled) ScheduleReport();
    }

    private void ScheduleReport()
    {
        _reportTimer?.Cancel();
        _reportTimer = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = KeepReportAsync("performance", _reportTimer);
    }

    private void RecordFailure(string category)
    {
        if (_closing) return;
        _session.Failure(category);
        if (_reports.Read().Enabled) _ = KeepReportAsync("failure");
    }

    private void RecordPlaybackInterruption(string category)
    {
        if (_closing) return;
        _session.PlaybackInterrupted(category);
        if (_reports.Read().Enabled) _ = KeepReportAsync("failure");
    }

    private async Task KeepReportAsync(string kind, CancellationTokenSource? timer = null)
    {
        try
        {
            var token = timer?.Token ?? _lifetime.Token;
            if (timer != null) await Task.Delay(TimeSpan.FromSeconds(20), token);
            if (!_reports.Read().Enabled) return;
            var report = await _session.CollectAsync(kind, token);
            token.ThrowIfCancellationRequested();
            _reports.Keep(report);
            _storageFailed = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { _storageFailed = true; }
        finally
        {
            if (timer == _reportTimer) _reportTimer = null;
            timer?.Dispose();
            if (!_closing && _ready && _page == "settings") Post(new { type = "diagnosticsChanged" });
        }
    }

    private async Task<object?> DiagnosticsCommandAsync(string method, JsonElement args)
    {
        switch (method)
        {
            case "app.diagnostics.state": return DiagnosticState();
            case "app.diagnostics.retention":
                bool enabled = args.Flag("enabled");
                try { _reports.Enable(enabled); }
                catch (Exception) { throw new IOException("Could not change diagnostic storage. Check your folder permissions."); }
                _review = null;
                _storageFailed = false;
                if (enabled) ScheduleReport();
                else _reportTimer?.Cancel();
                if (_history != null) await _history.DiagnosticConsentAsync(enabled);
                if (_ready && !_closing) Post(new { type = "diagnosticsChanged" });
                return DiagnosticState();
            case "app.diagnostics.preview":
                if (_collecting) throw new InvalidOperationException("A report is already being prepared.");
                _collecting = true;
                _review = null;
                try
                {
                    DiagnosticReport? report = args.Text("kind") switch
                    {
                        "manual" => await _session.CollectAsync("manual", _lifetime.Token),
                        "performance" => _reports.Read().Performance,
                        "failure" => _reports.Read().Failure,
                        _ => null
                    };
                    if (report == null) throw new InvalidOperationException("This report is no longer available.");
                    return _review = DiagnosticPreview.Create(report, ReportContact());
                }
                finally { _collecting = false; }
            case "app.diagnostics.email":
            case "app.diagnostics.save":
                var review = _review ?? throw new InvalidOperationException("Review the report first.");
                var id = args.Id();
                review.Check(id);
                if (method == "app.diagnostics.save") return await SaveReportAsync(review);
                OpenDraft(review.Draft(id, args.Flag("consent")));
                _review = null;
                return "Check the draft in your email app and press Send there.";
            case "app.diagnostics.dismiss":
                if (_review?.Id == args.Id()) _review = null;
                return null;
            default: throw new InvalidOperationException("Unknown diagnostic action.");
        }
    }

    private static void OpenDraft(string uri)
    {
        if (DesktopEnvironment.IsVerification) throw new InvalidOperationException("Email is off during verification.");
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception) { throw new InvalidOperationException("Could not open your email app. Save the report and attach it to an email instead."); }
    }

    private async Task<string> SaveReportAsync(DiagnosticPreview review)
    {
        try
        {
            var picker = new FileSavePicker(AppWindow.Id) { SuggestedFileName = "AccessRelay-diagnostic-report" };
            picker.FileTypeChoices.Add("Diagnostic report", [".json"]);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return "Save cancelled.";
            await File.WriteAllTextAsync(file.Path, review.Json);
            return "Report saved.";
        }
        catch (Exception) { throw new IOException("Could not save the diagnostic report. Choose a writable folder."); }
    }

    // This review must still work if the WebView process is unavailable.
    private async Task ReviewFailureAsync()
    {
        DesktopReport.IsEnabled = false;
        try
        {
            var review = DiagnosticPreview.Create(await _session.CollectAsync("failure", _lifetime.Token), ReportContact());
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = review.Recipient == null
                ? "Save a copy to share with support. Studio sends nothing automatically."
                : $"Review this report for {review.Recipient}. You choose whether to send it in your email app. Your email address will be visible to the recipient." });
            content.Children.Add(new TextBox { IsReadOnly = true, AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap, Height = 270, Header = "Report contents",
                Text = review.Json.Replace("\n", "\r\n") });
            var dialog = new ContentDialog
            {
                XamlRoot = DesktopRoot.XamlRoot, RequestedTheme = DesktopRoot.RequestedTheme,
                Title = "Review diagnostic report", Content = content,
                PrimaryButtonText = review.Recipient != null ? "Open email draft" : "",
                SecondaryButtonText = "Save JSON", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.Primary) OpenDraft(review.Draft(review.Id, consent: true));
            if (choice == ContentDialogResult.Secondary) await SaveReportAsync(review);
        }
        catch (Exception)
        {
            if (!_closing) DesktopLoadingText.Text += "\nCould not share the report. Check your email app or try Save JSON.";
        }
        finally { if (!_closing) DesktopReport.IsEnabled = true; }
    }
}
