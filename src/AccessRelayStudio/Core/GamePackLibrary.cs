using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccessRelayStudio.Core;

internal sealed record GamePackDefinition(string DirectoryPath, GamePackManifest Manifest, string ManifestSha256, ImmutableArray<byte> ManifestBytes)
{
    /// <summary>The checked colors, when this package is a theme.</summary>
    internal StudioTheme? Theme { get; private init; }

    internal static readonly JsonSerializerOptions Json = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 16, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) } };
    internal sealed record Metadata(string Path, GamePackManifest Manifest, string Sha256, ImmutableArray<byte> Bytes);

    internal static GamePackDefinition Read(string manifestPath, GamePackScanCounts? counts = null) =>
        ValidateResources(Discover(manifestPath, counts), counts);

    internal static Metadata Discover(string manifestPath, GamePackScanCounts? counts)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        if (Path.GetFileName(manifestPath) != "pack.json") throw new InvalidDataException("Select a file named pack.json.");
        RejectLinks(root, manifestPath);
        using var stream = File.OpenRead(manifestPath);
        if (stream.Length is <= 0 or > 128 * 1024) throw new InvalidDataException("Game-pack manifest exceeds 128 KiB or is empty.");
        byte[] bytes = new byte[stream.Length]; stream.ReadExactly(bytes);
        if (counts != null) counts.Manifests++;
        var manifest = JsonSerializer.Deserialize<GamePackManifest>(bytes, Json) ?? throw new InvalidDataException("Empty game-pack manifest.");
        manifest.Validate();
        return new(manifestPath, manifest, Convert.ToHexStringLower(SHA256.HashData(bytes)), [.. bytes]);
    }

    internal static GamePackDefinition ValidateResources(Metadata metadata, GamePackScanCounts? counts, CancellationToken cancellation = default,
        HashSet<(string Path, long Bytes)>? verifiedModels = null)
    {
        var manifest = metadata.Manifest;
        var pack = new GamePackDefinition(Path.GetDirectoryName(Path.GetFullPath(metadata.Path))!, manifest, metadata.Sha256, metadata.Bytes);
        foreach (var asset in manifest.Assets)
        {
            cancellation.ThrowIfCancellationRequested();
            if (asset.Shared && verifiedModels?.Contains((pack.ResourcePath(asset), asset.Bytes)) == true) continue;
            using var file = pack.OpenResource(asset);
            string digest = Convert.ToHexStringLower(SHA256.HashData(file));
            if (counts != null) { counts.Assets++; counts.Bytes += file.Position; }
            if (!string.Equals(digest, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A game-pack resource SHA-256 does not match: " + asset.Path);
            if (asset.Shared) verifiedModels?.Add((pack.ResourcePath(asset), asset.Bytes));
            if (asset.Kind == GamePackAssetKind.Theme) pack = pack with { Theme = pack.ReadTheme(asset) };
            if (asset.Kind == GamePackAssetKind.Lua) _ = new LuaControllerProgram(pack.Lua(asset, manifest.ResolveTuning(ImmutableDictionary<string, double>.Empty)));
        }
        var referencedModels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in manifest.Assets.Where(asset => asset.Kind == GamePackAssetKind.VisionManifest))
        {
            using var file = pack.OpenResource(asset); using var document = JsonDocument.Parse(file, new() { MaxDepth = 16 });
            var model = document.RootElement;
            if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("modelFile", out var modelFile) || modelFile.ValueKind != JsonValueKind.String
                || !model.TryGetProperty("modelSha256", out var modelHash) || modelHash.ValueKind != JsonValueKind.String
                || !model.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int schemaVersion) || schemaVersion != 1)
                throw new InvalidDataException("Malformed typed vision resource manifest.");
            string? filename = modelFile.GetString(), sha = modelHash.GetString();
            string modelPath = asset.Path[..(asset.Path.LastIndexOf('/') + 1)] + filename;
            if (filename is null || filename.Contains('/') || filename.Contains('\\')
                || !manifest.Assets.Any(resource => resource.Kind == GamePackAssetKind.Model && resource.Path == modelPath && string.Equals(resource.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                || (model.TryGetProperty("outputContract", out var contract) && (contract.ValueKind != JsonValueKind.String || contract.GetString() != "temporal-release-v1")))
                throw new InvalidDataException("A typed vision manifest must reference a declared ONNX resource and matching SHA-256.");
            referencedModels.Add(modelPath);
        }
        if (manifest.Assets.Any(asset => asset.Kind == GamePackAssetKind.Model && !referencedModels.Contains(asset.Path)))
            throw new InvalidDataException("Every ONNX resource needs a declared typed vision manifest.");
        return pack;
    }
    internal string ResourcePath(GamePackAsset asset) => asset.Shared
        ? SharedPoseStore.FilePath(SharedPoseStore.Library(DirectoryPath, Manifest), asset)
        : Path.Combine(DirectoryPath, asset.Path.Replace('/', Path.DirectorySeparatorChar));
    private FileStream OpenResource(GamePackAsset asset)
    {
        string path = ResourcePath(asset);
        RejectLinks(asset.Shared ? SharedPoseStore.Library(DirectoryPath, Manifest) : DirectoryPath, path);
        var stream = File.OpenRead(path);
        if (stream.Length != asset.Bytes) { stream.Dispose(); throw new InvalidDataException("A game-pack resource length changed: " + asset.Path); }
        return stream;
    }
    internal static void RejectLinks(string root, string path)
    {
        string fullRoot = Path.GetFullPath(root), fullPath = Path.GetFullPath(path);
        if (!Path.GetRelativePath(fullRoot, fullPath).Split(Path.DirectorySeparatorChar).All(segment => segment != ".."))
            throw new InvalidDataException("Game-pack resources must stay inside the pack folder.");
        string? current = fullPath;
        while (current is not null)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Symbolic links/reparse points are unsupported in game packs.");
            if (string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase)) return;
            current = Path.GetDirectoryName(current);
        }
        throw new InvalidDataException("Resource is outside the pack root.");
    }
    private StudioTheme ReadTheme(GamePackAsset asset)
    {
        using var stream = OpenResource(asset); byte[] bytes = new byte[stream.Length]; stream.ReadExactly(bytes);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), asset.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The theme changed after validation.");
        return StudioTheme.Read(bytes);
    }
    private Guid ScriptId(string path) => new(SHA256.HashData(Encoding.UTF8.GetBytes(Manifest.Id + ":" + Manifest.Version + ":" + path)).AsSpan(0, 16));
    private LuaControllerScript Lua(GamePackAsset asset, ImmutableDictionary<string, double> tuning)
    {
        using var stream = OpenResource(asset); byte[] bytes = new byte[stream.Length]; stream.ReadExactly(bytes);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), asset.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Lua resource changed after validation.");
        string name = Manifest.Name + " · " + Path.GetFileNameWithoutExtension(asset.Path);
        return new(ScriptId(asset.Path), name[..Math.Min(name.Length, 80)], new UTF8Encoding(false, true).GetString(bytes)) { Tuning = tuning };
    }
    internal StudioProfile CreateProfile(IReadOnlyDictionary<string, double> overrides)
    {
        var values = Manifest.ResolveTuning(overrides);
        var scripts = Manifest.Assets.Where(asset => asset.Kind == GamePackAssetKind.Lua).Select(asset => Lua(asset, values)).ToImmutableDictionary(script => script.Id);
        var profile = StudioProfile.CreateDefault(Manifest.Name) with
        {
            ScriptsEnabled = false, LuaScripts = scripts,
            GamePack = new(Manifest.Id, Manifest.Version, ManifestSha256, values),
            Bindings = Manifest.Bindings.ToImmutableDictionary(binding => binding.Control, binding => new ScriptBinding(ScriptKind.Lua, Consume: binding.Consume, LuaScriptId: ScriptId(binding.Script)))
        };
        profile.Validate(); return profile;
    }
    internal StudioProfile Retune(StudioProfile profile, IReadOnlyDictionary<string, double> overrides)
    {
        if (profile.GamePack is not { } reference || reference.Id != Manifest.Id || reference.Version != Manifest.Version || reference.ManifestSha256 != ManifestSha256)
            throw new InvalidDataException("The selected setup belongs to a different pack/version/hash.");
        var tuned = CreateProfile(overrides); var scripts = profile.LuaScripts;
        foreach (var (id, script) in tuned.LuaScripts)
            if (scripts.TryGetValue(id, out var existing))
            {
                if (existing.Source != script.Source) throw new InvalidOperationException("An imported Lua script was edited. Create a fresh setup to apply pack tuning.");
                scripts = scripts.SetItem(id, existing with { Tuning = script.Tuning });
            }
        return profile with { GamePack = tuned.GamePack, LuaScripts = scripts };
    }
    internal void CopyTo(string destination, CancellationToken cancellation)
    {
        foreach (var asset in Manifest.Assets)
        {
            cancellation.ThrowIfCancellationRequested();
            if (asset.Shared)
            {
                string library = SharedPoseStore.Library(destination, Manifest);
                if (!SharedPoseStore.Verified(library, asset))
                {
                    using var model = OpenResource(asset);
                    SharedPoseStore.Install(library, asset, model, cancellation);
                }
                continue;
            }
            using var source = OpenResource(asset);
            string path = Path.Combine(destination, asset.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[64 * 1024]; using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long total = 0; int count;
                while ((count = source.Read(buffer)) != 0)
                {
                    cancellation.ThrowIfCancellationRequested(); total += count;
                    if (total > asset.Bytes) throw new InvalidDataException("Game-pack resource grew during import.");
                    hash.AppendData(buffer, 0, count); target.Write(buffer, 0, count);
                }
                if (total != asset.Bytes || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Game-pack resource changed during import.");
            }
        }
        cancellation.ThrowIfCancellationRequested(); File.WriteAllBytes(Path.Combine(destination, "pack.json"), ManifestBytes.AsSpan());
    }
}
internal sealed class GamePackScanCounts
{
    public int Discovered { get; set; }
    public int Manifests { get; set; }
    public int Assets { get; set; }
    public long Bytes { get; set; }
    public int Failures { get; set; }
    public int Deferred { get; set; }
}
// These identifiers never reach an extension, the browser or a profile until validation succeeds.
internal sealed record DeferredGamePack(string Path, string Id, string Version, string Hash);
internal sealed record GamePackInventory(ImmutableArray<GamePackDefinition> Packs, ImmutableArray<string> Errors)
{
    internal ImmutableArray<DeferredGamePack> Deferred { get; init; } = [];

    internal GamePackInventory Resolve(CancellationToken cancellation, GamePackReference? pin = null)
    {
        if (Deferred.IsEmpty) return this;
        var verified = Packs.ToBuilder();
        var issues = Errors.ToBuilder();
        var remaining = Deferred.ToBuilder();
        foreach (var entry in Deferred)
        {
            cancellation.ThrowIfCancellationRequested();
            if (pin is not null && (entry.Id != pin.Id || entry.Version != pin.Version)) continue;
            remaining.Remove(entry);
            try
            {
                // Reopen even if the length and timestamp still match the discovery pass.
                var metadata = GamePackDefinition.Discover(entry.Path, null);
                if (entry.Hash != metadata.Sha256)
                    throw new InvalidDataException("The installed pack changed. Refresh the library.");
                var pack = GamePackDefinition.ValidateResources(metadata, null, cancellation);
                if (verified.Any(p => p.Manifest.Id == entry.Id && p.Manifest.Version == entry.Version))
                    throw new InvalidDataException("Duplicate pack/version; the first library entry was retained.");
                verified.Add(pack);
            }
            catch (Exception error) when (GamePackLibrary.Invalid(error))
            { issues.Add(Path.GetFileName(Path.GetDirectoryName(entry.Path)) + ": " + error.Message); }
        }
        return new(verified.ToImmutable(), issues.ToImmutable()) { Deferred = remaining.ToImmutable() };
    }
}

internal sealed class GamePackLibrary(string directory)
{
    private const int MaxLibraryFolders = 2048;

    internal static bool Invalid(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or JsonException or DecoderFallbackException;

    internal GamePackInventory Scan() => Scan(default);
    internal GamePackInventory Scan(CancellationToken cancellation) => ScanCore(false, cancellation);
    internal GamePackInventory ScanPreferred(CancellationToken cancellation = default) => ScanCore(true, cancellation);

    // Always rediscover the inventory, including removals. Fully reopen the affected
    // version even when older than the winner, plus every winner and the active pin.
    // Everything else returns to inert history. Timestamps never confer trust.
    internal GamePackInventory Refresh(GamePackReference? pin, (string Id, string Version)? changed,
        CancellationToken cancellation = default) => ScanCore(true, cancellation, pin, changed);

    private GamePackInventory ScanCore(bool preferred, CancellationToken cancellation, GamePackReference? pin = null,
        (string Id, string Version)? changed = null)
    {
        using var timing = BenchmarkTrace.Measure("packs.validate");
        var counts = BenchmarkTrace.Enabled ? new GamePackScanCounts() : null;
        var issues = new List<string>();
        var discovered = new List<GamePackDefinition.Metadata>();
        // One hash per shared file in this scan only. A new scan always rechecks disk.
        var verifiedModels = new HashSet<(string Path, long Bytes)>();
        var deferred = new List<DeferredGamePack>();
        int seen = 0;
        // Only the installed library can supply packages. The application folder is never a fallback.
        if (Directory.Exists(directory))
        {
            var seenFolders = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            IEnumerable<string> OrderedFolders()
            {
                if (changed is { } u)
                {
                    string target = Path.Combine(directory, u.Id + "@" + u.Version);
                    if (Directory.Exists(target) && seenFolders.Add(target)) yield return target;
                }
                if (pin is { } p)
                {
                    string target = Path.Combine(directory, p.Id + "@" + p.Version);
                    if (Directory.Exists(target) && seenFolders.Add(target)) yield return target;
                }
                foreach (string path in Directory.EnumerateDirectories(directory).Where(p => !Path.GetFileName(p).StartsWith('.')))
                {
                    if (seenFolders.Add(path)) yield return path;
                }
            }

            foreach (string folder in OrderedFolders().Take(MaxLibraryFolders + 1))
            {
                cancellation.ThrowIfCancellationRequested();
                if (++seen > MaxLibraryFolders) { issues.Add($"Game-pack library scan limit reached ({MaxLibraryFolders})."); break; }
                try
                {
                    if (counts != null) counts.Discovered++;
                    discovered.Add(GamePackDefinition.Discover(Path.Combine(folder, "pack.json"), counts));
                }
                catch (Exception error) when (Invalid(error)) { issues.Add(Path.GetFileName(folder) + ": " + error.Message); }
            }
        }

        var result = new Dictionary<string, GamePackDefinition>();
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        // A corrupt newest release must not hide the previous good implementation.
        IEnumerable<GamePackDefinition.Metadata> candidates = preferred
            ? discovered.OrderByDescending(m => m.Manifest.Version, GamePackVersions.Order) : discovered;
        foreach (var entry in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            var manifest = entry.Manifest;
            string group = InstalledGamePlugins.Supports(manifest) && manifest.GameId.Length != 0 ? "game/" + manifest.GameId : "pack/" + manifest.Id;
            bool duplicate = result.Values.Any(p => p.Manifest.Id == manifest.Id && p.Manifest.Version == manifest.Version);
            bool required = (pin?.Id == manifest.Id && pin.Version == manifest.Version) ||
                (changed is { } update && update.Id == manifest.Id && update.Version == manifest.Version);
            if (preferred && chosen.Contains(group) && !duplicate && !required)
            {
                deferred.Add(new(entry.Path, manifest.Id, manifest.Version, entry.Sha256));
                continue;
            }
            try
            {
                var pack = GamePackDefinition.ValidateResources(entry, counts, cancellation, verifiedModels);
                if (duplicate) throw new InvalidDataException("Duplicate pack/version; the first library entry was retained.");
                result.Add(entry.Path, pack);
                chosen.Add(group);
            }
            catch (Exception error) when (Invalid(error))
            { issues.Add(Path.GetFileName(Path.GetDirectoryName(entry.Path)) + ": " + error.Message); }
        }
        if (counts != null)
        {
            counts.Failures = issues.Count; counts.Deferred = deferred.Count;
            BenchmarkTrace.Record("packs.counts", counts);
        }
        return new([.. discovered.Where(m => result.ContainsKey(m.Path)).Select(m => result[m.Path])], [.. issues])
            { Deferred = [.. deferred] };
    }
    // Move all releases out of discovery together. A deferred release must not
    // become the winner on the next scan. Keep rollback possible until activation.
    internal async Task UninstallAsync(GamePackDefinition selected, GamePackReference? pin,
        Action<GamePackInventory> activate, CancellationToken cancellation)
    {
        var moved = new List<(string Original, string Staged)>();
        try
        {
            var inventory = await Task.Run(() =>
            {
                GamePackDefinition.RejectLinks(directory, directory);
                var targets = new List<string>();
                bool found = false;
                foreach (string folder in Directory.EnumerateDirectories(directory))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (Path.GetFileName(folder).StartsWith('.')) continue;
                    GamePackDefinition.Metadata data;
                    try { data = GamePackDefinition.Discover(Path.Combine(folder, "pack.json"), null); }
                    catch (Exception ex) when (Invalid(ex)) { continue; }
                    if (data.Manifest.Id != selected.Manifest.Id) continue;
                    if (data.Manifest.Version == selected.Manifest.Version && data.Sha256 == selected.ManifestSha256)
                        found = true;
                    if (GamePackVersions.Order.Compare(data.Manifest.Version, selected.Manifest.Version) > 0)
                        throw new InvalidOperationException("A newer version was installed. Refresh Add-ons and try again.");
                    targets.Add(folder);
                }
                if (!found) throw new InvalidOperationException("The installation changed. Refresh Add-ons and try again.");
                foreach (string folder in targets)
                {
                    cancellation.ThrowIfCancellationRequested();
                    GamePackDefinition.RejectLinks(directory, folder);
                    string staged = Path.Combine(directory, ".uninstall-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(folder, staged);
                    moved.Add((folder, staged));
                }
                var remaining = Refresh(pin, null, cancellation);
                if (remaining.Packs.Any(p => p.Manifest.Id == selected.Manifest.Id) ||
                    remaining.Deferred.Any(p => p.Id == selected.Manifest.Id))
                    throw new InvalidOperationException("The installation changed during removal. Try again.");
                return remaining;
            }, cancellation);
            cancellation.ThrowIfCancellationRequested();
            activate(inventory);
        }
        catch
        {
            foreach (var item in moved.AsEnumerable().Reverse()) Directory.Move(item.Staged, item.Original);
            throw;
        }

        await Task.Run(() =>
        {
            foreach (var item in moved)
            {
                try
                {
                    GamePackDefinition.RejectLinks(directory, item.Staged);
                    Directory.Delete(item.Staged, recursive: true);
                }
                catch (Exception ex) when (Invalid(ex))
                {
                    System.Diagnostics.Trace.TraceWarning("Uninstalled package cleanup failed: {0}", ex.Message);
                }
            }
        });
    }

    internal GamePackDefinition Import(string manifestPath, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Import(GamePackDefinition.Read(manifestPath), cancellation);
    }
    internal GamePackDefinition Import(GamePackDefinition pack, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory); GamePackDefinition.RejectLinks(directory, directory);
        string destination = Path.Combine(directory, pack.Manifest.Id + "@" + pack.Manifest.Version);
        if (Directory.Exists(destination))
        {
            var existing = GamePackDefinition.Read(Path.Combine(destination, "pack.json"));
            if (existing.ManifestSha256 != pack.ManifestSha256) throw new InvalidDataException("This pack/version is already installed with another hash. Use a new version.");
            return existing;
        }
        string staging = Path.Combine(directory, ".import-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
        try
        {
            pack.CopyTo(staging, cancellation); var checkedCopy = GamePackDefinition.Read(Path.Combine(staging, "pack.json"));
            cancellation.ThrowIfCancellationRequested(); Directory.Move(staging, destination);
            return checkedCopy with { DirectoryPath = destination };
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
    }
}
