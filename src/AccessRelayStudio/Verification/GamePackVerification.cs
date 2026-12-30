using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;

internal static class GamePackVerification
{
    internal static void Run()
    {
        string[] versions = ["legacy", "2.1.5", "2.2.0-beta.1", "2.2.0-beta.10", "2.2.0", "2.10.0"];
        Equal(true, versions.Reverse().Order(GamePackVersions.Order).SequenceEqual(versions));
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src/AccessRelayStudio/Verification/Fixtures/switch-pack/pack.json"))) root = root.Parent;
        if (root is null) throw new Exception("Cannot locate test pack fixtures.");
        var demo = GamePackDefinition.Read(Path.Combine(root.FullName, "src/AccessRelayStudio/Verification/Fixtures/switch-pack/pack.json"));
        if (demo.Manifest.VisionAdapter != "none") throw new Exception("Typed vision adapter identities changed.");
        string directory = Path.Combine(Path.GetTempPath(), "AccessRelay.Packs." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var library = new GamePackLibrary(Path.Combine(directory, "library"));
            var installed = library.Import(Path.Combine(demo.DirectoryPath, "pack.json"), CancellationToken.None);
            Equal(demo.ManifestSha256, installed.ManifestSha256);
            var inventory = library.Scan();
            Equal(1, inventory.Packs.Length); Equal(0, inventory.Errors.Length);
            Equal(installed.ManifestSha256, inventory.Packs.Single().ManifestSha256);
            Equal(installed.DirectoryPath, library.Import(Path.Combine(demo.DirectoryPath, "pack.json"), CancellationToken.None).DirectoryPath);
            var setup = installed.CreateProfile(new Dictionary<string, double> { ["press-ms"] = 40 });
            Equal(false, setup.ScriptsEnabled); Equal(1, setup.Bindings.Count); Equal("switch-demo", setup.GamePack!.Id);
            var store = new ProfileStore(Path.Combine(directory, "profiles")); store.Save(setup);
            Equal(6, JsonDocument.Parse(File.ReadAllBytes(Path.Combine(store.DirectoryPath, setup.Id.ToString("N") + ".json"))).RootElement.GetProperty("version").GetInt32());
            var restored = store.Load(setup.Id); Equal(40d, restored.GamePack!.Tuning["press-ms"]);
            VerifyInventoryRefresh(directory, demo, restored);
            var engine = new MacroEngine(); engine.Apply(restored); engine.SetEnabled(true); engine.Tick(default, PaddleButtons.None, true, 0);
            var pressed = default(ControllerState) with { Buttons = (ushort)ControlId.RightBumper };
            Equal((ushort)ControlId.A, engine.Tick(pressed, PaddleButtons.None, true, 10).Buttons);
            Equal((ushort)ControlId.A, engine.Tick(default, PaddleButtons.None, true, 49).Buttons);
            Equal((ushort)0, engine.Tick(default, PaddleButtons.None, true, 50).Buttons);
            var tuned = installed.Retune(restored, new Dictionary<string, double> { ["press-ms"] = 300 });
            Equal(restored.Id, tuned.Id); Equal(300d, tuned.LuaScripts.Values.Single().Tuning["press-ms"]);
            var edited = restored.WithLuaScript(restored.LuaScripts.Values.Single() with { Source = "wait(1)" });
            Expect<InvalidOperationException>(() => installed.Retune(edited, new Dictionary<string, double>()));
            Expect<InvalidDataException>(() => installed.Retune(LegacyProfiles.CreateDefault(), new Dictionary<string, double>()));
            Expect<InvalidDataException>(() => installed.CreateProfile(new Dictionary<string, double> { ["press-ms"] = 41 }));
            Expect<InvalidDataException>(() => installed.CreateProfile(new Dictionary<string, double> { ["unknown"] = 40 }));
            var script = installed.Manifest.Assets.Single();
            var candidates = new[]
            {
                demo.Manifest with { ApiVersion = 999 }, demo.Manifest with { SchemaVersion = 2 },
                demo.Manifest with { VisionAdapter = "custom-native-dll" }, demo.Manifest with { Id = "../escape" },
                demo.Manifest with { Assets = [script with { Path = "scripts/../escape.lua" }] },
                demo.Manifest with { Assets = [script with { Path = "scripts/code.dll" }] },
                demo.Manifest with { Assets = [script with { Path = "scripts/c:\\escape.lua" }] },
                demo.Manifest with { Assets = [script with { Path = "scripts/con.lua" }] },
                demo.Manifest with { Assets = [script with { Bytes = 1000000 }] },
                demo.Manifest with { Assets = [script, script] },
                demo.Manifest with { Bindings = [demo.Manifest.Bindings[0], demo.Manifest.Bindings[0]] },
                demo.Manifest with { Tuning = [demo.Manifest.Tuning[0] with { Default = double.NaN }] },
                demo.Manifest with { Presets = [new("Invalid", ImmutableDictionary<string, double>.Empty.Add("press-ms", 42))] }
            };
            foreach (var candidate in candidates) Expect<InvalidDataException>(candidate.Validate);
            // Multi-module add-ons can ship up to 128 uniquely named checked resources.
            var runtimeAsset = new GamePackAsset("runtime/test.dll", GamePackAssetKind.Runtime, 16, new string('a', 64));
            var baseService = new GamePackManifest
            {
                SchemaVersion = 2, ApiVersion = 2, Id = "asset-limit-check", Version = "1.0.0",
                Name = "Asset limit check", Description = "Verifies the 128-resource cap.", License = "0BSD",
                Runtime = new("runtime/test.dll", "Test.Factory", "", "", "", ContractVersion: 26),
            };
            var fifty = baseService with { Assets = [runtimeAsset, .. Enumerable.Range(0, 49).Select(i => new GamePackAsset($"data/item-{i}.json", GamePackAssetKind.Data, 4, new string('b', 64)))] };
            fifty.Validate();
            var tooMany = baseService with { Assets = [runtimeAsset, .. Enumerable.Range(0, 128).Select(i => new GamePackAsset($"data/item-{i}.json", GamePackAssetKind.Data, 4, new string('b', 64)))] };
            Expect<InvalidDataException>(tooMany.Validate);
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            Expect<OperationCanceledException>(() => library.Import(Path.Combine(demo.DirectoryPath, "pack.json"), canceled.Token));
            Equal(false, Directory.EnumerateDirectories(Path.Combine(directory, "library"), ".import-*").Any());
            string modifiedRoot = Path.Combine(directory, "modified"); Directory.CreateDirectory(modifiedRoot); demo.CopyTo(modifiedRoot, CancellationToken.None);
            File.AppendAllText(Path.Combine(modifiedRoot, script.Path), "\n-- changed");
            Expect<InvalidDataException>(() => GamePackDefinition.Read(Path.Combine(modifiedRoot, "pack.json")));
            string mutable = Path.Combine(directory, "mutable"); Directory.CreateDirectory(mutable); demo.CopyTo(mutable, CancellationToken.None);
            var changed = demo.Manifest with { Description = "Same identity, changed metadata." };
            File.WriteAllText(Path.Combine(mutable, "pack.json"), JsonSerializer.Serialize(changed, GamePackDefinition.Json));
            Expect<InvalidDataException>(() => library.Import(Path.Combine(mutable, "pack.json"), CancellationToken.None));
            string linked = Path.Combine(directory, "linked"); Directory.CreateDirectory(linked); demo.CopyTo(linked, CancellationToken.None);
            string linkedScript = Path.Combine(linked, script.Path); File.Delete(linkedScript);
            try { File.CreateSymbolicLink(linkedScript, demo.ResourcePath(script)); Expect<InvalidDataException>(() => GamePackDefinition.Read(Path.Combine(linked, "pack.json"))); }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP OS symlink creation is not permitted on this Windows runner; traversal/resource tests still run."); }
            // Model metadata is integrity-bound and explicitly typed, never an opaque dynamic tensor dictionary.
            string modeled = Path.Combine(directory, "modeled"); Directory.CreateDirectory(Path.Combine(modeled, "models"));
            byte[] raw = [1, 2, 3]; File.WriteAllBytes(Path.Combine(modeled, "models/test.onnx"), raw);
            byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, modelFile = "test.onnx", modelSha256 = Convert.ToHexStringLower(SHA256.HashData(raw)), outputContract = "unsupported" });
            File.WriteAllBytes(Path.Combine(modeled, "models/manifest.json"), metadata);
            var modeledManifest = demo.Manifest with { VisionAdapter = "temporal-release-v1", Bindings = [], Tuning = [], Presets = [], Assets = [
                new("models/test.onnx", GamePackAssetKind.Model, raw.Length, Convert.ToHexStringLower(SHA256.HashData(raw))),
                new("models/manifest.json", GamePackAssetKind.VisionManifest, metadata.Length, Convert.ToHexStringLower(SHA256.HashData(metadata)))] };
            File.WriteAllText(Path.Combine(modeled, "pack.json"), JsonSerializer.Serialize(modeledManifest, GamePackDefinition.Json));
            Expect<InvalidDataException>(() => GamePackDefinition.Read(Path.Combine(modeled, "pack.json")));
            VerifyPrerequisites(demo);
        }
        finally { Directory.Delete(directory, true); }
    }
    private static void VerifyInventoryRefresh(string directory, GamePackDefinition original, StudioProfile pinned)
    {
        string root = Path.Combine(directory, "history");
        var library = new GamePackLibrary(root);
        Equal(true, library.Scan().Packs.IsEmpty);
        var old = library.Import(Path.Combine(original.DirectoryPath, "pack.json"), CancellationToken.None);
        for (int version = 1; version < 15; version++)
        {
            string folder = Path.Combine(root, "v" + version);
            Directory.CreateDirectory(folder);
            original.CopyTo(folder, CancellationToken.None);
            File.WriteAllBytes(Path.Combine(folder, "pack.json"), JsonSerializer.SerializeToUtf8Bytes(
                original.Manifest with { Version = "9.0." + version }, GamePackDefinition.Json));
        }
        Directory.CreateDirectory(Path.Combine(root, ".import-interrupted"));
        var first = library.Scan();
        Equal(15, first.Packs.Length); Equal(0, first.Errors.Length);
        var preferred = library.ScanPreferred();
        Equal("9.0.14", preferred.Packs.Single().Manifest.Version); Equal(14, preferred.Deferred.Length);
        var withPin = preferred.Resolve(default, pinned.GamePack);
        Equal(2, withPin.Packs.Length); Equal(13, withPin.Deferred.Length);
        Equal(true, withPin.Packs.Any(p => p.ManifestSha256 == pinned.GamePack!.ManifestSha256));
        Equal(15, withPin.Resolve(default).Packs.Length);
        var changedVersion = (old.Manifest.Id, "9.0.4");
        var targeted = library.Refresh(pinned.GamePack, changedVersion);
        Equal(3, targeted.Packs.Length); Equal(12, targeted.Deferred.Length);
        Equal(true, targeted.Packs.Any(p => p.Manifest.Version == "9.0.4"));
        Equal(true, targeted.Packs.Any(p => p.ManifestSha256 == old.ManifestSha256));
        Equal(true, targeted.Packs.Any(p => p.Manifest.Version == "9.0.14"));
        Equal(15, targeted.Resolve(default).Packs.Length);
        Expect<OperationCanceledException>(() => library.Refresh(pinned.GamePack, changedVersion, new CancellationToken(true)));
        Expect<OperationCanceledException>(() => preferred.Resolve(new CancellationToken(true)));
        Expect<OperationCanceledException>(() => library.ScanPreferred(new CancellationToken(true)));
        Expect<OperationCanceledException>(() => library.Scan(new CancellationToken(true)));
        Expect<OperationCanceledException>(() => library.Import(original, new CancellationToken(true)));
        var exact = first.Packs.Single(p => p.ManifestSha256 == pinned.GamePack!.ManifestSha256);
        Equal(pinned.Id, exact.Retune(pinned, new Dictionary<string, double> { ["press-ms"] = 40 }).Id);
        string resource = old.ResourcePath(old.Manifest.Assets.Single());
        var timestamp = File.GetLastWriteTimeUtc(resource);
        byte[] bytes = File.ReadAllBytes(resource); bytes[^1] ^= 1;
        File.WriteAllBytes(resource, bytes); File.SetLastWriteTimeUtc(resource, timestamp);
        // The reimport path must recheck installed bytes even with the original timestamp.
        Expect<InvalidDataException>(() => library.Import(original, default));
        var changedIdentity = (old.Manifest.Id, old.Manifest.Version);
        var rejected = library.Refresh(null, changedIdentity);
        Equal(1, rejected.Errors.Length);
        Equal(false, rejected.Packs.Any(p => p.ManifestSha256 == old.ManifestSha256));
        var badPin = library.Refresh(pinned.GamePack, changedVersion);
        Equal(1, badPin.Errors.Length); Equal(2, badPin.Packs.Length);
        var checkedHistory = preferred.Resolve(default);
        Equal(14, checkedHistory.Packs.Length); Equal(1, checkedHistory.Errors.Length);
        Equal(false, checkedHistory.Packs.Any(p => p.ManifestSha256 == old.ManifestSha256));
        var refresh = Task.WhenAll(Task.Run(library.Scan), Task.Run(library.Scan)).GetAwaiter().GetResult();
        foreach (var snapshot in refresh)
        {
            Equal(14, snapshot.Packs.Length); Equal(1, snapshot.Errors.Length);
            Equal(false, snapshot.Packs.Any(p => p.ManifestSha256 == old.ManifestSha256));
        }
        Equal(15, first.Packs.Length); Equal(0, first.Errors.Length);
        Expect<InvalidDataException>(() => exact.CreateProfile(ImmutableDictionary<string, double>.Empty));
        File.Delete(resource);
        Equal(1, library.Scan().Errors.Length);
        var latest = preferred.Packs.Single();
        File.Delete(latest.ResourcePath(latest.Manifest.Assets.Single()));
        var fallback = library.ScanPreferred();
        Equal("9.0.13", fallback.Packs.Single().Manifest.Version); Equal(1, fallback.Errors.Length);
        Equal(2, fallback.Resolve(default).Errors.Length);
        Directory.Move(latest.DirectoryPath, Path.Combine(root, ".removed"));
        var removed = library.Refresh(null, (latest.Manifest.Id, latest.Manifest.Version));
        Equal(0, removed.Errors.Length); Equal("9.0.13", removed.Packs.Single().Manifest.Version);
        Equal(13, removed.Deferred.Length);
        Equal(1, removed.Resolve(default).Errors.Length);

        // Regression: libraries with > 128 historical version folders must still discover alphabetically-last packs.
        string largeRoot = Path.Combine(root, "large-library");
        Directory.CreateDirectory(largeRoot);
        for (int i = 0; i < 135; i++)
        {
            string folder = Path.Combine(largeRoot, $"a-pack@1.0.{i}");
            Directory.CreateDirectory(folder);
            original.CopyTo(folder, CancellationToken.None);
            File.WriteAllBytes(Path.Combine(folder, "pack.json"), JsonSerializer.SerializeToUtf8Bytes(
                original.Manifest with { Id = "a-pack", Version = $"1.0.{i}" }, GamePackDefinition.Json));
        }
        string zFolder = Path.Combine(largeRoot, "z-pack@1.0.2");
        Directory.CreateDirectory(zFolder);
        original.CopyTo(zFolder, CancellationToken.None);
        File.WriteAllBytes(Path.Combine(zFolder, "pack.json"), JsonSerializer.SerializeToUtf8Bytes(
            original.Manifest with { Id = "z-pack", Version = "1.0.2" }, GamePackDefinition.Json));
        var zInstalled = GamePackDefinition.Read(Path.Combine(zFolder, "pack.json"));
        var largeLibrary = new GamePackLibrary(largeRoot);
        var refreshedLarge = largeLibrary.Refresh(null, (zInstalled.Manifest.Id, zInstalled.Manifest.Version));
        Equal(0, refreshedLarge.Errors.Length);
        Equal(true, refreshedLarge.Packs.Any(p => p.Manifest.Id == "z-pack" && p.Manifest.Version == "1.0.2" && p.ManifestSha256 == zInstalled.ManifestSha256));
    }

    private static void VerifyPrerequisites(GamePackDefinition demo)
    {
        Expect<InvalidDataException>(() => (demo.Manifest with { Prerequisites = [demo.Manifest.Id] }).Validate());
        Expect<InvalidDataException>(() => (demo.Manifest with { Prerequisites = ["dep-a", "dep-a"] }).Validate());
        Expect<InvalidDataException>(() => (demo.Manifest with { Prerequisites = ["../bad"] }).Validate());
        (demo.Manifest with { Prerequisites = ["dep-a", "dep-b"] }).Validate();

        MarketplaceEntry Entry(string id, string[]? prereqs = null) => new(
            id, id, "Desc", "Author", "1.0.0", "plugin", "0BSD",
            $"packages/{id}/1.0.0/pack.json", new string('a', 64), ["test"], Prerequisites: prereqs);
        var a = Entry("core-a");
        var b = Entry("core-b");
        var c = Entry("mid-c", ["core-b"]);
        var d = Entry("top-d", ["core-a", "mid-c"]);
        var catalog = new MarketplaceCatalog(1, [a, b, c, d]);
        catalog.Validate();
        var order = MarketplaceCatalog.ResolveInstallOrder(catalog.Entries, d).Select(e => e.Id).ToArray();
        Equal(true, order.SequenceEqual(["core-a", "core-b", "mid-c", "top-d"]));

        var cycA = Entry("cyc-a", ["cyc-b"]);
        var cycB = Entry("cyc-b", ["cyc-a"]);
        Expect<InvalidDataException>(() => MarketplaceCatalog.ResolveInstallOrder([cycA, cycB], cycA));
        Expect<InvalidDataException>(() => MarketplaceCatalog.ResolveInstallOrder([d], d));
        Expect<InvalidDataException>(() => new MarketplaceCatalog(1, [Entry("self", ["self"])]).Validate());
        Expect<InvalidDataException>(() => new MarketplaceCatalog(1, [Entry("dup", ["core-a", "core-a"])]).Validate());
        Expect<InvalidDataException>(() => new MarketplaceCatalog(1, [new("theme-x", "Theme", "Desc", "Author", "1.0.0", "theme", "0BSD",
            "packages/theme-x/1.0.0/pack.json", new string('b', 64), [], Prerequisites: ["core-a"])]).Validate());
    }

    private static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}; got {actual}."); }
    private static void Expect<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }
}
