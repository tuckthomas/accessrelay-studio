using System.Security.Cryptography;

namespace AccessRelayStudio.Core;

/// <summary>Immutable, content-addressed vision models, one copy per library. A manifest never supplies a filesystem path.</summary>
internal static class SharedPoseStore
{
    internal const string AssetPath = "capture-models/pose.onnx";
    // Contract 36. Half precision runs on the GPU. Full precision is the processor fallback.
    internal const string ObjectsHalfPath = "capture-models/objects-fp16.onnx", ObjectsFullPath = "capture-models/objects-fp32.onnx",
        ObjectsManifestPath = "data/object-detector.json";
    private static string? FileName(string path) => path switch
    {
        AssetPath => "pose.onnx",
        ObjectsHalfPath or ObjectsFullPath => "objects.onnx",
        _ => null
    };

    // Published packages use packages/id/version. Installed packs and hidden download/import
    // staging folders are direct children of the library. Only the former has an extra level.
    internal static string Library(string packDirectory, GamePackManifest manifest)
    {
        var folder = new DirectoryInfo(packDirectory);
        var parent = folder.Parent ?? throw new InvalidDataException("A shared model needs a package library.");
        return folder.Name == manifest.Version && parent.Name == manifest.Id && parent.Parent?.Name == "packages"
            ? parent.Parent.FullName : parent.FullName;
    }

    internal static string RelativePath(GamePackAsset asset)
    {
        if (!asset.Shared || FileName(asset.Path) is not { } file || !GamePackManifest.Hash(asset.Sha256))
            throw new InvalidDataException("Invalid shared model dependency.");
        return $".shared/vision/{asset.Sha256}/{file}";
    }

    internal static string FilePath(string library, GamePackAsset asset) =>
        Path.Combine(library, RelativePath(asset).Replace('/', Path.DirectorySeparatorChar));

    // The hand and text models still belong to the selected capture package. Resolve
    // only its declared pose resource, including when an offline replay uses that folder.
    internal static string ForInference(string modelDirectory, string expected)
    {
        var models = new DirectoryInfo(modelDirectory);
        if (models.Name == "capture-models" && models.Parent is { } pack &&
            File.Exists(Path.Combine(pack.FullName, "pack.json")))
        {
            var manifest = GamePackDefinition.Discover(Path.Combine(pack.FullName, "pack.json"), null).Manifest;
            if (manifest.Assets.FirstOrDefault(a => a.Shared && a.Path == AssetPath) is { } pose)
            {
                if (pose.Sha256 != expected) throw new InvalidDataException("The requested pose model differs from the package.");
                string library = Library(pack.FullName, manifest);
                string path = FilePath(library, pose);
                GamePackDefinition.RejectLinks(library, path);
                return path;
            }
        }
        return Path.Combine(modelDirectory, "pose.onnx");
    }

    internal static bool Verified(string library, GamePackAsset asset)
    {
        string path = FilePath(library, asset);
        if (!File.Exists(path)) return false;
        GamePackDefinition.RejectLinks(library, path);
        using var file = File.OpenRead(path);
        return file.Length == asset.Bytes && Convert.ToHexStringLower(SHA256.HashData(file)) == asset.Sha256;
    }

    // The caller has already checked the download or source. Hash the newly written
    // temporary file before exposing it, so a bad copy cannot invalidate another game.
    internal static void Install(string library, GamePackAsset asset, Stream source, CancellationToken cancellation)
    {
        string path = FilePath(library, asset);
        string folder = library;
        GamePackDefinition.RejectLinks(library, folder);
        foreach (var part in new[] { ".shared", "vision", asset.Sha256 })
        {
            folder = Directory.CreateDirectory(Path.Combine(folder, part)).FullName;
            GamePackDefinition.RejectLinks(library, folder);
        }
        string temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                byte[] buffer = new byte[65536];
                int count;
                while ((count = source.Read(buffer)) > 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (output.Position + count > asset.Bytes)
                        throw new InvalidDataException("The shared model exceeded its declared size.");
                    output.Write(buffer, 0, count);
                }
                output.Position = 0;
                if (output.Length != asset.Bytes || Convert.ToHexStringLower(SHA256.HashData(output)) != asset.Sha256)
                    throw new InvalidDataException("The shared model integrity check failed.");
            }
            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(path)) GamePackDefinition.RejectLinks(library, path);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
