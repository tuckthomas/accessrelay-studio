using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using static Program;

namespace AccessRelayStudio.UpdateChecks
{
    // This assembly doubles as the add-on, so the real loader runs without any game's code.
    public sealed class NeutralFactory : IGamePluginFactory
    {
        public IVisionGamePlugin Create(GamePluginContext context) => new NeutralPlugin(context.PackageDirectory);
    }

    internal sealed class NeutralPlugin(string directory) : IVisionGamePlugin
    {
        public string Id => "neutral";
        public string Name => directory;
        public string OutputContract => "temporal-release-v1";
        public string TrainingWorkflowFile => "Train.py";
        public IReadOnlyList<string> CameraViews => [];
        public IReadOnlyList<IVisionCaptureProfile> Profiles => [];
        public IVisionCaptureProfile? SelectedProfile => null;
        public void SelectProfile(Guid id) => throw new NotSupportedException();
        public IVisionCaptureProfile SaveProfile(JsonElement profile, string expectedFingerprint) => throw new NotSupportedException();
        public IVisionCaptureProfile DuplicateProfile(Guid id, string name) => throw new NotSupportedException();
        public void DeleteProfile(Guid id) => throw new NotSupportedException();
    }
}

// A local build is already in the library. Studio must switch when idle, and never lose a working add-on.
internal sealed class LocalAddOnChecks(GamePackLibrary library) : IMarketplaceInstallation
{
    private GamePackInventory _inventory = new([], []);
    private bool _editing;
    public GamePackDefinition? InstalledMarketplacePack(string id) => throw new NotSupportedException();
    public Task UninstallMarketplacePackAsync(GamePackDefinition pack, InstalledGamePlugins plugins, Action? requireIdle,
        CancellationToken cancellation) => throw new NotSupportedException();
    public Task ImportMarketplacePackAsync(string path, MarketplaceEntry entry, InstalledGamePlugins plugins, Action? requireIdle,
        CancellationToken cancellation) => throw new NotSupportedException();
    public bool HasMarketplacePack(string id, string version, string hash) =>
        _inventory.Packs.Any(p => p.Manifest.Id == id && p.Manifest.Version == version && p.ManifestSha256 == hash);
    // Same contract as the controller: return without a change while something is being edited.
    public async Task RefreshInstalledPacksAsync(InstalledGamePlugins plugins, Action? requireIdle, CancellationToken cancellation,
        (string Id, string Version)? changed)
    {
        if (_editing) return;
        requireIdle?.Invoke();
        var found = await Task.Run(() => library.Refresh(null, changed, cancellation), cancellation);
        _inventory = plugins.Activate(found);
    }

    internal static async Task RunAsync(string root)
    {
        string directory = Path.Combine(root, "local-add-ons");
        LocalAddOnRequest Build(string version, string factory = "AccessRelayStudio.UpdateChecks.NeutralFactory", int contract = 1)
        {
            string folder = Path.Combine(directory, "neutral@" + version);
            GamePackAsset Add(string path, GamePackAssetKind kind, byte[] data)
            {
                string file = Path.Combine(folder, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
                return new(path, kind, data.Length, Convert.ToHexStringLower(SHA256.HashData(data)));
            }
            var manifest = new GamePackManifest
            {
                SchemaVersion = 2, ApiVersion = 2, Id = "neutral", Version = version, Name = "Neutral", Description = "Test", License = "0BSD",
                GameId = "neutral", TrainingAdapter = "neutral-v1", VisionAdapter = "temporal-release-v1",
                Runtime = new("runtime/neutral.dll", factory, "ui/index.js", "training/Train.py", "capture-models", contract),
                Assets = [Add("runtime/neutral.dll", GamePackAssetKind.Runtime, File.ReadAllBytes(typeof(LocalAddOnChecks).Assembly.Location)),
                    Add("ui/index.js", GamePackAssetKind.Ui, "export {}"u8.ToArray()), Add("training/Train.py", GamePackAssetKind.Workflow, "pass"u8.ToArray())]
            };
            byte[] raw = JsonSerializer.SerializeToUtf8Bytes(manifest, GamePackDefinition.Json);
            File.WriteAllBytes(Path.Combine(folder, "pack.json"), raw);
            return new("neutral", version, Convert.ToHexStringLower(SHA256.HashData(raw)));
        }

        var library = new GamePackLibrary(directory);
        var store = new LocalAddOnChecks(library);
        var plugins = new InstalledGamePlugins(directory, component => Path.Combine(root, component));
        bool playing = false;
        int changes = 0;
        var ticks = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        using var stop = new CancellationTokenSource();
        var updates = new LocalAddOnUpdates(directory, store, plugins,
            () => { if (playing) throw new InvalidOperationException("Stop playback first."); }, () => changes++, stop.Token,
            async (_, cancellation) => await ticks.Reader.ReadAsync(cancellation));
        async Task Idle(Func<bool> done)
        {
            for (int i = 0; i < 200 && !done(); i++) { ticks.Writer.TryWrite(true); await Task.Delay(20); }
            Require(done(), "A waiting add-on never switched.");
        }

        var first = Build("1.0.0");
        Require((await updates.ApplyAsync(first)).State == "updated" && plugins.Plugins.Count == 0, "Add-ons loaded before Studio asked for them.");
        plugins.Activate(library.ScanPreferred());
        var original = plugins.Plugins.Single();

        var second = Build("1.0.0.1");
        Require((await updates.ApplyAsync(second)).State == "updated" && plugins.IsActive(second.ManifestSha256) && changes == 1
            && !ReferenceEquals(original, plugins.Plugins.Single()), "An idle Studio did not switch.");
        Require((await updates.ApplyAsync(second)).State == "updated", "Repeating an update failed.");

        var working = plugins.Plugins.Single();
        foreach (var (broken, text) in new[] { (Build("1.0.0.2", "Missing.Factory"), "Missing.Factory"), (Build("1.0.0.3", contract: 9999), "contract 9999") })
        {
            var reply = await updates.ApplyAsync(broken);
            Require(reply.State == "failed" && reply.Message.Contains(text) && ReferenceEquals(working, plugins.Plugins.Single()),
                "A build that cannot load replaced the working add-on: " + reply.Message);
            Directory.Delete(Path.Combine(directory, "neutral@" + broken.Version), recursive: true);
        }
        Require((await updates.ApplyAsync(second with { ManifestSha256 = new string('0', 64) })).State == "failed", "A different build was accepted.");
        Require((await updates.ApplyAsync(second with { Version = "../1" })).State == "failed", "A path was accepted as a version.");
        Require((await updates.ApplyAsync(first)).State == "failed" && plugins.IsActive(second.ManifestSha256), "An older version replaced a newer one.");

        playing = true;
        var third = Build("1.0.0.4");
        var fourth = Build("1.0.0.5");
        var waiting = await updates.ApplyAsync(third);
        Require(waiting is { State: "waiting", Message: "Stop playback first." } && plugins.IsActive(second.ManifestSha256), "The add-on changed during play.");
        Require((await updates.ApplyAsync(fourth)).State == "waiting", "A second build did not wait.");
        ticks.Writer.TryWrite(true);
        await Task.Delay(50);
        Require(plugins.IsActive(second.ManifestSha256), "The add-on changed before play ended.");
        store._editing = true;
        playing = false;
        ticks.Writer.TryWrite(true);
        await Task.Delay(50);
        Require(plugins.IsActive(second.ManifestSha256), "The add-on changed during an edit.");
        store._editing = false;
        await Idle(() => plugins.IsActive(fourth.ManifestSha256));

        string name = "AccessRelay.Test." + Guid.NewGuid().ToString("N");
        var server = LocalAddOnPipe.RunAsync(name, updates.ApplyAsync, stop.Token);
        async Task<string> Ask(string line)
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000);
            await client.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
            using var reader = new StreamReader(client);
            return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) ?? "";
        }
        var fifth = Build("1.0.0.6");
        Require((await Ask("not json")).Contains("\"failed\"") && (await Ask("{}")).Contains("\"failed\""), "The pipe accepted a malformed request.");
        Require((await Ask(JsonSerializer.Serialize(fifth, DesktopJson.Options))).Contains("\"updated\"") && plugins.IsActive(fifth.ManifestSha256),
            "The pipe did not apply an update.");
        stop.Cancel();
        await server.WaitAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine("PASS local add-on switch while open, waiting for idle, broken and older builds, and the local pipe.");
    }
}
