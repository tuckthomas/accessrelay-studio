using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using AccessRelayStudio.Core;

internal static class InstalledPluginVerification
{
    internal static void VerifyRefresh(string directory)
    {
        var library = new GamePackLibrary(Path.GetFullPath(directory));
        var reference = library.Scan();
        Check(reference.Packs.Length >= 3 && reference.Errors.IsEmpty, "Use a valid multi-version fixture.");
        var versions = reference.Packs.OrderByDescending(pack => pack.Manifest.Version, GamePackVersions.Order).ToArray();
        var newest = versions[0].Manifest;
        var prior = versions[1].Manifest;
        var oldest = versions[^1];
        var pin = new GamePackReference(oldest.Manifest.Id, oldest.Manifest.Version, oldest.ManifestSha256,
            ImmutableDictionary<string, double>.Empty);
        string[] Identity(GamePackInventory snapshot) => snapshot.Packs.Select(p => p.ManifestSha256).Order().ToArray();
        var expected = Identity(reference);
        for (int block = 0; block < 6; block++)
        {
            foreach (var full in new[] { block % 2 == 0, block % 2 != 0 })
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var snapshot = full ? library.Scan() : library.Refresh(null, (newest.Id, newest.Version));
                timer.Stop();
                Check(snapshot.Errors.IsEmpty && snapshot.Packs.Length == (full ? versions.Length : 1) &&
                    snapshot.Packs.Any(p => p.ManifestSha256 == versions[0].ManifestSha256), "Refresh selected the wrong implementation.");
                var hashed = snapshot.Packs.Sum(p => p.Manifest.Assets.Sum(a => (long)a.Bytes));
                Console.WriteLine(FormattableString.Invariant($"{block + 1},{(full ? "full" : "preferred")},{snapshot.Packs.Length},{snapshot.Deferred.Length},{hashed},{timer.Elapsed.TotalMilliseconds:F3}"));
            }
        }
        var renewed = library.Refresh(pin, (prior.Id, prior.Version));
        Check(renewed.Packs.Length == 3 && renewed.Deferred.Length == versions.Length - 3 &&
            Identity(renewed.Resolve(default)).SequenceEqual(expected), "Exact pin, updated version or history changed.");
        Console.WriteLine("PASS winners, changed version, exact pin and restored inventory");
    }

    internal static void Run(string manifest, string evidence, string? profileFile = null)
    {
        evidence = Path.GetFullPath(evidence); Directory.CreateDirectory(evidence);
        string library = Path.Combine(evidence, "installed-" + Guid.NewGuid().ToString("N"));
        var loader = new InstalledGamePlugins(library, component => Path.Combine(evidence, component));
        var empty = loader.Reload();
        Check(empty.Packs.IsEmpty && empty.Errors.IsEmpty && loader.Plugins.Count == 0, "An absent add-on exposed an implementation.");
        var imported = new GamePackLibrary(library).Import(Path.GetFullPath(manifest), CancellationToken.None);
        const int futureContract = GamePackManifest.MaximumRuntimeContract + 1;
        var future = imported.Manifest with { Runtime = imported.Manifest.Runtime! with { ContractVersion = futureContract } };
        Check(!InstalledGamePlugins.Supports(future), "The loader accepted a newer runtime contract.");
        try { future.Validate(); throw new Exception("An unsupported runtime contract was accepted."); }
        catch (InvalidDataException error)
        {
            Check(error.Message.Contains($"contract {futureContract}") && error.Message.Contains($"up to {GamePackManifest.MaximumRuntimeContract}")
                && error.Message.Contains("Update Studio in Settings"), "A newer runtime did not explain how to update Studio.");
        }
        if (imported.Manifest.Runtime is { Factory: NativeVisionRuntime.Entry } native)
        {
            Check(InstalledGamePlugins.Supports(imported.Manifest), "The native implementation contract was rejected.");
            foreach (int wrong in new[] { 37, 39, 40 })
            {
                var mismatched = imported.Manifest with { Runtime = native with { ContractVersion = wrong } };
                Check(!InstalledGamePlugins.Supports(mismatched), "An incompatible native contract was offered.");
                try { mismatched.Validate(); throw new Exception("An incompatible native contract passed validation."); }
                catch (InvalidDataException error)
                {
                    Check(error.Message.Contains($"contract {NativeVisionRuntime.RequiredContract}"),
                        "The native contract requirement was not explained.");
                }
            }
        }
        foreach (var invalid in new[] {
            imported.Manifest with { Runtime = imported.Manifest.Runtime! with { ContractVersion = 0 } },
            imported.Manifest with { Runtime = imported.Manifest.Runtime! with { AuditEntry = null! } },
            imported.Manifest with { Runtime = imported.Manifest.Runtime! with { Assembly = "runtime/CON.dll" },
                Assets = imported.Manifest.Assets.Select(a => a.Path == imported.Manifest.Runtime!.Assembly ? a with { Path = "runtime/CON.dll" } : a).ToImmutableArray() }
        })
        {
            try { invalid.Validate(); throw new Exception("Invalid extension metadata was accepted."); }
            catch (InvalidDataException) { }
        }
        var inventory = loader.Reload(); Check(loader.Errors.Length == 0, string.Join("\n", loader.Errors));
        Check(inventory.Packs.Single().ManifestSha256 == imported.ManifestSha256 && inventory.Errors.IsEmpty && empty.Packs.IsEmpty,
            "Activation and controller inventory did not retain separate, consistent snapshots.");
        if (imported.Manifest.Runtime?.AiProvider == true)
        {
            try
            {
                Check(loader.Plugins.Count == 0 && loader.WorkspacePlugins.Count == 0 && loader.AudioSources.Count == 0
                    && loader.AiProviders.Count == 1, "Expected only an AI provider from this package.");
                var provider = loader.AiProviders.Single();
                Check(provider.Id == imported.Manifest.Id && ReferenceEquals(provider, loader.FindAiProvider(imported.Manifest.Id)),
                    "The installed AI provider is missing or has the wrong identity.");
                Check(provider.GetType().Assembly != typeof(IAiProviderPlugin).Assembly
                    && provider.GetType().GetInterfaces().Contains(typeof(IAiProviderPlugin)),
                    "The AI provider must use its packaged assembly and the shared host interface.");
                loader.Reload();
                Check(loader.Errors.Length == 0 && ReferenceEquals(provider, loader.AiProviders.Single()),
                    "Refreshing the library replaced the installed AI provider.");
                Console.WriteLine($"SUCCESS {imported.Manifest.Name} {imported.Manifest.Version} loads as an AI provider.");
            }
            finally { loader.DisposeWorkspaces(); }
            return;
        }
        bool isWorkspace = imported.Manifest.GameId.Length == 0 && imported.Manifest.Runtime?.SidebarPage is not null;
        object activeInstance;
        if (isWorkspace)
        {
            Check(loader.WorkspacePlugins.Count == 1, "An installed workspace implementation did not load.");
            var workspace = loader.WorkspacePlugins.Single();
            Check(workspace.Id == imported.Manifest.Id, "Workspace identity changed.");
            Check(workspace.GetType().Assembly != typeof(IWorkspacePluginFactory).Assembly, "Workspace code was compiled into the shared contract assembly.");
            Check(workspace.GetType().GetInterfaces().Contains(typeof(IWorkspacePlugin)), "The workspace loaded a second copy of the shared contract.");
            activeInstance = workspace;
        }
        else
        {
            Check(loader.Plugins.Count == 1, "An installed implementation did not load.");
            var plugin = loader.Plugins.Single();
            Check(plugin.Id == imported.Manifest.GameId, "Game identity changed.");
            var presentation = JsonSerializer.SerializeToElement(loader.Presentations(_ => null))[0];
            Check(presentation.GetProperty("gameName").GetString() == imported.Manifest.GameName,
                "The installed game name was not passed to the UI.");
            if (imported.Manifest.Runtime!.Factory == NativeVisionRuntime.Entry)
                Check(plugin is NativeVisionPlugin, "A declared native implementation did not use the native host.");
            else
                Check(plugin.GetType().Assembly != typeof(IGamePluginFactory).Assembly, "Game code was compiled into the shared contract assembly.");
            Check(plugin.GetType().GetInterfaces().Contains(typeof(IVisionGamePlugin)), "The extension loaded a second copy of the shared contract.");
            Check(loader.ControllerAdapters.Count == (plugin is IGameControllerPlugin ? 1 : 0), "Controller extension registration changed.");
            string workflow = loader.WorkflowPath(plugin.Id);
            Check(File.Exists(workflow) && workflow.StartsWith(imported.DirectoryPath + Path.DirectorySeparatorChar), "Workflow did not resolve inside the installed package.");
            activeInstance = plugin;
        }
        string prefix = "https://plugins.accessrelay.test/plugins/" + imported.Manifest.Id + "/" + imported.ManifestSha256 + "/";
        foreach (var asset in imported.Manifest.Assets.Where(a => a.Kind == GamePackAssetKind.Ui))
            Check(loader.ReadUi(new Uri(prefix + asset.Path)) is { } bytes && Convert.ToHexStringLower(SHA256.HashData(bytes)) == asset.Sha256, "UI resource did not match its declared hash.");
        Check(loader.ReadUi(new Uri(prefix + "../pack.json")) is null, "UI transport exposed undeclared resources.");
        var script = imported.Manifest.Assets.First(a => a.Kind == GamePackAssetKind.Ui);
        string scriptPath = imported.ResourcePath(script); byte[] original = File.ReadAllBytes(scriptPath);
        try
        {
            byte[] corrupt = original.ToArray(); corrupt[0] ^= 1; File.WriteAllBytes(scriptPath, corrupt);
            try { _ = loader.ReadUi(new Uri(prefix + script.Path)); throw new Exception("A changed UI resource was accepted."); }
            catch (InvalidDataException) { }
            var rejected = loader.Reload();
            Check(rejected.Packs.IsEmpty && rejected.Errors.Length == 1 && rejected.Errors.SequenceEqual(loader.Errors)
                && loader.Plugins.Count == 0 && loader.WorkspacePlugins.Count == 0 && inventory.Packs.Length == 1 && inventory.Errors.IsEmpty,
                "An invalid refresh retained executable content or mutated the earlier inventory.");
        }
        finally { File.WriteAllBytes(scriptPath, original); }
        string? fingerprint = null;
        if (!isWorkspace && profileFile is not null)
        {
            var plugin = (IVisionGamePlugin)activeInstance;
            using var profile = JsonDocument.Parse(File.ReadAllBytes(profileFile));
            var document = profile.RootElement.TryGetProperty("profile", out var wrapped) ? wrapped : profile.RootElement;
            var saved = plugin.SaveProfile(document, ""); fingerprint = saved.ConfigurationFingerprint;
            IGamePluginFactory factory = plugin is NativeVisionPlugin ? new NativeVisionRuntime(imported) :
                (IGamePluginFactory)Activator.CreateInstance(plugin.GetType().Assembly.GetType(InstalledGamePlugins.FactoryName(imported.Manifest))!)!;
            var restored = factory.Create(new(imported.DirectoryPath, Path.Combine(evidence, "Plugins", plugin.Id, "Profiles")));
            Check(restored.Profiles.Single(p => p.Id == saved.Id).ConfigurationFingerprint == fingerprint, "Existing profile fields/fingerprint did not survive the installed runtime round trip.");
        }
        loader.Reload();
        object reloaded = isWorkspace ? loader.WorkspacePlugins.Single() : loader.Plugins.Single();
        Check(ReferenceEquals(activeInstance, reloaded), "A library refresh replaced active add-on state.");
        VerifyPreferredActivation(library, loader, imported, activeInstance, isWorkspace);
        File.WriteAllText(Path.Combine(evidence, "result.json"), JsonSerializer.Serialize(new { success = true, imported.Manifest.Id, imported.Manifest.Version,
            imported.ManifestSha256, implementationAssembly = activeInstance.GetType().Assembly.GetName().Name,
            resourceCount = imported.Manifest.Assets.Length, profileFingerprint = fingerprint }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("SUCCESS installed extension loaded from its own assembly, shared the host contract and served only checked UI resources."
            + (fingerprint is null ? "" : " Existing profile fingerprint retained: " + fingerprint));
    }
    private static void VerifyPreferredActivation(string library, InstalledGamePlugins loader,
        GamePackDefinition installed, object original, bool isWorkspace)
    {
        var packs = new GamePackLibrary(library);
        string next = Path.Combine(library, "next-version");
        Directory.CreateDirectory(next);
        installed.CopyTo(next, CancellationToken.None);
        string manifest = Path.Combine(next, "pack.json");
        var newer = installed.Manifest with { Version = "99.0.1" };
        void Write(GamePackManifest value) =>
            File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(value, GamePackDefinition.Json));

        int Count() => isWorkspace ? loader.WorkspacePlugins.Count : loader.Plugins.Count;
        object Single() => isWorkspace ? loader.WorkspacePlugins.Single() : loader.Plugins.Single();

        void Compare(bool fallback)
        {
            loader.Activate(packs.Scan());
            string[] errors = loader.Errors;
            int count = Count();
            var preferred = packs.ScanPreferred();
            loader.Activate(preferred);
            Check(errors.Length > 0 && errors.SequenceEqual(loader.Errors) && count == Count(),
                "Preferred activation changed a full scan failure.");
            Check(fallback ? ReferenceEquals(original, Single()) : count == 0,
                "An invalid implementation ran or selected a different fallback.");
            Check(preferred.Resolve(default).Packs.Length == packs.Scan().Packs.Length,
                "Deferred versions failed to round-trip after a rejected activation.");
        }

        // A broken factory fails closed exactly like the full loader. A missing or
        // incompatible implementation must fall back before activation.
        Write(newer with { Runtime = newer.Runtime! with { Factory = "Verification.MissingFactory" } });
        Compare(false);
        Write(newer with { Runtime = newer.Runtime! with { ContractVersion = 99 } });
        Compare(true);
        Write(newer);
        File.Delete(Path.Combine(next, newer.Runtime!.Assembly));
        Compare(true);
        Directory.Move(next, Path.Combine(library, ".removed-version"));
        var restored = loader.Activate(packs.Refresh(null, (newer.Id, newer.Version)));
        Check(restored.Packs.Length == 1 && loader.Errors.Length == 0 && ReferenceEquals(original, Single()),
            "Removing a rejected update invalidated the working implementation.");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
}
