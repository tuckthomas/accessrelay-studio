using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using static WindowsObserver;

// Deliberately damage only files created for this run. Never modify an existing verification profile.
internal sealed class RecoveryFixture
{
    private const string Broken = "{";
    private readonly bool _missingRuntime;
    private readonly string _profile, _preferences, _cache;
    internal string Root { get; }

    internal RecoveryFixture(string parent, string id, bool missingRuntime)
    {
        _missingRuntime = missingRuntime;
        Root = Path.Combine(parent, id);
        if (Directory.Exists(Root)) throw new IOException("Recovery requires a fresh directory.");
        _profile = Path.Combine(Root, "ControllerProfiles", Guid.NewGuid().ToString("N") + ".json");
        _preferences = Path.Combine(Root, "Preferences", "desktop-preferences.json");
        _cache = Path.Combine(Root, "WebCache");
        if (missingRuntime)
        {
            Directory.CreateDirectory(Path.Combine(Root, "empty-runtime"));
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_profile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(_preferences)!);
        foreach (string path in new[] { _profile, _preferences, _cache })
            File.WriteAllText(path, Broken);
    }

    internal bool OriginalsIntact() => _missingRuntime || File.Exists(_profile) && File.Exists(_preferences)
        && File.ReadAllText(_profile) == Broken && File.ReadAllText(_preferences) == Broken;

    internal void Check(nint window, int host, Stopwatch timer)
    {
        var root = AutomationElement.FromHandle(window);
        AutomationElement Wait(string label, bool button = false)
        {
            while (timer.Elapsed.TotalSeconds < 20 && BelongsTo(window, host))
            {
                if (Find(root, label, button) is { } control && control.Current.ProcessId == host)
                    return control;
                Thread.Sleep(50);
            }
            throw new InvalidOperationException("Missing recovery control or status " + label);
        }
        void Invoke(string name)
        {
            var target = Wait(name, true);
            if (!BelongsTo(window, host) || !target.TryGetCurrentPattern(InvokePattern.Pattern, out var action))
                throw new InvalidOperationException("Cannot invoke " + name);
            ((InvokePattern)action).Invoke();
        }

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            Wait(_missingRuntime
                ? "Studio could not find the Microsoft Edge WebView2 Runtime. Install or repair the Evergreen Runtime, then restart Studio."
                : "Studio could not open its WebView2 data folder. Check that the cache is a writable folder and try again.");
            Wait("Review diagnostic report", true);
            Invoke("Stop all processing");
            Wait("All processing stopped.");
            if (attempt == 3 && _missingRuntime) return;
            if (attempt == 3) File.Move(_cache, _cache + ".fixture");
            Invoke("Try opening the interface again");
        }
    }
}
