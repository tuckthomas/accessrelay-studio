using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

internal sealed record ColabAssignment(string Name, string Endpoint, string Hardware);
internal sealed record ColabDevice(ColabAccelerator Accelerator, int FreeMiB);
internal sealed class ColabException(ColabFailure reason) : Exception(reason.ToString())
{
    internal ColabFailure Reason { get; } = reason;
}

internal interface IColabRuntime
{
    Task<Guid> IdentityAsync(CancellationToken token);
    Task<ColabAccountUsage> UsageAsync(CancellationToken token);
    Task<ColabAssignment[]> SessionsAsync(CancellationToken token);
    Task AllocateAsync(Guid id, ColabAccelerator accelerator, CancellationToken token);
    Task<ColabDevice> ProbeAsync(Guid id, CancellationToken token);
    Task StopAsync(Guid id, CancellationToken token);
}

// Only a qualified local installation can be selected by the host. No plugin arguments,
// ambient cloud credentials, remote port, command history input or general-purpose exec.
internal sealed class ColabCli : IColabRuntime
{
    internal const string Pin = "0.8.1";
    private const string Probe = """
        import subprocess
        print("STUDIO_GPU=" + subprocess.check_output(["nvidia-smi", "--query-gpu=name,memory.free", "--format=csv,noheader,nounits"], text=True).strip())
        """;
    internal enum Command { Version, Identity, Usage, Sessions, New, Device, Stop }
    private readonly string _executable, _home, _subscriber;
    private readonly ColabWsl? _wsl;
    private readonly Guid _account;
    private readonly TimeProvider _clock;

    // A Windows build cannot execute the Linux CLI directly. Qualification is a host decision,
    // independent of user input or a workspace's selected provider.
    internal ColabCli(ColabWsl runner, string subscriber, Guid account, bool platformQualified, TimeProvider clock)
    {
        if (!platformQualified || !OperatingSystem.IsWindows() || account == Guid.Empty ||
            !subscriber.Contains('@') || subscriber.Any(char.IsWhiteSpace))
            throw new ColabException(ColabFailure.Unavailable);
        _wsl = runner;
        _home = runner.Home;
        _executable = runner.Executable;
        _subscriber = subscriber;
        _account = account;
        _clock = clock;
    }

    internal ColabCli(string executable, string privateHome, string subscriber, Guid account,
        bool platformQualified, TimeProvider clock)
    {
        if (!platformQualified || !OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(executable)
            || Path.GetFileName(executable) != "colab" || !File.Exists(executable)
            || !Path.IsPathFullyQualified(privateHome) || account == Guid.Empty ||
            !subscriber.Contains('@') || subscriber.Any(char.IsWhiteSpace))
            throw new ColabException(ColabFailure.Unavailable);
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var home = Directory.CreateDirectory(privateHome, owner);
        if (home.LinkTarget != null || File.GetUnixFileMode(home.FullName) != owner)
            throw new ColabException(ColabFailure.NotApproved);
        _home = home.FullName;
        _executable = executable;
        _subscriber = subscriber;
        _account = account;
        _clock = clock;
    }

    internal static string Name(Guid id) => "ar-" + id.ToString("N");

    internal static string[] Arguments(Command command, Guid id = default, ColabAccelerator gpu = default) =>
        command switch
        {
            Command.Version => ["version"],
            Command.Identity => ["whoami"],
            Command.Usage => ["usage"],
            Command.Sessions => ["sessions"],
            Command.New when id != Guid.Empty && gpu != ColabAccelerator.Unspecified && Enum.IsDefined(gpu)
                => ["new", "--session", Name(id), "--gpu", gpu.ToString()],
            Command.Device when id != Guid.Empty => ["exec", "--session", Name(id), "--timeout", "15"],
            Command.Stop when id != Guid.Empty => ["stop", "--session", Name(id)],
            _ => throw new ColabException(ColabFailure.InvalidRequest)
        };

    private ProcessStartInfo Invocation(Command command, Guid id, ColabAccelerator gpu)
    {
        if (_wsl != null) return _wsl.Invocation(command, id, gpu);
        var info = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false, WorkingDirectory = _home,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        info.Environment["HOME"] = _home;
        info.Environment["XDG_CONFIG_HOME"] = Path.Combine(_home, ".config");
        info.Environment["PATH"] = "/usr/bin:/bin";
        info.Environment["LANG"] = "C.UTF-8";
        info.Environment["NO_COLOR"] = "1";
        info.Environment["PYTHONNOUSERSITE"] = "1";
        info.Environment["COLAB_CLI_ASSIGN_RETRIES"] = "0";
        info.Environment["COLAB_CLI_REQUEST_TIMEOUT"] = "10";
        foreach (var key in new[] { "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS" })
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value) info.Environment[key] = value;
        foreach (var arg in new[] { "--config", Path.Combine(_home, "sessions.json"), "--auth", "oauth2" })
            info.ArgumentList.Add(arg);
        foreach (var arg in Arguments(command, id, gpu)) info.ArgumentList.Add(arg);
        return info;
    }

    // First sign-in is an explicit action in the subscriber's private CLI terminal.
    // Process output (including OAuth prompts) never enters Studio logs or job status.
    private async Task<string> Run(Command command, CancellationToken token, Guid id = default, ColabAccelerator gpu = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(command == Command.New ? 90 : 20));
        var ct = deadline.Token;
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(Invocation(command, id, gpu)) ?? throw new ColabException(ColabFailure.Unavailable);
        using var registration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var output = Drain(process.StandardOutput, ct);
        var errors = Drain(process.StandardError, ct);
        try
        {
            if (command == Command.Device) await process.StandardInput.WriteLineAsync(Probe.AsMemory(), ct);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            var stdout = await output;
            var stderr = await errors;
            if (process.ExitCode != 0) throw new ColabException(ExitFailure(command, stderr));
            return stdout.Trim();
        }
        finally { deadline.Cancel(); }
    }

    internal static ColabFailure ExitFailure(Command command, string stderr) =>
        command == Command.Identity || stderr.Contains("Authentication expired", StringComparison.OrdinalIgnoreCase)
            ? ColabFailure.SignInRequired : command == Command.New && stderr.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
                ? ColabFailure.AcceleratorUnavailable : ColabFailure.Unavailable;

    private static async Task<string> Drain(StreamReader stream, CancellationToken token)
    {
        var buffer = new char[2048];
        var text = new StringBuilder();
        int n;
        while ((n = await stream.ReadAsync(buffer.AsMemory(), token)) != 0)
            if (text.Length <= 65536) text.Append(buffer, 0, n);
        if (text.Length > 65536) throw new ColabException(ColabFailure.Unavailable);
        return text.ToString();
    }

    public async Task<Guid> IdentityAsync(CancellationToken token)
    {
        if (_wsl != null) await _wsl.VerifyAsync(token);
        if (await Run(Command.Version, token) != "Version: " + Pin) throw new ColabException(ColabFailure.Unavailable);
        return MatchesIdentity(await Run(Command.Identity, token), _subscriber) ? _account : Guid.Empty;
    }

    internal static bool MatchesIdentity(string output, string subscriber)
    {
        var lines = output.ReplaceLineEndings("\n").Split('\n');
        string[] Values(string key) => lines.Where(s => s.StartsWith(key, StringComparison.Ordinal))
            .Select(s => s[key.Length..].Trim()).ToArray();
        return Values("Auth provider:") is ["oauth2"] && Values("Email:") is [var email] &&
            string.Equals(email, subscriber, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ColabAccountUsage> UsageAsync(CancellationToken token)
    {
        var sampled = _clock.GetUtcNow();
        return ParseUsage(await Run(Command.Usage, token), sampled);
    }

    internal static ColabAccountUsage ParseUsage(string text, DateTimeOffset now)
    {
        var match = Regex.Match(text.Trim().ReplaceLineEndings("\n"),
            @"\ACurrent balance: ([0-9]{1,12}(?:\.[0-9]{1,8})?) compute units\nUsage rate: ([0-9]{1,12}(?:\.[0-9]{1,8})?)/hr\nActive assignments: ([0-9]{1,7})\z");
        if (!match.Success) throw new ColabException(ColabFailure.UsageUnknown);
        return new(decimal.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            decimal.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture), now);
    }

    public async Task<ColabAssignment[]> SessionsAsync(CancellationToken token)
        => ParseSessions(await Run(Command.Sessions, token));

    internal static ColabAssignment[] ParseSessions(string text)
    {
        if (text.Trim() == "[colab] No active sessions found on server.") return [];
        var sessions = new List<ColabAssignment>();
        foreach (var line in text.Trim().ReplaceLineEndings("\n").Split('\n'))
        {
            var match = Regex.Match(line, @"\A\[([^\]\r\n]+)\] ([^|\s]+) \| Hardware: ([^|\r\n]+) \| Shape: [^|\r\n]+ \| Variant: (GPU|TPU|DEFAULT)\z");
            if (!match.Success || match.Groups[4].Value != "GPU" &&
                Enum.IsDefined(typeof(ColabAccelerator), match.Groups[3].Value))
                throw new ColabException(ColabFailure.UsageUnknown);
            sessions.Add(new(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value));
        }
        if (sessions.DistinctBy(a => a.Endpoint).Count() != sessions.Count)
            throw new ColabException(ColabFailure.UsageUnknown);
        return sessions.ToArray();
    }

    public async Task AllocateAsync(Guid id, ColabAccelerator accelerator, CancellationToken token)
    {
        if (!(await Run(Command.New, token, id, accelerator)).EndsWith("[colab] Session READY.", StringComparison.Ordinal))
            throw new ColabException(ColabFailure.Unavailable);
    }

    public async Task<ColabDevice> ProbeAsync(Guid id, CancellationToken token) =>
        ParseDevice(await Run(Command.Device, token, id));

    internal static ColabDevice ParseDevice(string output)
    {
        var match = Regex.Match(output, @"\ASTUDIO_GPU=(?:NVIDIA |Tesla )?(T4|L4|A100|H100|G4)(?:[- ][^,\r\n]+)?,\s*([0-9]{1,7})\z");
        if (!match.Success || match.Groups[2].Value.All(c => c == '0'))
            throw new ColabException(ColabFailure.AcceleratorUnavailable);
        return new(Enum.Parse<ColabAccelerator>(match.Groups[1].Value),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    public async Task StopAsync(Guid id, CancellationToken token) => _ = await Run(Command.Stop, token, id);
}
