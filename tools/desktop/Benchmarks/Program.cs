using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Windows.Management.Deployment;
using static WindowsObserver;

// Run from the repository root, once per measured launch. See README.md.
#if PASSIVE_MEASUREMENTS
if (args.Contains("--observe-installed") || (!args.Contains("--check-xbox") && !args.Contains("--accessible-home")))
{
    Console.Error.WriteLine("This kit only observes accessible Home through the supplied measurement scripts.");
    return 2;
}
#endif
if (args.Contains("--observe-installed"))
{
    try { return IdleObservation.ObserveInstalled(args); }
    catch (Exception error)
    {
        Console.Error.WriteLine($"Observation failed ({error.GetType().Name}). Check the PID, full Studio path, batch and visible Home.");
        return 2;
    }
}
if (args.Contains("--check-xbox"))
{
    if (args is not ["--check-xbox", _] and not ["--check-xbox", _, "labs"]) return 2;
    string version = args[1];
    try
    {
        var registration = XboxRegistration.Read(version, labs: args.Length == 3);
        Console.WriteLine($"Microsoft.GamingApp {version} starts {registration.Executable}. Verify the group and in-app build separately.");
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"Xbox registration check failed ({error.GetType().Name}). Verify the package version and host.");
        return 1;
    }
}
string? Option(string key) => Array.IndexOf(args, "--" + key) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
string Required(string key) => Option(key) ?? throw new ArgumentException("Missing --" + key);
bool xbox = Option("xbox") != null;
if (xbox == (Option("studio") != null)) throw new ArgumentException("Choose either --studio or --xbox.");
if (xbox && args.Contains("--trace")) throw new ArgumentException("Internal tracing requires an instrumented Studio build.");
string label = Required("label"), scenario = Required("scenario"), profile = Required("profile");
if (new[] { label, scenario, profile }.Any(value => !Regex.IsMatch(value, "^[a-zA-Z0-9._-]{1,48}$")))
    throw new ArgumentException("Use short, non-identifying labels.");
int order = int.Parse(Required("order"));
bool probe = args.Contains("--probe");
bool idle = args.Contains("--idle") || probe;
if (probe && args.Contains("--idle")) throw new ArgumentException("Choose a short probe or a full idle run.");
bool noUia = args.Contains("--no-uia");
bool nativeHome = args.Contains("--native-home");
bool presentation = args.Contains("--presentation");
if (presentation && (xbox || noUia || nativeHome || idle || args.Contains("--chooser")))
    throw new ArgumentException("Presentation checks require full Studio in a verification fixture.");
bool missingRuntime = args.Contains("--recover-runtime");
if (missingRuntime && args.Contains("--recover-cache")) throw new ArgumentException("Choose one WebView2 failure mode.");
bool recover = missingRuntime || args.Contains("--recover-cache");
bool duringWebView = args.Contains("--close-on-browser");
bool early = duringWebView || args.Contains("--close-startup");
if (duringWebView && args.Contains("--close-startup"))
    throw new ArgumentException("Choose one close milestone.");
if ((early || recover) && (early && recover || xbox || nativeHome || idle || presentation || noUia || args.Contains("--chooser")))
    throw new ArgumentException("Choose one startup failure scenario in full Studio.");
bool exerciseInput = args.Contains("--verify-gameinput");
if (exerciseInput && (xbox || idle || noUia || presentation || recover || early || args.Contains("--chooser") || !args.Contains("--trace")))
    throw new ArgumentException("GameInput shutdown requires traced, isolated Studio.");
PlaybackRun? playback = null;
if (Option("workload-seconds") is string seconds)
{
    if (xbox || nativeHome || noUia || presentation || idle || recover || exerciseInput || early || !args.Contains("--trace") ||
        args.Contains("--chooser") || args.Contains("--verify-upgrade"))
        throw new ArgumentException("Use a traced full Studio verification workload.");
    playback = new(int.Parse(seconds), int.Parse(Required("player-port")), args.Contains("--cpu-color"), args.Contains("--outage"));
}
bool accessibleHome = args.Contains("--accessible-home");
bool passive = accessibleHome || playback != null || exerciseInput || idle || presentation || recover || early || args.Contains("--content-only");
string? bootId = Option("boot-id"), attempt = Option("attempt"), labsRevision = Option("labs-revision");
if (scenario == "cold" && (!accessibleHome || !long.TryParse(bootId, out var ticks) || ticks <= 0 || !Guid.TryParseExact(attempt, "N", out _)))
    throw new ArgumentException("Cold launches require a boot and attempt from Measure-Cold.ps1.");
if (scenario != "cold" && (bootId != null || attempt != null))
    throw new ArgumentException("Only cold trials carry a boot receipt.");
if (Option("channel") == "labs" && (!xbox || !accessibleHome || !Regex.IsMatch(labsRevision ?? "", @"^[a-zA-Z0-9._-]{1,64}\z")))
    throw new ArgumentException("Use the group-confirmed Labs comparison with the in-app build identifier.");
if (accessibleHome && (noUia || probe || playback != null || exerciseInput || presentation || recover || early ||
    args.Any(arg => arg is "--trace" or "--resume" or "--pages" or "--verify-upgrade" or "--chooser" or "--frame-observer")))
    throw new ArgumentException("Accessible Home observation must be a passive, fresh-host launch.");
bool pages = args.Contains("--pages");
bool waitForForeground = args.Contains("--wait-for-foreground");
if (waitForForeground && (xbox || scenario != "warm" || passive || noUia || pages || args.Contains("--chooser") ||
    args.Contains("--trace") || args.Contains("--frame-observer")))
    throw new ArgumentException("Foreground observation requires a normal Studio keyboard run.");
bool chooser = args.Contains("--chooser");
if (chooser && (xbox || nativeHome || noUia || pages || args.Contains("--trace")))
    throw new ArgumentException("The chooser is a separate keyboard or passive probe of the entry window only.");
bool verifyUpgrade = args.Contains("--verify-upgrade");
if (verifyUpgrade && (xbox || nativeHome || idle || presentation || recover || early || pages || noUia || !args.Contains("--trace")))
    throw new ArgumentException("Upgrade checks require a traced full Studio launch.");
int soak = int.Parse(Option("soak-minutes") ?? "0");
if (soak is < 0 or > 120 || (soak > 0 && (!pages || !nativeHome)))
    throw new ArgumentException("A soak requires --native-home --pages and at most 120 minutes.");
if (pages && (xbox || noUia || passive)) throw new ArgumentException("Workspace checks require a keyboard launch of isolated Studio.");
if (nativeHome && (xbox || noUia)) throw new ArgumentException("Native Home requires the Studio accessibility observer.");
if (passive && noUia) throw new ArgumentException("Content checks require the accessibility observer.");
if (noUia && (idle || xbox)) throw new ArgumentException("Unobserved close tests require a short Studio run.");
string from = xbox ? Required("from") : nativeHome || chooser ? "Open Studio" : "Dashboard";
string to = xbox ? Required("to") : chooser ? "Xbox Remote Play" : nativeHome ? "Stop All" : "Controller";
string content = xbox ? Required("content") : chooser ? "Choose a workspace" : nativeHome ? "Xbox Remote Play" : "Dashboard";
if (accessibleHome && (new[] { from, to, content }.Any(string.IsNullOrWhiteSpace) ||
    from.Equals(to, StringComparison.OrdinalIgnoreCase)))
    throw new ArgumentException("Specify populated Home content and two distinct navigation controls.");
string directory = Path.GetFullPath("artifacts/benchmarks/runs");
if (Option("batch") is string batch)
{
    if (!Regex.IsMatch(batch, "^[a-zA-Z0-9_-]{1,48}$")) throw new ArgumentException("Invalid batch.");
    directory = Path.Combine(directory, batch);
}
Directory.CreateDirectory(directory);
var start = new ProcessStartInfo { UseShellExecute = true };
string build;
string? registeredPath = null;
string id = $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{label}-{order:D2}-{Guid.NewGuid():N}";
RecoveryFixture? recovery = null;
string? frames = Option("frame-observer");
int? scopedPort = Option("scoped-tab") is string rawPort ? int.Parse(rawPort) : null;
if (scopedPort != null && (frames == null || scopedPort is < 1024 or > 65535 || !args.Contains("--trace")))
    throw new ArgumentException("Use a fresh debug port only for traced focus calibration.");
if (frames != null && (xbox || nativeHome || passive || chooser || noUia || pages || verifyUpgrade ||
    !Path.GetFileName(frames).Equals("WindowsVerification.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(frames)))
    throw new ArgumentException("Focus calibration requires the WindowsVerification helper and an isolated Studio keyboard launch.");
if (xbox)
{
    build = Required("xbox");
    var registration = XboxRegistration.Read(build, Option("channel") == "labs");
    start.FileName = registration.LaunchTarget;
    registeredPath = registration.Path;
}
else
{
    start.FileName = Path.GetFullPath(Required("studio"));
    // Reading PE version resources can prime a cold executable. Defer until after the timed run.
    build = accessibleHome ? "pending" : FileVersionInfo.GetVersionInfo(start.FileName).ProductVersion ?? throw new InvalidDataException("Missing product version.");
    start.WorkingDirectory = Path.GetDirectoryName(start.FileName)!;
    string fixture = Path.GetFullPath(Required("fixture"));
    if (!Directory.Exists(fixture)) throw new DirectoryNotFoundException("Create the verification fixture first.");
    if (recover)
    {
        recovery = new RecoveryFixture(fixture, id, missingRuntime);
        fixture = recovery.Root;
        if (missingRuntime)
        {
            start.UseShellExecute = false;
            start.Environment["WEBVIEW2_BROWSER_EXECUTABLE_FOLDER"] = Path.Combine(fixture, "empty-runtime");
        }
    }
    start.ArgumentList.Add("--ui-verification-data");
    start.ArgumentList.Add(fixture);
    // Explicit manual measurements need a visible accessibility tree. Do not change
    // the hidden default for automated fixtures or enable keyboard/pointer control.
    if (accessibleHome) start.ArgumentList.Add("--ui-interactive");
    playback?.Configure(start, fixture);
    if (scopedPort.HasValue)
    {
        start.ArgumentList.Add("--ui-offline");
        start.ArgumentList.Add("--ui-debug-port");
        start.ArgumentList.Add(scopedPort.Value.ToString());
    }
    if (nativeHome) start.ArgumentList.Add("--native-home");
    if (exerciseInput) start.ArgumentList.Add("--verify-gameinput");
    if (exerciseInput || pages || recover || early) start.ArgumentList.Add("--ui-offline");
    if (args.Contains("--trace"))
    {
        start.UseShellExecute = false;
        start.Environment["ACCESSRELAY_BENCHMARK_TRACE"] = Path.Combine(directory, id + ".jsonl");
    }
}

var before = Snapshot();
if (accessibleHome && before.Any(row => ProcessTree.XboxPackage(row) &&
    (scenario == "cold" || row.Name is not ("XboxPcAppFT.exe" or "XboxPcTray.exe")) ||
    row.Name.StartsWith("AccessRelay", StringComparison.OrdinalIgnoreCase)))
    throw new InvalidOperationException("A Studio or Xbox process is already resident. A fresh host is required.");
if (xbox && Option("channel") != "labs" && before.Any(r => XboxRegistration.PreviewHost(r.Name)))
    throw new InvalidOperationException("Unexpected Xbox host running. Recheck the current group and executable.");
bool resume = args.Contains("--resume");
if (resume && !xbox) throw new ArgumentException("Only Xbox supports a resident launch.");
var existingHost = xbox ? before.Where(ProcessTree.XboxHost).SingleOrDefault() : default;
if (resume != (existingHost.Pid != 0)) throw new InvalidOperationException("Xbox host residency differs from the requested scenario.");
if (resume)
{
    using var resident = Process.GetProcessById(existingHost.Pid);
    if (resident.MainWindowHandle != 0) throw new InvalidOperationException("Close the existing Xbox window before measuring a resume.");
}
var run = new Run
{
    WaitForForeground = waitForForeground,
    AccessibleHome = accessibleHome, BootId = bootId, Attempt = attempt,
    RegisteredHost = Path.GetFileName(registeredPath), LabsRevision = labsRevision,
    ScopedPort = scopedPort,
    ScopedRoot = scopedPort == null ? null : Path.GetFullPath(Required("fixture")),
    FrameHelper = frames == null ? null : Path.GetFullPath(frames),
    FrameCsv = Path.Combine(directory, id + "-frames.csv"),
    Id = id, Label = label, App = xbox ? "Xbox" : chooser ? "Chooser" : nativeHome ? "Native" : "Studio", Build = build,
    Channel = xbox ? Option("channel") switch
    {
        "insiders" => "insiders", "retail" => "retail", "labs" => "labs", null => "unknown",
        _ => throw new ArgumentException("Unexpected channel.")
    } : "beta",
    Resume = resume,
    Profile = profile, Scenario = scenario, Order = order, Idle = idle, Probe = probe, Passive = passive, Trace = args.Contains("--trace"),
    Action = playback != null ? "Local HD verification with output disabled" : missingRuntime ? "Missing WebView2 / native Stop and retry" :
        scopedPort != null ? "Calibration only / isolated browser Tab / WGC" : duringWebView ? "Two close requests at first browser observation" :
        early ? "Two close requests at first visible window" : recover ? "Native Stop and retry / damaged profile / Home" :
        noUia ? "Browser + 10 s / no UIA" : accessibleHome ? $"{content} / {from} and {to} / passive" :
        passive ? $"{content} / passive" : $"{content} / {from} + Tab -> {to}",
    PreExisting = before.Where(ProcessTree.Relevant).ToList()
};
if (args.Contains("--gpu-samples") && (!passive || recover || exerciseInput || early))
    throw new ArgumentException("Use an isolated passive run to measure GPU memory.");
using var gpu = args.Contains("--gpu-samples") ? new GpuSampler(playback != null) : null;
using var tree = new ProcessTree(run, before);
var timer = new Stopwatch();
double Now() => timer.Elapsed.TotalMilliseconds;
nint window = 0;
bool Visible() => window != 0 && BelongsTo(window, run.Host) && IsWindowVisible(window) && !IsIconic(window);
bool backgroundContent = !xbox && !chooser && !accessibleHome && playback == null && args.Contains("--content-only");
bool CheckBackgroundWindow()
{
    // Recheck ownership and visibility in case the window closed during the query.
    if (!backgroundContent || !Visible() || IsBackgroundWindow(window) || !Visible()) return true;
    run.Failure ??= "verification-window-exposed";
    return false;
}
double nextScan = 0;
Sample Take(string phase)
{
    // Query known handles at high cadence. Enumerating the whole desktop on each tick adds significant CPU.
    bool scan = Now() >= nextScan || phase is "idle" or "idle-start";
    if (scan) nextScan = Now() + 120;
    var sample = tree.Read(scan ? Snapshot() : [], Now(), phase, Visible());
    if (phase is "idle-start" or "idle") sample.Foreground = IsForeground(window);
    gpu?.Observe(run, sample);
    return sample;
}
Process? host = null;
try
{
    run.Utc = DateTime.UtcNow;
    timer.Start();
    var process = Process.Start(start);
    if (xbox)
    {
        process?.Dispose();
        while (Now() < 30000)
        {
            var candidates = Snapshot().Where(ProcessTree.XboxHost).ToList();
            // A second, short-lived activation proxy can hand off to the resident host.
            if (existingHost.Pid != 0) candidates.RemoveAll(c => c.Pid != existingHost.Pid);
            if (candidates.Count > 1) { Thread.Sleep(20); continue; }
            if (candidates.Count == 1)
            {
                var candidate = Process.GetProcessById(candidates[0].Pid);
                try
                {
                    // Never attach the close path to an unrelated process with the same file name.
                    if (!string.Equals(candidate.MainModule?.FileName, registeredPath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The running Xbox host differs from the registered executable.");
                    run.HostImage = Path.GetFileName(registeredPath);
                    host = candidate;
                    break;
                }
                finally { if (host == null) candidate.Dispose(); }
            }
            Thread.Sleep(20);
        }
    }
    else host = process;
    if (host == null) throw new InvalidOperationException("No new host.");
    run.Host = host.Id;
    if (host.Id != existingHost.Pid) run.ProcessStartMs = (host.StartTime.ToUniversalTime() - run.Utc).TotalMilliseconds;
    Task? check = null;
    while (Now() < 34000 && !host.HasExited)
    {
        if (window == 0)
        {
            host.Refresh();
            window = host.MainWindowHandle;
            if (Visible())
            {
                run.VisibleMs = Now();
                if (!noUia && !early) check = Task.Run(() =>
                {
                    recovery?.Check(window, run.Host, timer);
                    if (missingRuntime)
                    {
                        if (run.Browser != 0) run.Failure = "unexpected-browser";
                        run.RecoveryMs = Now();
                        return;
                    }
                    CheckHome(window, timer, run, content, from, to);
                });
            }
            else window = 0;
        }
        Take("launch");
        if (!CheckBackgroundWindow()) break;
        if (early && window != 0 && (!duringWebView || run.Browser != 0)) break;
        if (noUia && run.Browser != 0 && (run.Failure != null ||
            Now() - run.Processes.Single(p => p.Pid == run.Browser).SeenMs >= 10000)) break;
        if (check?.IsCompleted == true) { check.GetAwaiter().GetResult(); break; }
        Thread.Sleep(25);
    }
    bool missing = missingRuntime ? run.RecoveryMs == null : early ? window == 0 || (duringWebView && run.Browser == 0)
        : noUia ? run.Browser == 0 : accessibleHome ? run.AccessibleReadyMs == null : passive ? run.ContentMs == null :
        run.ScopedKeyboard ? run.ScopedCalibration.Count != 30 : run.InteractiveMs == null;
    if (missing)
        run.Failure ??= host.HasExited ? "early-exit" : "launch-timeout";
    if (playback != null && run.Failure == null)
        playback.Measure(run, host, directory, Take);
    else if (presentation && run.Failure == null)
        CheckPresentation(window, run, Take);
    else if (idle && run.Failure == null)
        IdleObservation.Measure(run, host, timer, Take);
    else if (verifyUpgrade && run.Failure == null && (passive ? run.ContentMs : run.InteractiveMs) is double observed)
    {
        // Wait after the selected milestone. Passive checks must not synthesize or score input.
        string marker = Path.Combine(Required("fixture"), "WebCache", "studio-origin-v2");
        while (!File.Exists(marker) && Now() < observed + 18000 && !host.HasExited)
        {
            Take("upgrade");
            Thread.Sleep(50);
        }
        if (host.HasExited || !File.Exists(marker)) run.Failure ??= "upgrade-incomplete";
        else Thread.Sleep(300);
    }
    else if (backgroundContent && run.ContentMs != null && run.Failure == null)
    {
        // Splash dismissal can happen after the first accessible control appears.
        double until = Now() + 1000;
        while (Now() < until && CheckBackgroundWindow()) Thread.Sleep(25);
    }
    else if (run.InteractiveMs != null || (passive && run.ContentMs != null)) Thread.Sleep(1000);
    if (pages && !host.HasExited && run.Failure == null)
    {
        var walk = Task.Run(() => CheckPages(window, run, timer, soak));
        while (!walk.IsCompleted && !host.HasExited)
        {
            Take("pages");
            Thread.Sleep(soak > 0 && run.Browser != 0 ? 500 : 60);
        }
        walk.GetAwaiter().GetResult();
    }
    if ((nativeHome || chooser) && !pages && !host.HasExited)
    {
        run.NativeModules = host.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).Order().ToArray();
        if (run.Browser != 0) run.Failure ??= "unexpected-browser";
    }
}
catch (Exception ex) { run.Failure = ex.GetType().Name; Console.Error.WriteLine(ex.GetType().Name + " " + ex.Message); }
finally
{
    // An observer error can precede window creation. Reacquire only the process
    // we launched, then use the same normal close and five-second exit check.
    if (!xbox && host != null && window == 0 && run.Host == host.Id)
    {
        var waitForWindow = Stopwatch.StartNew();
        while (!host.HasExited && waitForWindow.Elapsed.TotalSeconds < 10)
        {
            host.Refresh();
            if ((window = host.MainWindowHandle) != 0) break;
            Thread.Sleep(50);
        }
    }
    if (host != null && !host.HasExited && window != 0 && BelongsTo(window, run.Host))
    {
        CheckBackgroundWindow();
        run.CloseMs = Now();
        if (!Close(window, run.Host)) run.Failure ??= "close-rejected";
        else if (early && !Close(window, run.Host)) run.Failure ??= "repeat-close-rejected";
        double nextPing = run.CloseMs.Value + 300;
        do
        {
            var sample = Take("close");
            CheckBackgroundWindow();
            if (exerciseInput && sample.Visible && sample.Ms >= nextPing)
            {
                nextPing = sample.Ms + 200;
                double sent = Now();
                if (Responds(window, run.Host) is bool ok)
                {
                    run.CloseResponsesMs.Add(Now() - sent);
                    if (!ok) run.Failure ??= "unresponsive-close";
                }
            }
            if (!sample.Visible) run.WindowGoneMs ??= sample.Ms;
            if (run.HostExitMs is { } exit && sample.Ms >= exit + 5000) break;
            if (run.HostExitMs == null && sample.Ms >= run.CloseMs + 30000)
            { run.Failure ??= "close-timeout"; break; }
            Thread.Sleep(sample.Count == 0 ? 100 : 15);
        } while (true);
        run.Residual = run.Processes.Where(p => p.ExitMs == null).Select(p => p.Pid).ToArray();
        if (run.Residual.Length != 0) run.Failure ??= "resident";
        if (run.HostExitMs != null && run.Residual.Length == 0)
            run.ShutdownMs = run.Processes.Max(p => p.ExitMs) - run.CloseMs;
        // Packaged activation returns a process attached by PID. Process.ExitCode
        // can throw there, so use the handle pinned during the first sample.
        if (host.HasExited)
        {
            run.ExitCode = run.Processes.FirstOrDefault(p => p.Pid == run.Host)?.ExitCode;
            if (run.ExitCode == null) run.Failure ??= "missing-host-exit";
            else if (run.ExitCode != 0) run.Failure = "nonzero-exit";
        }
    }
    else if (host != null && host.HasExited)
    {
        // WER can finish after our last launch sample. Retain the failed
        // launch, exit code and residual check without inventing a close.
        run.Failure ??= "early-exit";
        var observed = Now();
        do
        {
            var sample = Take("early-exit");
            if (sample.Ms >= (run.HostExitMs ?? observed) + 5000) break;
            Thread.Sleep(100);
        } while (true);
        run.ExitCode = run.Processes.FirstOrDefault(p => p.Pid == run.Host)?.ExitCode;
        run.Residual = run.Processes.Where(p => p.ExitMs == null).Select(p => p.Pid).ToArray();
    }
    else run.Failure ??= "lost-host-before-close";
    if (run.Unreadable.Count != 0 || run.Ambiguous.Count != 0) run.Failure ??= "ownership-review";
    host?.Dispose();
    if (accessibleHome && !xbox)
    {
        try
        {
            run.Build = FileVersionInfo.GetVersionInfo(start.FileName).ProductVersion ?? throw new InvalidDataException();
            run.StudioFingerprint = LaunchIdentity.Studio(start.FileName, nativeHome);
        }
        catch (Exception) { run.Failure ??= "studio-identity"; }
    }
    if (recovery != null && !recovery.OriginalsIntact()) run.Failure ??= "fixture-changed";
    using var output = new FileStream(Path.Combine(directory, id + ".json"), FileMode.CreateNew);
    JsonSerializer.Serialize(output, run, new JsonSerializerOptions { WriteIndented = true });
    var ready = accessibleHome ? $"accessible={run.AccessibleReadyMs:F0}" : $"interactive={run.InteractiveMs:F0}";
    Console.WriteLine($"{id} {run.Failure ?? "SUCCESS"} visible={run.VisibleMs:F0} content={run.ContentMs:F0} {ready} close={run.ShutdownMs:F0} processes={run.Processes.Count}");
}
return run.Failure == null ? 0 : 1;

internal static class XboxRegistration
{
    private const string Application = "Microsoft.Xbox.App";
    internal static bool PreviewHost(string name) => name.Equals("XboxPcAppFeO.exe", StringComparison.OrdinalIgnoreCase);
    internal static bool OrdinaryHost(string name) => name.Equals("XboxPcApp.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("XboxPcAppCE.exe", StringComparison.OrdinalIgnoreCase);

    // A package version is insufficient to identify a flight. Check the registered target before
    // activation and leave PC Gaming group and in-app revision verification to the operator.
    internal static (string LaunchTarget, string Executable, string Path) Read(string expected, bool labs)
    {
        var package = new PackageManager().FindPackagesForUser("", "Microsoft.GamingApp_8wekyb3d8bbwe").Single();
        var v = package.Id.Version;
        if ($"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}" != expected)
            throw new InvalidOperationException("Xbox package changed. Verify the channel before testing.");
        var root = XDocument.Load(Path.Combine(package.InstalledPath, "AppxManifest.xml")).Root
            ?? throw new InvalidDataException("Missing package manifest root.");
        var ns = root.Name.Namespace;
        var app = root.Elements(ns + "Applications").Elements(ns + "Application")
            .Single(element => (string?)element.Attribute("Id") == Application);
        string executable = (string?)app.Attribute("Executable") ?? "";
        var host = Path.GetFileName(executable);
        if (labs ? !PreviewHost(host) : !OrdinaryHost(host))
            throw new InvalidOperationException("Unexpected Xbox executable. Check the activated app and group before testing.");
        string image = Path.GetFullPath(executable, package.InstalledPath);
        if (!image.StartsWith(Path.TrimEndingDirectorySeparator(package.InstalledPath) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase) || !File.Exists(image))
            throw new InvalidOperationException("The registered Xbox image is missing from the package.");
        return (@"shell:AppsFolder\" + package.Id.FamilyName + "!" + Application, host, image);
    }
}

internal sealed record PageVisit(string Page, double Ms, int HostHandles, int HostThreads, double ElapsedMs);
internal sealed class Run
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string App { get; init; }
    public required string Build { get; set; }
    public string? StudioFingerprint { get; set; }
    public string? RegisteredHost { get; init; }
    public string? HostImage { get; set; }
    public string? LabsRevision { get; init; }
    public string? BootId { get; init; }
    public string? Attempt { get; init; }
    public bool AccessibleHome { get; init; }
    public double? AccessibleReadyMs { get; set; }
    public required string Channel { get; init; }
    public required string Profile { get; init; }
    public required string Scenario { get; init; }
    public required string Action { get; init; }
    public required List<Row> PreExisting { get; init; }
    public int Order { get; init; }
    public bool Idle { get; init; }
    public bool Probe { get; init; }
    public string[]? NativeModules { get; set; }
    public List<AdapterSample> AdapterSamples { get; } = [];
    public List<PageVisit> Pages { get; } = [];
    public bool Passive { get; init; }
    internal bool ObserveInstalled { get; init; }
    public bool Resume { get; init; }
    public bool Trace { get; init; }
    public int LogicalCpus => Environment.ProcessorCount;
    public long TimerHz => Stopwatch.Frequency;
    public DateTime Utc { get; set; }
    public int Host { get; set; }
    public int Browser { get; set; }
    public double? ProcessStartMs { get; set; }
    public double? VisibleMs { get; set; }
    public double? ContentMs { get; set; }
    public double? RecoveryMs { get; set; }
    public bool WaitForForeground { get; init; }
    public double? ForegroundWaitMs { get; set; }
    public string? InputGuard { get; set; }
    public double? KeyMs { get; set; }
    public int KeyCount { get; set; }
    public double? InteractiveMs { get; set; }
    public bool ScopedKeyboard => ScopedPort != null;
    internal int? ScopedPort { get; init; }
    internal string? ScopedRoot { get; init; }
    public List<ScopedObservation> ScopedCalibration { get; } = [];
    internal string? FrameHelper { get; init; }
    internal required string FrameCsv { get; init; }
    public List<FocusObservation> Calibration { get; } = [];
    public List<double> CloseResponsesMs { get; } = [];
    public double? CloseMs { get; set; }
    public double? WindowGoneMs { get; set; }
    public double? HostExitMs { get; set; }
    public double? ShutdownMs { get; set; }
    public int? ExitCode { get; set; }
    public int[] Residual { get; set; } = [];
    public HashSet<int> Unreadable { get; } = [];
    public HashSet<int> Ambiguous { get; } = [];
    public List<Lifetime> Processes { get; } = [];
    public List<Sample> Samples { get; } = [];
    public string? Failure { get; set; }
    public string Outcome => Failure ?? (ObserveInstalled ? "observed-open" : "success");
}
