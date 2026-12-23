using System.Collections.Immutable;
using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>The filter driver's whole configuration. Device entries are instance IDs and
/// application entries are kernel paths.</summary>
internal sealed record IsolationState(bool Active, bool Inverse, ImmutableArray<string> Devices, ImmutableArray<string> Applications);

internal interface IIsolationDriver
{
    IsolationState Read();
    void SetDevices(ImmutableArray<string> devices);
    void SetApplications(ImmutableArray<string> applications);
    void SetActive(bool active);
}

/// <summary>Hides the controller Studio is using from every other application, then puts the
/// driver's configuration back.</summary>
/// <remarks>The driver keeps its lists across restarts and other tools share them. What Studio
/// adds is written to a file before the change, so a crash is undone at the next start.
/// Call from one thread at a time.</remarks>
internal sealed class ControllerIsolation(IIsolationDriver driver, Func<string> findApplication, string recordPath)
{
    internal sealed record Record(ImmutableArray<string> Devices, bool Application, bool Activated);
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    public bool NeedsRestore => File.Exists(recordPath);

    /// <summary>Hides exactly these devices. Devices hidden by an earlier call are shown again.</summary>
    public void Hide(IReadOnlyCollection<string> devices)
    {
        if (devices.Count == 0) throw new InvalidOperationException("Windows did not list a device to hide for this controller.");
        string application = findApplication();
        var state = driver.Read();
        if (state.Inverse) throw new InvalidOperationException("HidHide is set to inverse mode. Turn that off in HidHide first.");
        var previous = Load();
        var owned = previous?.Devices ?? [];
        var others = state.Devices.Where(device => !owned.Contains(device, Paths)).ToImmutableArray();
        // Turning the driver on would also hide devices another tool listed but left visible.
        if (!state.Active && others.Length != 0)
            throw new InvalidOperationException("HidHide is off but already lists other devices. Review its list first.");

        var added = devices.Distinct(Paths).Where(device => !others.Contains(device, Paths)).ToImmutableArray();
        bool addsApplication = !state.Applications.Contains(application, Paths);
        // Keep the earlier devices on record until the new list is in place.
        var record = new Record(added, addsApplication || previous?.Application == true, !state.Active || previous?.Activated == true);
        Save(record with { Devices = added.Union(owned, Paths).ToImmutableArray() });
        try
        {
            if (addsApplication) driver.SetApplications(state.Applications.Add(application));
            driver.SetDevices(others.AddRange(added));
            if (!state.Active) driver.SetActive(true);
            var applied = driver.Read();
            if (!applied.Active || !applied.Applications.Contains(application, Paths)
                || devices.Any(device => !applied.Devices.Contains(device, Paths)))
                throw new InvalidOperationException("HidHide did not keep the requested settings.");
            Save(record);
        }
        catch
        {
            // If this fails too, the record stays for the next attempt.
            try { Release(); } catch (Exception) { }
            throw;
        }
    }

    /// <summary>Removes only what Studio added. Does nothing when there is nothing to undo.</summary>
    public void Release()
    {
        if (Load() is not { } record) return;
        var state = driver.Read();
        var remaining = state.Devices.Where(device => !record.Devices.Contains(device, Paths)).ToImmutableArray();
        if (remaining.Length != state.Devices.Length) driver.SetDevices(remaining);
        if (record.Activated && remaining.Length == 0 && state.Active) driver.SetActive(false);
        // Another tool may have hidden a device meanwhile. Studio still needs to see it then.
        if (record.Application && remaining.Length == 0)
        {
            string application = findApplication();
            var applications = state.Applications.Where(path => !Paths.Equals(path, application)).ToImmutableArray();
            if (applications.Length != state.Applications.Length) driver.SetApplications(applications);
        }
        File.Delete(recordPath);
    }

    private Record? Load()
    {
        if (!File.Exists(recordPath)) return null;
        try
        {
            var record = JsonSerializer.Deserialize<Record>(File.ReadAllBytes(recordPath));
            return record is { Devices.IsDefault: false } ? record : throw new JsonException();
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Studio's record of hidden controllers is damaged. Open HidHide to show them again, then delete " + recordPath + ".", error);
        }
    }

    private void Save(Record record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(recordPath)!);
        string pending = recordPath + ".tmp";
        using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, record);
            stream.Flush(flushToDisk: true);
        }
        File.Move(pending, recordPath, overwrite: true);
    }
}

internal enum IsolationStep { None, Hide, Release }

/// <summary>Decides when the physical controller should be hidden: while controller output is on,
/// including while the controller is briefly away.</summary>
internal sealed class ControllerIsolationPolicy
{
    // If Studio's own input stops this soon after hiding, hiding is the likely cause.
    internal const long TrialMs = 10_000, LostMs = 2000;
    // Output stops for a moment when it moves between the PC and a console.
    internal const long StopMs = 5000;
    private string? _hidden;
    private long _hiddenAt;
    private long? _absentSince, _stoppedSince;
    private bool _paused;

    /// <summary>True after hiding was undone because Studio stopped receiving the controller.</summary>
    public bool LostInput { get; private set; }

    /// <param name="controller">Identifies the connected controller and its connection, or null while it is away.</param>
    public IsolationStep Observe(bool enabled, bool running, string? controller, long nowMs)
    {
        if (running) _stoppedSince = null;
        else _stoppedSince ??= nowMs;
        if (enabled && nowMs - _stoppedSince < StopMs) return IsolationStep.None;
        if (!enabled || !running)
        {
            _paused = false;
            if (!enabled) LostInput = false;
            return Release();
        }
        if (_paused) return IsolationStep.None;
        if (controller is null)
        {
            _absentSince ??= nowMs;
            if (_hidden is null || _absentSince - _hiddenAt >= TrialMs || nowMs - _absentSince < LostMs) return IsolationStep.None;
            _paused = LostInput = true;
            return Release();
        }
        _absentSince = null;
        if (controller == _hidden) return IsolationStep.None;
        _hidden = controller;
        _hiddenAt = nowMs;
        LostInput = false;
        return IsolationStep.Hide;
    }

    /// <summary>Hiding failed. Wait for the next start before trying again.</summary>
    public void Failed() { _hidden = null; _absentSince = null; _paused = true; }

    private IsolationStep Release()
    {
        _absentSince = null;
        if (_hidden is null) return IsolationStep.None;
        _hidden = null;
        return IsolationStep.Release;
    }
}
