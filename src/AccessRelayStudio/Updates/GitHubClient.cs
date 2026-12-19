#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace EliteScriptStudio.Updates;

// Only the opted-in developer installation uses the official GitHub CLI.
// Use an absolute path and the CLI's own authentication, never a shell, PATH
// lookup, command string from a feed or token passed through Studio.
internal interface IGitHubClient
{
    Task RunAsync(string directory, Stream output, long limit, CancellationToken token, params string[] arguments);
}

internal sealed class GitHubClient : IGitHubClient
{
    internal static string Executable => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "GitHub CLI", "gh.exe");

    public Task RunAsync(string directory, Stream output, long limit, CancellationToken token, params string[] arguments)
        => Task.Run(() => ExecuteAsync(directory, output, limit, token, arguments), token);

    private static async Task ExecuteAsync(string directory, Stream output, long limit, CancellationToken token, string[] arguments)
    {
        if (!File.Exists(Executable)) throw new FileNotFoundException("GitHub CLI is required for development updates.");
        var start = new ProcessStartInfo
        {
            FileName = Executable, WorkingDirectory = directory, UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true
        };
        // Every argument is either a constant or contains only a validated SHA or numeric ID.
        // The .NET Framework worker has no ArgumentList. No argument requires escaping.
        if (Array.Exists(arguments, arg => arg.Length == 0 || arg.IndexOfAny(new[] { '"', ' ', '\r', '\n', '\t', '\0' }) >= 0))
            throw new InvalidDataException("Invalid GitHub command arguments.");
#if NETFRAMEWORK
        start.Arguments = string.Join(" ", arguments);
#else
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
#endif
        start.EnvironmentVariables["GH_HOST"] = "github.com";
        start.EnvironmentVariables["GH_PROMPT_DISABLED"] = "1";
        start.EnvironmentVariables["GH_NO_UPDATE_NOTIFIER"] = "1";
        start.EnvironmentVariables["GH_NO_EXTENSION_UPDATE_NOTIFIER"] = "1";
        start.EnvironmentVariables["GH_PAGER"] = "";
        start.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit > 1024 * 1024 ? TimeSpan.FromMinutes(20) : TimeSpan.FromMinutes(2));
        using var process = Process.Start(start) ?? throw new IOException("Could not start GitHub CLI.");
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        using var stop = timeout.Token.Register(Stop);
        try
        {
            process.StandardInput.Close();
            // Drain both pipes. A diagnostic can contain a private URL. Never log it or send it to the UI.
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            var input = process.StandardOutput.BaseStream;
            var buffer = new byte[81920];
            long count = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) != 0)
            {
                if ((count += read) > limit) throw new InvalidDataException("GitHub response exceeded its limit.");
                await output.WriteAsync(buffer, 0, read, timeout.Token).ConfigureAwait(false);
            }
            await errors.ConfigureAwait(false);
            process.WaitForExit();
            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException("GitHub CLI could not complete the update request.");
        }
        finally { Stop(); }
    }
}
