using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Audio;

/// <param name="Reason">Why this PC can't train, or what to know before it does.</param>
internal sealed record TrainingGpu(bool Supported, string? Name, string? Reason);

/// <param name="Stage">prepare or train.</param>
internal readonly record struct TrainingProgress(string Stage, int Percent);

/// <summary>Trains a voice with RVC and runs trained voices. RVC needs its own Python and PyTorch, an optional
/// download that Studio keeps in one folder. Nothing is added to Windows, PATH or other Python installs.</summary>
internal sealed class VoiceTraining
{
    internal const string ModelFile = "voice-model.pth", SoundsFile = "voice-sounds.npy";
    internal const int MinimumMs = 60_000;
    // Cards sold as 6 GB report a little less.
    internal const long MinimumGpuMegabytes = 5500;
    // Change this when a pinned file or package changes, so that existing setups are updated.
    private const string SetupVersion = "rvc-81eed5e-cu126-1";
    private const string PythonVersion = "3.12.13";
    private const string Rvc = "https://raw.githubusercontent.com/RVC-Project/Retrieval-based-Voice-Conversion-WebUI/81eed5e8f68b6bed1789f682fe78cdd324495afc/";
    private const string Weights = "https://huggingface.co/lj1995/VoiceConversionWebUI/resolve/e6d0c1a17da07c33557852f9dfa2bd44cc75737d/";
    // What requirements-windows.txt downloads, and the space it takes once unpacked. Almost all of it is PyTorch.
    private const long PackageDownloadBytes = 3_000_000_000, PackageInstalledBytes = 6_200_000_000;
    private const long Gigabyte = 1L << 30;
    private const string RemovedSuffix = ".removed-";

    private sealed record SetupFile(string Path, string Url, long Bytes, string Sha256);

    private static readonly SetupFile Installer = new("uv.zip",
        "https://github.com/astral-sh/uv/releases/download/0.11.32/uv-x86_64-pc-windows-msvc.zip",
        25_726_255, "acfde570451cfdb8689fa159a138ee805ba4e241c466432750302c86254b0984");

    private static SetupFile Code(string path, long bytes, string sha256) => new(path, Rvc + path, bytes, sha256);
    private static SetupFile Model(string path, string source, long bytes, string sha256) => new("assets/" + path, Weights + source, bytes, sha256);
    private static readonly SetupFile[] Files =
    [
        Code("LICENSE", 1_142, "bec61ed1eb9a3748644ddbc50303aa6978e14eeaba46822e59a006c722b52585"),
        Code("configs/config.py", 9_111, "f304463184b55898aa256fadeafd50d640ed0f880dbae6f89ad54db358240043"),
        Code("configs/v2/48k.json", 1_024, "09462f2a021bb30d130ad977c87dae977393e542e220b3cca7084c08ca8107a7"),
        Code("infer/hubert.py", 4_148, "bbfba54d1d83eae3fb634b2909f8f6bf41e6ffe436200ec246867c5c93ebba26"),
        Code("infer/rmvpe.py", 24_108, "074171aec63e4b68f04d8691c62af50a1d99b9bc6dc56c4d6749fad4ba64853a"),
        Code("infer/module/attentions.py", 15_994, "8820e6047353d99344fc73fbb6c69d85e4f61066fc498982cc895e9577d4519f"),
        Code("infer/module/commons.py", 5_463, "132a907eff444907861e63684c04c88ae631d03707470858f7c53f857b0cc5c8"),
        Code("infer/module/models.py", 35_798, "769615b8dbed4775c8083881663a79c0e5ec0b662dd5f0c0a1bc3ccdd9827e99"),
        Code("infer/module/modules.py", 17_775, "b1aa77b0921468a61492fa89ed1f1212cd22fee3caa551befe44d8ab359fd2f1"),
        Code("infer/module/transforms.py", 7_458, "fb0d3320adf32ca0eaa44dd56e8922927f77ec3dd45c775e10c3da1704072c6a"),
        Code("tools/cuda_graph.py", 7_721, "e3b4ce4fc8a33a3a921e70f78ce6965440c770d79d3ce71fb9f215db3a2db1a2"),
        Code("tools/file_io.py", 602, "5d62654c16fd3df3e5fdeee8b61d981a861db14b0485b82258d483a572f0be60"),
        Code("train/data_utils.py", 18_776, "161f193b74522d915dae439849b777fc50634548300b8d3e3608bbaed377bce3"),
        Code("train/losses.py", 1_444, "6eb912eb073b44cf624bac90cced3ff8fa21a3ed1eb5022d0c7d8fefbe1cd075"),
        Code("train/mel_processing.py", 3_819, "de0d14c7ddd111334e152363e584c66538de881bf9164d9551e6198f9a3575f9"),
        Code("train/utils.py", 16_239, "43093d5c394ecd9938a565a981450fa388d9ee826a1ae0bd7d38e8f265c4a69d"),
        Code("train/dataset/slicer2.py", 9_150, "bbf4f77126cf5cf9891fc9382b8e48f7fdbff1cfe6ad09ac190cdec64f216fa8"),
        // MIT, from the RVC project: HuBERT for speech sounds, RMVPE for pitch and the base voice that training starts from.
        Model("hubert_base/config.json", "hubert_base/config.json", 1_492, "0346950779dfb7f9316fa74ed846e2b8a22a08eedfdc5387b73f327cb1a4a7cf"),
        Model("hubert_base/preprocessor_config.json", "hubert_base/preprocessor_config.json", 225, "7c1976a680fb7acc757cd36fb08eef878fa36c70b4c9d2d595df9c608bbbbf0e"),
        Model("hubert_base/pytorch_model.bin", "hubert_base/pytorch_model.bin", 189_206_711, "cc8c20f4b90a520757260197a3ff2505705a7adbd20ad9eeaa4e1a9b38442ef5"),
        Model("rmvpe/rmvpe.pt", "rmvpe.pt", 181_184_272, "6d62215f4306e3ca278246188607209f09af3dc77ed4232efdd069798c4ec193"),
        Model("pretrained_v2/f0G48k.pth", "pretrained_v2/f0G48k.pth", 75_465_569, "b5d51f589cc3632d4eae36a315b4179397695042edc01d15312e1bddc2b764a4"),
        Model("pretrained_v2/f0D48k.pth", "pretrained_v2/f0D48k.pth", 142_875_703, "2269b73c7a4cf34da09aea99274dabf99b2ddb8a42cbfb065fb3c0aa9a2fc748")
    ];

    private readonly string _root, _scripts;

    internal VoiceTraining(string? root = null, string? scripts = null)
    {
        _root = Path.GetFullPath(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "VoiceTraining"));
        _scripts = scripts ?? Path.Combine(AppContext.BaseDirectory, "VoiceTraining");
    }

    /// <summary>Set by checks that run without a graphics card.</summary>
    internal bool AllowProcessor { get; init; }
    internal static long DownloadBytes => PackageDownloadBytes + Installer.Bytes + Files.Sum(file => file.Bytes);
    internal static long InstalledBytes => PackageInstalledBytes + Files.Sum(file => file.Bytes);
    /// <summary>Free space for a new setup, with some to spare. Packages are unpacked in the cache and linked into place, so they take their space once.</summary>
    internal static long NeededBytes => InstalledBytes + 2 * Gigabyte;
    internal bool IsInstalled => File.Exists(Python) && ReadMarker() == SetupVersion;
    /// <summary>Whether an unfinished or older setup is taking up space.</summary>
    internal bool HasFiles => Directory.Exists(_root);

    private string Marker => Path.Combine(_root, "setup.txt");
    private string PythonEnvironment => Path.Combine(_root, "env");
    private string Python => Path.Combine(PythonEnvironment, "Scripts", "python.exe");
    private string Cache => Path.Combine(_root, "cache");
    private string RvcFolder => Path.Combine(_root, "rvc");

    private string? ReadMarker()
    {
        try { return File.ReadAllText(Marker); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static async Task<TrainingGpu> ReadGpuAsync(CancellationToken cancellation)
    {
        const string Missing = "Training needs an NVIDIA graphics card with at least 6 GB of memory, and a current driver.";
        string tool = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(tool)) return new(false, null, Missing);
        try
        {
            var start = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            start.ArgumentList.Add("--query-gpu=memory.total,memory.used,compute_cap,name");
            start.ArgumentList.Add("--format=csv,noheader,nounits");
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            try { return RateGpu(await process.StandardOutput.ReadToEndAsync(limit.Token).ConfigureAwait(false)) ?? new(false, null, Missing); }
            finally { if (!process.HasExited) process.Kill(); }
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            cancellation.ThrowIfCancellationRequested();
            return new(false, null, "Windows couldn't read the NVIDIA graphics card. Install the latest NVIDIA driver and restart the PC.");
        }
    }

    /// <summary>Rates the largest card in nvidia-smi's list of total MB, used MB, CUDA version and name.</summary>
    internal static TrainingGpu? RateGpu(string list)
    {
        TrainingGpu? best = null;
        double largest = 0;
        foreach (string line in list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = line.Split(',', 4, StringSplitOptions.TrimEntries);
            if (parts.Length < 4 || !Number(parts[0], out double total) || total <= largest) continue;
            largest = total;
            string name = parts[3];
            best = total < MinimumGpuMegabytes ? new(false, name, $"{name} has {total / 1024:0.#} GB of memory. Training needs at least 6 GB.")
                // The pinned PyTorch build has no code for newer generations.
                : Number(parts[2], out double generation) && generation >= 10 ? new(false, name, $"Training doesn't support {name} yet.")
                : Number(parts[1], out double used) && total - used < 5000
                    ? new(true, name, "Other apps are using much of the graphics memory. Close games and streams before you train.")
                    : new(true, name, null);
        }
        return best;

        static bool Number(string text, out double value) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Downloads and installs everything. A stopped setup keeps what it finished for next time.</summary>
    /// <param name="progress">The stage (model or setup), then the finished and total bytes. The total is 0 when it can't be measured.</param>
    internal async Task InstallAsync(ModelHubClient client, Action<string, long, long> progress, CancellationToken cancellation)
    {
        DeleteRemoved();
        if (FreeBytes() is { } free && free + (HasFiles ? FolderBytes(_root) : 0) < NeededBytes)
            throw new InvalidOperationException($"Voice training needs {ModelHardware.Size(NeededBytes)} of free space on drive {Path.GetPathRoot(_root)}");
        string downloads = Path.Combine(_root, "downloads");
        Directory.CreateDirectory(downloads);
        if (File.Exists(Marker)) File.Delete(Marker);

        SetupFile[] files = [Installer, .. Files];
        long total = files.Sum(file => file.Bytes), finished = 0;
        foreach (var file in files)
        {
            string destination = Path.Combine(ReferenceEquals(file, Installer) ? downloads : RvcFolder, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (new FileInfo(destination) is not { Exists: true } existing || existing.Length != file.Bytes)
            {
                string partial = Path.Combine(downloads, file.Sha256 + ".partial");
                await client.DownloadAsync(file.Url, file.Bytes, file.Sha256, partial,
                    bytes => progress("model", finished + bytes, total), cancellation).ConfigureAwait(false);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(partial, destination, overwrite: true);
            }
            finished += file.Bytes;
        }

        progress("setup", 0, 0);
        string uv = Path.Combine(_root, "uv.exe");
        using (var archive = ZipFile.OpenRead(Path.Combine(downloads, Installer.Path)))
            (archive.GetEntry("uv.exe") ?? throw new InvalidDataException("The setup tool is incomplete.")).ExtractToFile(uv, overwrite: true);
        if (Directory.Exists(PythonEnvironment)) Directory.Delete(PythonEnvironment, recursive: true);
        const string Failed = "The training tools could not be installed. Check your internet connection and try again.";
        await RunAsync(Tool(uv, "python", "install", PythonVersion), Failed, null, cancellation).ConfigureAwait(false);
        await RunAsync(Tool(uv, "venv", "--python", PythonVersion, PythonEnvironment), Failed, null, cancellation).ConfigureAwait(false);
        using (var watching = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            // uv shows no progress to other programs, so measure what it has unpacked.
            var watch = Task.Run(async () =>
            {
                while (!watching.IsCancellationRequested)
                {
                    progress("setup", Math.Min(PackageInstalledBytes, FolderBytes(Cache)), PackageInstalledBytes);
                    await Task.Delay(2000, watching.Token).ConfigureAwait(false);
                }
            }, CancellationToken.None);
            try
            {
                await RunAsync(Tool(uv, "pip", "sync", "--python", Python, "--require-hashes", "--only-binary", ":all:",
                    Path.Combine(_scripts, "requirements-windows.txt")), Failed, null, cancellation).ConfigureAwait(false);
            }
            finally
            {
                watching.Cancel();
                try { await watch.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }

        progress("setup", 0, 0);
        await RunAsync(Script("check"), "The training tools did not start.", null, cancellation).ConfigureAwait(false);
        File.WriteAllText(Marker, SetupVersion);
        foreach (string folder in (string[])[Cache, downloads])
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal long? FreeBytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Removes the tools at once, then deletes their thousands of files in the background.</summary>
    internal Task Remove()
    {
        if (HasFiles) Directory.Move(_root, _root + RemovedSuffix + Guid.NewGuid().ToString("N"));
        return Task.Run(DeleteRemoved);
    }

    /// <summary>Also finishes a removal that was cut off, such as when Studio closed.</summary>
    internal void DeleteRemoved()
    {
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(Path.GetDirectoryName(_root)!, Path.GetFileName(_root) + RemovedSuffix + "*"))
                DeleteFolder(new(folder));
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.TraceWarning("Old voice training files remain: {0}", error.Message); }
    }

    /// <summary>Directory.Delete stops at read-only files and at the folder links that uv makes. Links are removed, never followed.</summary>
    private static void DeleteFolder(DirectoryInfo folder)
    {
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            bool link = (item.Attributes & FileAttributes.ReparsePoint) != 0;
            if (item is DirectoryInfo child && !link) { DeleteFolder(child); continue; }
            if (!link && (item.Attributes & FileAttributes.ReadOnly) != 0) item.Attributes = FileAttributes.Normal;
            item.Delete();
        }
        folder.Attributes = FileAttributes.Directory;
        folder.Delete();
    }

    /// <summary>Writes the model files to an existing folder.</summary>
    internal async Task TrainAsync(string audio, string output, int epochs, Action<TrainingProgress> progress, CancellationToken cancellation)
    {
        if (!IsInstalled) throw new InvalidOperationException("Set up voice training first.");
        progress(new("prepare", 0));
        await RunAsync(Script("train", "--audio", audio, "--output", output, "--epochs", epochs.ToString(CultureInfo.InvariantCulture)),
            "Training stopped before it finished.", line =>
            {
                if (ReadProgress(line) is { } step) progress(step);
            }, cancellation).ConfigureAwait(false);
        if (!File.Exists(Path.Combine(output, ModelFile)) || !File.Exists(Path.Combine(output, SoundsFile)))
            throw new InvalidOperationException("Training finished without a voice. Try again.");
    }

    internal static TrainingProgress? ReadProgress(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("stage", out var stage) || stage.GetString() is not ("prepare" or "train")) return null;
            int done = root.GetProperty("done").GetInt32(), total = root.GetProperty("total").GetInt32();
            return total > 0 && done >= 0 ? new(stage.GetString()!, (int)Math.Min(100, 100L * done / total)) : null;
        }
        // Libraries can print their own lines.
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return null; }
    }

    /// <summary>The process that changes live speech into a trained voice. It speaks the same protocol as the other voice hosts.</summary>
    internal ProcessStartInfo ConvertCommand(string model) => Script("convert", "--model", model);

    private ProcessStartInfo Script(string action, params string[] arguments)
    {
        // Isolated mode ignores the person's own Python settings and packages.
        var start = new ProcessStartInfo(Python) { WorkingDirectory = _root };
        foreach (string argument in (string[])["-I", "-X", "utf8", "-W", "ignore", Path.Combine(_scripts, "studio_voice.py"), action, "--rvc", RvcFolder, .. arguments])
            start.ArgumentList.Add(argument);
        if (AllowProcessor) start.ArgumentList.Add("--cpu");
        return start;
    }

    private ProcessStartInfo Tool(string uv, params string[] arguments)
    {
        var start = new ProcessStartInfo(uv, arguments) { WorkingDirectory = _root };
        foreach (string name in start.Environment.Keys.Where(name => name.StartsWith("UV_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("PIP_", StringComparison.OrdinalIgnoreCase) || name.Equals("VIRTUAL_ENV", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        start.Environment["UV_NO_CONFIG"] = "1";
        start.Environment["UV_CACHE_DIR"] = Cache;
        start.Environment["UV_PYTHON_INSTALL_DIR"] = Path.Combine(_root, "python");
        start.Environment["UV_PYTHON_PREFERENCE"] = "only-managed";
        // Keep this Python private: no registry entry and nothing on PATH.
        start.Environment["UV_PYTHON_INSTALL_REGISTRY"] = "0";
        start.Environment["UV_PYTHON_INSTALL_BIN"] = "0";
        start.Environment["UV_HTTP_TIMEOUT"] = "120";
        return start;
    }

    private static async Task RunAsync(ProcessStartInfo start, string failure, Action<string>? line, CancellationToken cancellation)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardOutputEncoding = start.StandardErrorEncoding = new UTF8Encoding(false);
        using var process = Process.Start(start) ?? throw new InvalidOperationException(failure);
        try
        {
            // Leave the processor to the stream, the controller and other apps.
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var errors = new StringBuilder();
            var reading = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync(cancellation).ConfigureAwait(false) is { } text)
                {
                    errors.AppendLine(text);
                    if (errors.Length > 8000) errors.Remove(0, errors.Length - 4000);
                }
            }, CancellationToken.None);
            while (await process.StandardOutput.ReadLineAsync(cancellation).ConfigureAwait(false) is { } text) line?.Invoke(text);
            await reading.ConfigureAwait(false);
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
            if (process.ExitCode == 0) return;
            string last = errors.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
            // Exit code 2 is the script's own message, written for people.
            bool readable = process.ExitCode == 2 && start.ArgumentList.Contains("--rvc");
            Trace.TraceWarning("Voice training step failed: {0}", errors);
            throw new InvalidOperationException(readable && last.Length > 0 ? last : last.Length is > 0 and <= 300 ? $"{failure} ({last})" : failure);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    private static long FolderBytes(string folder)
    {
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                total += file.Length;
        }
        // Files come and go while packages unpack.
        catch (IOException) { }
        return total;
    }
}
