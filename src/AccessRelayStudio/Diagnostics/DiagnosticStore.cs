using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Diagnostics;

// Consent to keep reports is local only. No queued uploads, even if a later build adds a server.
internal sealed class DiagnosticStore(string directory)
{
    private readonly string _path = Path.Combine(directory, "diagnostic-reports.json");

    internal sealed record Saved(int Schema, bool Enabled, DiagnosticReport? Performance, DiagnosticReport? Failure);
    private static readonly Saved Off = new(DiagnosticReport.CurrentSchema, false, null, null);

    internal Saved Read()
    {
        try
        {
            if (!File.Exists(_path) || new FileInfo(_path).Length > 8192) return Off;
            var value = JsonSerializer.Deserialize<Saved>(File.ReadAllText(_path), DiagnosticReport.Json);
            // Keep the original opt-in and previously reviewed v1 snapshots.
            // An older envelope must never admit fields from a newer report.
            if (value is not { Enabled: true, Schema: 1 or DiagnosticReport.CurrentSchema }
                || value.Performance is { } performance && (performance.Schema > value.Schema || performance.Kind != "performance" || !performance.Valid())
                || value.Failure is { } failure && (failure.Schema > value.Schema || failure.Kind != "failure" || !failure.Valid())) return Off;
            return value;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return Off; }
    }

    internal void Enable(bool enabled)
    {
        if (!enabled) { if (Directory.Exists(directory)) File.Delete(_path); return; }
        if (!Read().Enabled) Write(Off with { Enabled = true }, creating: true);
    }

    internal void Keep(DiagnosticReport report)
    {
        var saved = Read();
        if (!saved.Enabled || !report.Valid()) return;
        if (report.Kind == "performance") Write(saved with { Schema = DiagnosticReport.CurrentSchema, Performance = report });
        if (report.Kind == "failure") Write(saved with { Schema = DiagnosticReport.CurrentSchema, Failure = report });
    }

    private void Write(Saved value, bool creating = false)
    {
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value, DiagnosticReport.Json));
            // A second window may revoke retention while we collect. Never recreate a deleted file.
            if (creating) File.Move(temp, _path, overwrite: true);
            else File.Replace(temp, _path, null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

internal sealed record DiagnosticPreview(Guid Id, string Json, string? Recipient)
{
    private readonly long _created = Environment.TickCount64;
    internal static DiagnosticPreview Create(DiagnosticReport report, string? contact)
    {
        // A single plain address only. Reject display names, lists, URI parameters and headers.
        string? recipient = contact is { Length: > 0 and <= 160 }
            && Regex.IsMatch(contact, @"\A[a-zA-Z0-9._+-]+@[a-zA-Z0-9-]+(\.[a-zA-Z0-9-]+)+\z") ? contact : null;
        return new(Guid.NewGuid(), report.Encode(), recipient);
    }

    internal void Check(Guid id)
    {
        if (id != Id || Environment.TickCount64 - _created > 600000)
            throw new InvalidOperationException("Review a fresh copy of the report first.");
    }

    internal string Draft(Guid id, bool consent)
    {
        Check(id);
        if (!consent || Recipient == null)
            throw new InvalidOperationException("Review the recipient and choose to share this report first.");
        return "mailto:" + Recipient + "?subject=AccessRelay%20Studio%20diagnostic%20report&body="
            + Uri.EscapeDataString(Json.Replace("\n", "\r\n"));
    }
}
