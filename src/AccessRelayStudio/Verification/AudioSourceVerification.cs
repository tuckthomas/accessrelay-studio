using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;

/// <summary>Checks add-ons that supply audio. This program's own assembly stands in for an installed one.</summary>
internal static class AudioSourceVerification
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "AccessRelay-audio-source-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            Rules();
            Load(Path.Combine(root, "library"), Path.Combine(root, "data"));
            FilesAsync(Path.Combine(root, "files")).GetAwaiter().GetResult();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        Console.WriteLine("SUCCESS add-ons that supply audio.");
    }

    /// <summary>Loads a built package the way Studio does. Nothing is set up or fetched.</summary>
    internal static void CheckPackage(string manifest)
    {
        string root = Path.Combine(Path.GetTempPath(), "AccessRelay-audio-source-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pack = new GamePackLibrary(Path.Combine(root, "library")).Import(Path.GetFullPath(manifest), default);
            var loader = new InstalledGamePlugins(Path.Combine(root, "library"), part => Path.Combine(root, "data", part));
            loader.Reload();
            Check(loader.Errors.Length == 0, string.Join("\n", loader.Errors));
            Check(loader.Plugins.Count == 0 && loader.AudioSources is [var source] && source.Id == pack.Manifest.Id
                && new[] { source.Form.Label, source.Form.Placeholder, source.Form.Hint }.All(text => !string.IsNullOrWhiteSpace(text)), "The package did not load as an audio source.");
            Check(!Directory.Exists(Path.Combine(root, "data")), "Loading the add-on wrote files before the user chose to set it up.");
            Console.WriteLine($"SUCCESS {pack.Manifest.Name} {pack.Manifest.Version} loads and supplies audio.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static void Rules()
    {
        Manifest("1.0.0", [1]).Validate();
        var valid = Manifest("1.0.0", [1]);
        var runtime = valid.Runtime!;
        foreach (var (reason, manifest) in new (string, GamePackManifest)[]
        {
            ("an older contract", valid with { Runtime = runtime with { ContractVersion = 20 } }),
            ("a game's interface", valid with { Runtime = runtime with { UiEntry = "ui/index.js" } }),
            ("a missing field", valid with { Runtime = runtime with { TrainingEntry = null! } }),
            ("a missing assembly", valid with { Runtime = runtime with { Assembly = "runtime/other.dll" } }),
            ("a script", valid with { Assets = [.. valid.Assets, new("scripts/a.lua", GamePackAssetKind.Lua, 1, new string('0', 64))] }),
            ("a game without its resources", valid with { GameId = "example" })
        })
            Check(Throws<InvalidDataException>(manifest.Validate) is not null, "A package was accepted with " + reason + ".");
        Check(Throws<InvalidDataException>((valid with { Runtime = runtime with { ContractVersion = 99 } }).Validate)!.Message.Contains("Update Studio in Settings"), "A newer add-on was not explained.");
    }

    private static void Load(string library, string data)
    {
        byte[] assembly = File.ReadAllBytes(typeof(AudioSourceVerification).Assembly.Location);
        Write("1.0.0", assembly);
        Write("1.1.0", assembly);
        var loader = new InstalledGamePlugins(library, part => Path.Combine(data, part));
        var packs = new GamePackLibrary(library);
        loader.Activate(packs.ScanPreferred());
        Check(loader.Errors.Length == 0, string.Join("\n", loader.Errors));
        Check(loader.AudioSources is [{ Id: "example-audio" }] && loader.Plugins.Count == 0 && loader.ControllerAdapters.Count == 0, "The add-on did not load, or was treated as a game.");
        var source = loader.AudioSources[0];
        Check(source.GetType().Assembly != typeof(AudioSourceVerification).Assembly, "The packaged copy was not used.");
        Check(source.Form.Hint == Path.Combine(data, "Plugins", "example-audio"), "The add-on got the wrong data folder.");
        var newest = packs.Scan().Packs.Single(pack => pack.Manifest.Version == "1.1.0");
        Check(loader.IsActive(newest.ManifestSha256), "The newest version was not used.");
        loader.Verify(newest);
        loader.Reload();
        Check(ReferenceEquals(source, loader.AudioSources.Single()), "A refresh replaced the add-on in use.");

        Write("1.2.0", assembly, nameof(AudioSourceVerification));
        loader.Reload();
        Check(loader.Errors.Length == 1 && loader.AudioSources.Count == 0, "A broken entry point was accepted.");
        Directory.Delete(Path.Combine(library, "1.2.0"), recursive: true);
        Directory.Delete(Path.Combine(library, "1.1.0"), recursive: true);
        Directory.Delete(Path.Combine(library, "1.0.0"), recursive: true);
        loader.Reload();
        Check(loader.Errors.Length == 0 && loader.AudioSources.Count == 0, "A removed add-on stayed available.");

        void Write(string version, byte[] bytes, string factory = nameof(ExampleAudioFactory))
        {
            string folder = Path.Combine(library, version);
            Directory.CreateDirectory(Path.Combine(folder, "runtime"));
            File.WriteAllBytes(Path.Combine(folder, "runtime", "example.dll"), bytes);
            File.WriteAllBytes(Path.Combine(folder, "pack.json"), JsonSerializer.SerializeToUtf8Bytes(Manifest(version, bytes, factory), GamePackDefinition.Json));
        }
    }

    private static async Task FilesAsync(string root)
    {
        string abandoned = Path.Combine(root, "abandoned"), recent = Path.Combine(root, "recent");
        Directory.CreateDirectory(abandoned); Directory.CreateDirectory(recent);
        Directory.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddDays(-2));
        var files = new AudioSourceFiles(root);
        Check(!Directory.Exists(abandoned) && Directory.Exists(recent), "The wrong old files were removed.");
        Directory.Delete(recent);

        var source = new ExampleAudio("");
        var clip = await files.FetchAsync(source, "good", Hour, _ => { }, default);
        Check(File.ReadAllText(clip.Path) == "audio" && clip.Title == new string('x', 79) && clip.Duration == TimeSpan.FromSeconds(90), "The audio was not returned with a usable name.");
        string chosen = root + "-chosen.wav";
        File.WriteAllText(chosen, "mine");
        try
        {
            files.Discard(chosen); files.Discard(null);
            Check(File.Exists(chosen) && File.Exists(clip.Path), "A file the user chose was treated as supplied.");
            Check(await ThrowsAsync<InvalidDataException>(() => files.FetchAsync(new ExampleAudio("") { Outside = chosen }, "outside", Hour, _ => { }, default)) is not null
                && File.Exists(chosen), "A file outside the add-on's folder was accepted.");
        }
        finally { File.Delete(chosen); }
        files.Discard(clip.Path);
        Check(Empty(), "The audio was not deleted.");
        Check(await ThrowsAsync<InvalidDataException>(() => files.FetchAsync(source, "missing", Hour, _ => { }, default)) is not null && Empty(), "A missing file was accepted.");
        Check(await ThrowsAsync<NotSupportedException>(() => files.FetchAsync(source, "failed", Hour, _ => { }, default)) is not null && Empty(), "A failed request left files behind.");
        using var stop = new CancellationTokenSource();
        Check(await ThrowsAsync<OperationCanceledException>(() => files.FetchAsync(source, "good", Hour, _ => stop.Cancel(), stop.Token)) is not null && Empty(), "A cancelled request left files behind.");

        bool Empty() => !Directory.EnumerateFileSystemEntries(root).Any();
    }

    private static GamePackManifest Manifest(string version, byte[] assembly, string factory = nameof(ExampleAudioFactory)) => new()
    {
        SchemaVersion = 2, ApiVersion = 2, Id = "example-audio", Version = version, Name = "Example", Description = "Example", License = "0BSD",
        Runtime = new("runtime/example.dll", factory, "", "", "", 21),
        Assets = [new("runtime/example.dll", GamePackAssetKind.Runtime, assembly.Length, Convert.ToHexStringLower(SHA256.HashData(assembly)))]
    };

    private static T? Throws<T>(Action action) where T : Exception
    {
        try { action(); return null; }
        catch (T error) { return error; }
    }

    private static async Task<T?> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return null; }
        catch (T error) { return error; }
    }
}

public sealed class ExampleAudioFactory : IAudioSourceFactory
{
    public IAudioSourcePlugin Create(AudioSourceContext context) => new ExampleAudio(context.DataDirectory);
}

public sealed class ExampleAudio(string data) : IAudioSourcePlugin
{
    public string? Outside { get; init; }
    public string Id => "example-audio";
    public AudioSourceForm Form => new("Example", "example", data);
    public AudioSourceSetup? Setup => null;
    public string Key(string input) => input;
    public Task SetUpAsync(Action<string> status, CancellationToken cancellation) => Task.CompletedTask;

    public Task<AudioSourceClip> FetchAsync(string key, string folder, TimeSpan longest, Action<string> status, CancellationToken cancellation)
    {
        string path = Outside ?? Path.Combine(folder, "audio.m4a");
        if (key is "good" or "failed") File.WriteAllText(path, "audio");
        if (key == "failed") throw new NotSupportedException();
        status("Working…");
        return Task.FromResult(new AudioSourceClip(path, "\n" + new string('x', 79) + "😀", TimeSpan.FromSeconds(90)));
    }
}
