using AccessRelayStudio.Core;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

internal static class SharedPoseVerification
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed class Catalog : HttpMessageHandler
    {
        internal readonly Dictionary<string, byte[]> Files = [];
        internal int ModelRequests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsoluteUri;
            if (path.EndsWith("/pose.onnx")) ModelRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Files[path]) });
        }
    }

    internal static Task Run(params string[] manifests) => Verify(false, manifests);

    internal static Task VerifyExperimental(string[] manifests)
    {
        if (manifests.Length == 0) throw new ArgumentException("Supply the Experimental vision package manifests.");
        return Verify(true, manifests);
    }

    private static async Task Verify(bool experimental, string[] manifests)
    {
        string temp = Directory.CreateTempSubdirectory("AccessRelay.SharedPose.").FullName;
        try
        {
            var catalog = new Catalog();
            using var http = new HttpClient(catalog);
            var client = new MarketplaceClient(http);
            string root = Path.Combine(temp, "library");
            var library = new GamePackLibrary(root);
            byte[] model = [1, 2, 3, 4];
            var pose = new GamePackAsset(SharedPoseStore.AssetPath, GamePackAssetKind.CaptureModel, model.Length, Hash(model)) { Shared = true };
            string url = MarketplaceClient.ContentUrl + "packages/.shared/vision/" + pose.Sha256 + "/pose.onnx";
            catalog.Files[new Uri(url).AbsoluteUri] = model;
            async Task<GamePackDefinition> Install(string id)
            {
                string prefix = $"packages/{id}/1.0.0/";
                GamePackAsset Add(string path, GamePackAssetKind kind)
                {
                    byte[] content = [9, 8, 7];
                    catalog.Files[new Uri(MarketplaceClient.ContentUrl + prefix + path).AbsoluteUri] = content;
                    return new(path, kind, content.Length, Hash(content));
                }
                var manifest = new GamePackManifest
                {
                    Id = id, Name = id, Version = "1.0.0", GameId = id, Description = "Test", License = "test",
                    SchemaVersion = 2, ApiVersion = 2,
                    Runtime = new("runtime/fixture.dll", "Fixture.Factory", "ui/index.js", "training/check.py", "capture-models", 32),
                    Assets = [Add("runtime/fixture.dll", GamePackAssetKind.Runtime), Add("ui/index.js", GamePackAssetKind.Ui),
                              Add("training/check.py", GamePackAssetKind.Workflow), pose]
                };
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(manifest, GamePackDefinition.Json);
                string path = prefix + "pack.json";
                catalog.Files[new Uri(MarketplaceClient.ContentUrl + path).AbsoluteUri] = json;
                var entry = new MarketplaceEntry(id, id, "Test", "Test", "1.0.0", "plugin", "test", path, Hash(json), [], id, true);
                string staging = Path.Combine(root, ".download-" + Guid.NewGuid().ToString("N"));
                return library.Import(await client.DownloadPackAsync(entry, staging, default), default);
            }

            var first = await Install("alpha");
            var second = await Install("beta");
            string shared = first.ResourcePath(pose);
            Check(catalog.ModelRequests == 1 && shared == second.ResourcePath(pose) &&
                Directory.GetFiles(root, "pose.onnx", SearchOption.AllDirectories).Length == 1,
                "Two games fetched or stored more than one model.");
            Check(SharedPoseStore.ForInference(Path.Combine(second.DirectoryPath, "capture-models"), pose.Sha256) == shared,
                "Model resolution used a private path.");
            void Reject(GamePackAsset asset)
            {
                var changed = first.Manifest with { Assets = [.. first.Manifest.Assets.Where(a => !a.Shared), asset] };
                try { changed.Validate(); throw new Exception("Accepted an invalid shared asset."); }
                catch (InvalidDataException) { }
            }
            Reject(pose with { Path = "capture-models/other.onnx" });
            Reject(pose with { Path = "data/example.json", Kind = GamePackAssetKind.Data });
            Reject(pose with { Sha256 = "../unsafe" });
            Reject(pose with { Shared = false });
            await library.UninstallAsync(first, null, _ => { }, default);
            Check(File.Exists(shared) && library.Scan().Packs.Single().Manifest.Id == "beta", "Uninstall broke another game.");
            File.WriteAllBytes(shared, [4, 3, 2, 1]);
            Check(library.Scan().Errors.Length == 1, "A subsequent scan accepted a tampered dependency.");
            catalog.Files[new Uri(url).AbsoluteUri] = [3, 4, 1, 2];
            try { await Install("gamma"); throw new Exception("Accepted a corrupt download."); }
            catch (InvalidDataException) { }
            catalog.Files[new Uri(url).AbsoluteUri] = model;
            await Install("gamma");
            Check(catalog.ModelRequests == 3 && library.Scan().Errors.IsEmpty && File.ReadAllBytes(shared).SequenceEqual(model),
                "The shared store did not recover from corruption.");
            Console.WriteLine("PASS one model download, shared storage, isolated uninstall, tamper detection and verified repair.");
            await RunObjects(http, catalog, client, Path.Combine(temp, "objects"));

            if (manifests.Length == 0) return;
            string real = Path.Combine(temp, "installed");
            var packages = new GamePackLibrary(real);
            foreach (string path in manifests) packages.Import(Path.GetFullPath(path), default);
            var loader = new InstalledGamePlugins(real, id => Path.Combine(temp, "profiles", id));
            var installed = loader.Reload();
            Check(loader.Errors.Length == 0 && loader.Plugins.Count == manifests.Length, string.Join(" ", loader.Errors));
            string file = Directory.GetFiles(real, "pose.onnx", SearchOption.AllDirectories).Single();
            string digest = Hash(File.ReadAllBytes(file));
            int consumers = 0, policies = 0;
            foreach (var pack in installed.Packs)
            {
                var plugin = loader.Plugins.Single(p => p.Id == pack.Manifest.GameId);
                if (experimental && pack.Manifest.Runtime!.Factory != NativeVisionRuntime.Entry)
                {
                    CheckPolicy(loader, plugin, pack);
                    policies++;
                }
                var asset = pack.Manifest.Assets.SingleOrDefault(a => a.Shared && a.Path == SharedPoseStore.AssetPath);
                if (asset is null)
                {
                    Check(experimental && plugin is not (IVisionMovementPlugin or IVisionAutopilotPlugin),
                        "Missing shared pose dependency.");
                    continue;
                }
                consumers++;
                Check(asset.Sha256 == digest && pack.ResourcePath(asset) == file &&
                    SharedPoseStore.ForInference(loader.ModelDirectory(pack.Manifest.GameId), digest) == file, "Inconsistent model location.");
            }
            foreach (var provider in loader.Plugins.OfType<IVisionMovementPlugin>())
                Check(loader.PoseDirectory(provider.MovementModels.PoseSha256) == Path.GetDirectoryName(file), "Missing movement model.");
            foreach (var provider in loader.Plugins.OfType<IVisionAutopilotPlugin>())
            {
                var models = provider.AutopilotModels;
                var directory = loader.CaptureModelsDirectory(models);
                Check(directory != null && SharedPoseStore.ForInference(directory, models.PoseSha256) == file &&
                    new[] { "hand.onnx", "text-rec.onnx", "text-det.onnx" }.All(name => File.Exists(Path.Combine(directory, name))),
                    "The pose dependency displaced game-specific models.");
            }
            Check(consumers > 0 && loader.PoseGames().Length == consumers, "Pose consumer inventory disagrees.");
            Console.WriteLine($"PASS {installed.Packs.Length} loaded implementations, {consumers} pose consumers, one pose file, game-specific assets intact.");
            if (experimental) Console.WriteLine($"PASS {policies} motion companions verified with missing, modified and restored files.");
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    // Exercise only the temporary import. A previously verified cache entry must
    // not hide a missing or changed package when starting a new session.
    private static void CheckPolicy(InstalledGamePlugins loader, IVisionGamePlugin plugin, GamePackDefinition pack)
    {
        var asset = pack.Manifest.Assets.Single(a => a.Path == $"runtime/{pack.Manifest.Id}-motion.dll");
        string path = pack.ResourcePath(asset);
        string backup = path + ".original";
        using (var image = loader.OpenPolicy(plugin))
            Check(image.Length == asset.Bytes, "Wrong motion companion length.");
        File.Move(path, backup);
        try
        {
            try { using var missing = loader.OpenPolicy(plugin); throw new Exception("Accepted missing motion companion."); }
            catch (FileNotFoundException) { }
            var changed = File.ReadAllBytes(backup);
            changed[^1] ^= 1;
            File.WriteAllBytes(path, changed);
            try { using var stale = loader.OpenPolicy(plugin); throw new Exception("Accepted changed motion companion."); }
            catch (InvalidDataException) { }
        }
        finally { File.Move(backup, path, overwrite: true); }
        using var restored = loader.OpenPolicy(plugin);
        restored.Position = 0; // OpenPolicy already hashed the file before returning the read lock.
        Check(Convert.ToHexStringLower(SHA256.HashData(restored)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase),
            "Motion companion did not recover.");
    }

    // The detector uses the same store as the pose model. Its rules are separate, so an older
    // contract or a missing manifest must never open the shared folder to other files.
    private static async Task RunObjects(HttpClient http, Catalog catalog, MarketplaceClient client, string root)
    {
        var library = new GamePackLibrary(root);
        byte[] half = [5, 6, 7], full = [8, 9, 10, 11], json = "{}"u8.ToArray();
        GamePackAsset Weights(string path, byte[] bytes)
        {
            var asset = new GamePackAsset(path, GamePackAssetKind.CaptureModel, bytes.Length, Hash(bytes)) { Shared = true };
            catalog.Files[new Uri($"{MarketplaceClient.ContentUrl}packages/.shared/vision/{asset.Sha256}/objects.onnx").AbsoluteUri] = bytes;
            return asset;
        }
        var fp16 = Weights(SharedPoseStore.ObjectsHalfPath, half);
        var fp32 = Weights(SharedPoseStore.ObjectsFullPath, full);
        async Task<GamePackDefinition> Install(string id)
        {
            string prefix = $"packages/{id}/1.0.0/";
            GamePackAsset Add(string path, GamePackAssetKind kind, byte[] content)
            {
                catalog.Files[new Uri(MarketplaceClient.ContentUrl + prefix + path).AbsoluteUri] = content;
                return new(path, kind, content.Length, Hash(content));
            }
            byte[] other = [9, 8, 7];
            var manifest = new GamePackManifest
            {
                Id = id, Name = id, Version = "1.0.0", GameId = id, Description = "Test", License = "test", SchemaVersion = 2, ApiVersion = 2,
                Runtime = new("runtime/fixture.dll", "Fixture.Factory", "ui/index.js", "training/check.py", "capture-models", 36),
                Assets = [Add("runtime/fixture.dll", GamePackAssetKind.Runtime, other), Add("ui/index.js", GamePackAssetKind.Ui, other),
                          Add("training/check.py", GamePackAssetKind.Workflow, other), Add(SharedPoseStore.ObjectsManifestPath, GamePackAssetKind.Data, json), fp16, fp32]
            };
            byte[] pack = JsonSerializer.SerializeToUtf8Bytes(manifest, GamePackDefinition.Json);
            catalog.Files[new Uri(MarketplaceClient.ContentUrl + prefix + "pack.json").AbsoluteUri] = pack;
            var entry = new MarketplaceEntry(id, id, "Test", "Test", "1.0.0", "plugin", "test", prefix + "pack.json", Hash(pack), [], id, true);
            return library.Import(await client.DownloadPackAsync(entry, Path.Combine(root, ".download-" + Guid.NewGuid().ToString("N")), default), default);
        }

        var first = await Install("delta");
        var second = await Install("epsilon");
        Check(Directory.GetFiles(root, "objects.onnx", SearchOption.AllDirectories).Length == 2 &&
            first.ResourcePath(fp16) == second.ResourcePath(fp16) && first.ResourcePath(fp16) != first.ResourcePath(fp32),
            "Two add-ons stored more than one copy of a detector.");
        void Reject(Func<GamePackManifest, GamePackManifest> change, string message)
        {
            try { change(first.Manifest).Validate(); }
            catch (InvalidDataException) { return; }
            throw new Exception(message);
        }
        first.Manifest.Validate();
        Reject(m => m with { Runtime = m.Runtime! with { ContractVersion = 35 } }, "Accepted a detector under an older contract.");
        Reject(m => m with { Assets = [.. m.Assets.Where(a => a.Path != SharedPoseStore.ObjectsManifestPath)] }, "Accepted detector weights without a manifest.");
        Reject(m => m with { Assets = [.. m.Assets.Select(a => a.Path == SharedPoseStore.ObjectsHalfPath ? a with { Shared = false } : a)] },
            "Accepted a private copy of the detector.");
        Reject(m => m with { Assets = [.. m.Assets, fp16 with { Path = "capture-models/objects-int8.onnx" }] }, "Accepted an unknown shared detector file.");
        await library.UninstallAsync(first, null, _ => { }, default);
        Check(File.ReadAllBytes(second.ResourcePath(fp16)).SequenceEqual(half) && File.ReadAllBytes(second.ResourcePath(fp32)).SequenceEqual(full),
            "Removing one add-on removed another add-on's detector.");
        Console.WriteLine("PASS shared detector weights: one copy, contract 36, manifest required, isolated uninstall.");
    }
}
