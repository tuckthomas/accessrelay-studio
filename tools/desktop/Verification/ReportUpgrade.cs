using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

// Run the actual storage code from two trusted releases against the verifier's
// private temp directory. Neither app is started. There is no mail handler.
internal static class ReportUpgrade
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // The desktop module initializer needs its own Windows Runtime projection.
    // Keep equal assembly names separate, sharing the verifier's .NET types.
    private sealed class Release(string folder) : AssemblyLoadContext(isCollectible: false)
    {
        internal Assembly ReadAssembly(string name)
        {
            using var stream = File.OpenRead(Path.Combine(folder, name + ".dll"));
            return LoadFromStream(stream);
        }

        protected override Assembly? Load(AssemblyName name) =>
            name.Name is "WinRT.Runtime" or "Microsoft.Windows.SDK.NET" or "Microsoft.WinUI"
                ? ReadAssembly(name.Name) : null;
    }

    private static object Create(Assembly build, string name, object input) =>
        build.GetType("EliteScriptStudio.Diagnostics." + name, throwOnError: true)!
            .GetConstructors(Flags).Single().Invoke([input]);
    private static object? Call(object instance, string name, params object[] args) =>
        instance.GetType().GetMethod(name, Flags)!.Invoke(instance, args);
    private static object Read(object instance, string name) =>
        instance.GetType().GetProperty(name, Flags)!.GetValue(instance) ?? throw new InvalidDataException(name);
    private static string Json(object instance, string name) => (string)Call(Read(instance, name), "Encode")!;

    private static async Task<object> CollectAsync(object session, string kind)
    {
        var pending = (Task)Call(session, "CollectAsync", kind, CancellationToken.None)!;
        await pending;
        return Read(pending, "Result");
    }

    internal static async Task VerifyAsync(string previous, string current, string root)
    {
        static byte[] NativeRuntime(string folder)
        {
            using var file = File.OpenRead(Path.Combine(folder, "Microsoft.WindowsAppRuntime.dll"));
            return SHA256.HashData(file);
        }
        if (!NativeRuntime(previous).SequenceEqual(NativeRuntime(current)))
            throw new InvalidDataException("Use releases with the same native Windows App Runtime in this single-process check.");
        string? path = Environment.GetEnvironmentVariable("PATH");
        string folder = Path.GetFullPath(current);
        if (folder.Contains(Path.PathSeparator)) throw new InvalidDataException("Invalid runtime directory.");
        try
        {
            Environment.SetEnvironmentVariable("PATH", folder + Path.PathSeparator + path);
            await CheckReportsAsync(previous, current, root);
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
    }

    private static async Task CheckReportsAsync(string previous, string current, string root)
    {
        var before = new Release(previous).ReadAssembly("AccessRelayStudio");
        var after = new Release(current).ReadAssembly("AccessRelayStudio");
        if (before.ManifestModule.ModuleVersionId == after.ManifestModule.ModuleVersionId || Directory.Exists(root))
            throw new InvalidOperationException("Use separate releases and a fresh profile.");
        var legacy = Create(before, "DiagnosticStore", root);
        var store = Create(after, "DiagnosticStore", root);
        Func<int[]> noBrowsers = () => [];
        var first = Create(before, "DiagnosticSession", noBrowsers);
        Call(legacy, "Enable", true);
        Call(legacy, "Keep", await CollectAsync(first, "performance"));
        Call(first, "Failure", "renderer");
        Call(legacy, "Keep", await CollectAsync(first, "failure"));
        var saved = Call(legacy, "Read")!;
        var performance = Json(saved, "Performance");
        var failure = Json(saved, "Failure");
        var restored = Call(store, "Read")!;
        if (Read(restored, "Enabled") is not true || Json(restored, "Performance") != performance || Json(restored, "Failure") != failure)
            throw new InvalidDataException("The upgraded app changed a previously retained report.");

        var next = Create(after, "DiagnosticSession", noBrowsers);
        Call(next, "PlaybackInterrupted", "channelSend");
        var interrupted = await CollectAsync(next, "failure");
        Call(store, "Keep", interrupted);
        var updated = Call(store, "Read")!;
        using var report = JsonDocument.Parse(Json(updated, "Failure"));
        var data = report.RootElement;
        if (Json(updated, "Performance") != performance || data.GetProperty("schema").GetInt32() != 2 ||
            data.GetProperty("interfaceFailures").GetInt32() != 0 ||
            data.GetProperty("playback").GetProperty("interruptions").GetInt32() != 1 ||
            data.GetProperty("playback").GetProperty("lastInterruption").GetString() != "channelSend")
            throw new InvalidDataException("Unexpected retained data after playback loss.");

        Call(store, "Enable", false);
        Call(store, "Keep", interrupted);
        if (Read(Call(store, "Read")!, "Enabled") is not false || Directory.EnumerateFiles(root).Any())
            throw new InvalidDataException("Opt-out did not clear the upgraded profile.");
        Console.WriteLine("PASS Both releases preserved the original reports. Playback loss updated only the failure. Opt-out removed storage.");
    }
}
