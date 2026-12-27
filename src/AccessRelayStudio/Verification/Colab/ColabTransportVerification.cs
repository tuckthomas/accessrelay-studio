using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;

internal static class ColabTransportVerification
{
    internal static void Run(JsonElement fixtures)
    {
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Colab transport: " + message);
        }
        static void Refuses(Action action)
        {
            try { action(); }
            catch (ColabException) { return; }
            throw new InvalidOperationException("Unsafe or invalid runner input accepted.");
        }

        var runner = new ColabWsl("Ubuntu-24.04", "sample", 1000);
        var id = Guid.NewGuid();
        Refuses(() => new ColabCli(runner, "user@example.invalid", id, false, TimeProvider.System));
        Refuses(() => new ColabWsl("--exec", "sample", 1000));
        Refuses(() => new ColabWsl("Ubuntu", "user/../../", 1000));
        Refuses(() => new ColabWsl("Ubuntu", "root", 0));
        Refuses(() => ColabWsl.VerifyHome("1000:755:directory", 1000));
        Refuses(() => ColabWsl.VerifyHome("1001:700:directory", 1000));
        Refuses(() => ColabWsl.VerifyHome("1000:700:symbolic link", 1000));
        ColabWsl.VerifyHome("1000:700:directory\n", 1000);
        Refuses(() => runner.Invocation((ColabCli.Command)999, id, ColabAccelerator.L4));
        Refuses(() => runner.Invocation(ColabCli.Command.New, id, (ColabAccelerator)999));
        Refuses(() => runner.Invocation(ColabCli.Command.Stop, Guid.Empty, default));
        foreach (var command in Enum.GetValues<ColabCli.Command>())
        {
            var start = runner.Invocation(command, id, ColabAccelerator.T4);
            var args = start.ArgumentList.ToArray();
            var executable = Array.IndexOf(args, runner.Executable);
            Require(Path.GetFileName(start.FileName) == "wsl.exe" && !start.UseShellExecute &&
                start.RedirectStandardInput && args.Contains("--exec") && !args.Contains("--all") &&
                args.Contains("COLAB_CLI_ASSIGN_RETRIES=0") && !start.Environment.ContainsKey("WSLENV"),
                "structured WSL launch");
            Require(executable > 0 && args.Skip(executable + 1).Take(4).SequenceEqual(
                new[] { "--config", runner.Home + "/sessions.json", "--auth", "oauth2" }), "isolated OAuth");
            Require(args.Skip(executable + 5).SequenceEqual(ColabCli.Arguments(command, id, ColabAccelerator.T4)),
                "unexpected argument in invocation");
        }

        const string email = "user@example.invalid";
        const string who = "Auth provider: oauth2\r\nEmail:         user@example.invalid\r\n";
        Require(ColabCli.MatchesIdentity(who, email) && !ColabCli.MatchesIdentity(who, "other@example.invalid")
            && !ColabCli.MatchesIdentity(who + who, email) && !ColabCli.MatchesIdentity(who.Replace("oauth2", "adc"), email),
            "ambiguous identity or ADC");
        Require(ColabCli.ParseDevice("STUDIO_GPU=NVIDIA A100-SXM4-40GB, 39400") == new ColabDevice(ColabAccelerator.A100, 39400)
            && ColabCli.ParseDevice("STUDIO_GPU=Tesla T4, 14500") == new ColabDevice(ColabAccelerator.T4, 14500),
            "GPU probe");
        Refuses(() => ColabCli.ParseDevice("STUDIO_GPU=NVIDIA L4, 0"));
        Refuses(() => ColabCli.ParseDevice("STUDIO_GPU=Tesla T4, 12000\nTesla T4, 12000"));
        Refuses(() => ColabCli.ParseSessions(""));
        Refuses(() => ColabCli.ParseSessions("[a] x | Hardware: T4 | Shape: Standard | Variant: TPU"));
        Refuses(() => ColabCli.ParseSessions("[a] x | Hardware: T4 | Shape: Standard | Variant: GPU\n" +
            "[b] x | Hardware: T4 | Shape: Standard | Variant: GPU"));
        foreach (var fixture in fixtures.GetProperty("cases").EnumerateArray())
        {
            if (fixture.GetProperty("exitCode").GetInt32() == 0) continue;
            var command = fixture.GetProperty("command").GetString() switch
            {
                "sessions" => ColabCli.Command.Sessions,
                "new" => ColabCli.Command.New,
                _ => throw new InvalidDataException("Unexpected test command")
            };
            Require(ColabCli.ExitFailure(command, fixture.GetProperty("stderr").GetString()!).ToString() ==
                fixture.GetProperty("expected").GetString(), "CLI failure classification");
        }
        Console.WriteLine("PASS Colab offline transport, OAuth, private home, GPU diagnostics and command allowlist.");
    }
}
