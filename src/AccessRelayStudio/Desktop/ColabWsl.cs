using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

// No distro installation, shell, login script, Windows PATH lookup or generated command line.
// The dedicated Linux home and its venv must be provisioned separately during qualification.
internal sealed class ColabWsl
{
    private readonly string _distribution;
    private readonly string _user;
    private readonly uint _uid;
    internal string Home => $"/home/{_user}/.local/share/accessrelay-colab";
    internal string Executable => Home + "/venv/bin/colab";

    internal ColabWsl(string distribution, string user, uint uid)
    {
        if (!Regex.IsMatch(distribution, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z")
            || !Regex.IsMatch(user, @"\A[a-z_][a-z0-9_-]{0,31}\z") || user == "root" || uid == 0)
            throw new ColabException(ColabFailure.InvalidRequest);
        _distribution = distribution;
        _user = user;
        _uid = uid;
    }

    private ProcessStartInfo Transport()
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.Environment.Remove("WSLENV");
        foreach (var arg in new[] { "--distribution", _distribution, "--user", _user, "--cd", "/",
            "--exec", "/usr/bin/env", "-i", "LANG=C.UTF-8", "PATH=/usr/bin:/bin" })
            info.ArgumentList.Add(arg);
        return info;
    }

    internal ProcessStartInfo Invocation(ColabCli.Command command, Guid id, ColabAccelerator gpu)
    {
        var info = Transport();
        string runtime = "/run/user/" + _uid.ToString(CultureInfo.InvariantCulture);
        // Keep the subscriber's Linux keyring reachable without forwarding Windows credentials.
        foreach (var arg in new[] { "HOME=" + Home, "XDG_CONFIG_HOME=" + Home + "/.config",
            "XDG_RUNTIME_DIR=" + runtime, "DBUS_SESSION_BUS_ADDRESS=unix:path=" + runtime + "/bus",
            "NO_COLOR=1", "PYTHONNOUSERSITE=1", "COLAB_CLI_ASSIGN_RETRIES=0", "COLAB_CLI_REQUEST_TIMEOUT=10",
            Executable, "--config", Home + "/sessions.json", "--auth", "oauth2" })
            info.ArgumentList.Add(arg);
        foreach (var arg in ColabCli.Arguments(command, id, gpu)) info.ArgumentList.Add(arg);
        return info;
    }

    internal static void VerifyHome(string result, uint uid)
    {
        // GNU stat without -L reports the symlink itself, not the target.
        if (result.Trim() != uid.ToString(CultureInfo.InvariantCulture) + ":700:directory")
            throw new ColabException(ColabFailure.NotApproved);
    }

    internal async Task VerifyAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new ColabException(ColabFailure.Unavailable);
        var info = Transport();
        foreach (string arg in new[] { "/usr/bin/stat", "--format=%u:%a:%F", "--", Home }) info.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        timeout.Token.ThrowIfCancellationRequested();
        using var child = Process.Start(info) ?? throw new ColabException(ColabFailure.Unavailable);
        try
        {
            child.StandardInput.Close();
            var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = child.StandardError.ReadToEndAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
            if (child.ExitCode != 0 || !string.IsNullOrWhiteSpace(await error))
                throw new ColabException(ColabFailure.Unavailable);
            VerifyHome(await output, _uid);
        }
        finally
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }
}
