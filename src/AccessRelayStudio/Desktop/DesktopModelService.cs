using System.Net.Http;
using System.Text.Json;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Diagnostics;

namespace AccessRelayStudio.Desktop;

/// <summary>Finds, downloads, tests and removes the AI models that Studio can run. Called from the interface thread.</summary>
/// <param name="voiceBusy">Whether live voice may be using a model file.</param>
/// <param name="changed">Called after the installed models change.</param>
/// <param name="packages">Other voice downloads to list, which install themselves.</param>
internal sealed class DesktopModelService(Func<bool> voiceBusy, Action changed, IVoiceModelPackage[] packages, HttpClient? http = null) : IDisposable
{
    private const int PageSize = 30, DetailsLimit = 100;
    private static readonly string MusicRemovalPath = Path.Combine(AppContext.BaseDirectory, "DialogueSeparation", "mrx.int8.onnx");
    private static readonly TimeSpan HardwareAge = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http = http ?? new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly CancellationTokenSource _stop = new();
    private readonly InstalledAudioModels _installed = VoiceModelOption.Downloads;
    private readonly Dictionary<string, Speed> _speeds = [];
    // Only files that Studio listed itself can be installed. The interface sends back their site and id.
    private readonly Dictionary<(string Site, string Id), InstalledAudioModel> _offered = [];
    private readonly Dictionary<(string Site, string Repository), ModelDetails> _details = [];
    private readonly SemaphoreSlim _detailSlots = new(6);
    private ModelHubClient? _client;
    private CancellationTokenSource? _search, _jobStop;
    private PcHardware? _hardware;
    private DateTime _hardwareAt;
    private Job? _job;
    private bool _cleaned;

    private sealed record Speed(double TypicalMs, double SlowMs, string Verdict);

    private sealed class Job(string id, string name, string stage)
    {
        internal readonly string Id = id, Name = name;
        internal volatile string Stage = stage;
        internal long Bytes, Total;
        internal string? Error;
        internal bool Running = true;

        internal void Report(string stage, long bytes, long total)
        {
            Stage = stage;
            Interlocked.Exchange(ref Total, total);
            Interlocked.Exchange(ref Bytes, bytes);
        }
    }

    internal bool Busy => _job?.Running == true;
    // Kept, because it remembers the files it has already checked.
    private ModelHubClient Client => _client ??= new(_http);

    internal async Task<object?> InvokeAsync(string action, JsonElement args)
    {
        ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
        switch (action)
        {
            case "load":
                if (!_cleaned) { _cleaned = true; if (!Busy) _installed.RemoveOldDownloads(DateTime.UtcNow); }
                if (_hardware is null || !Busy && DateTime.UtcNow - _hardwareAt > HardwareAge)
                {
                    _hardware = await Task.Run(ReadHardware);
                    _hardwareAt = DateTime.UtcNow;
                }
                return State();
            case "search": return await SearchAsync(Site(args), args.Text("category", "voice"), args.Text("query"), args.Number("limit", PageSize), args.Text("sort", "downloads"));
            case "files": return await FilesAsync(Site(args), args.Text("repository"));
            case "support": return await SupportAsync(Site(args), args.GetProperty("repositories").Read<string[]>());
            case "details": return await DetailsAsync(Site(args), args.GetProperty("repositories").Read<string[]>());
            case "install": StartInstall(args.Text("id"), args.Text("site")); return State();
            case "test": StartTest(args.Text("id")); return State();
            case "cancel": _jobStop?.Cancel(); return State();
            case "remove": Remove(args.Text("id")); return State();
            case "sourceOpen":
                if (Package(args.Text("id")) is { } listed) { await Windows.System.Launcher.LaunchUriAsync(new Uri(listed.SourceUrl)); return null; }
                string repository = args.Text("repository");
                if (!ModelHubClient.ValidRepository(repository)) throw new InvalidDataException("Choose a listed model.");
                await Windows.System.Launcher.LaunchUriAsync(new Uri(Site(args).Home + repository));
                return null;
            default: throw new InvalidDataException("Unknown model action.");
        }
    }

    private static ModelSite Site(JsonElement args) => ModelSite.Find(args.Text("site", AudioModelFile.HuggingFace));

    private IVoiceModelPackage? Package(string id) => packages.FirstOrDefault(package => package.Id == id);

    private static PcHardware ReadHardware()
    {
        var reading = SystemPerformanceMonitor.ReadOnce();
        long free = 0;
        try { free = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory)!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new(reading.GpuName, (long)(reading.VramTotalBytes ?? 0), (long)(reading.VramUsedBytes ?? 0),
            (long)(reading.MemoryTotalBytes ?? 0), Environment.ProcessorCount, free,
            File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")));
    }

    private object State()
    {
        var pc = _hardware ?? throw new InvalidOperationException("Load the model list first.");
        var downloaded = _installed.Read();
        var listed = AudioModelCatalog.Listings.Select(listing =>
        {
            bool script = ScriptInstalled(listing);
            var download = downloaded.FirstOrDefault(model => model.Id == listing.Id);
            bool installed = script || (listing.Family == AudioModelCatalog.MusicRemoval ? File.Exists(MusicRemovalPath) : download is not null);
            return Item(listing.ToInstall() with { File = download?.File ?? listing.File }, listing.Summary, installed, removable: installed && !script, pc, listing.Origin);
        });
        var community = downloaded.Where(model => AudioModelCatalog.Listings.All(listing => listing.Id != model.Id))
            .Select(model => Item(model, $"Added from {ModelSite.All.FirstOrDefault(site => site.Id == model.File.Site)?.Name ?? "another site"}. AccessRelay hasn’t checked this upload.", installed: true, removable: true, pc));
        return new
        {
            hardware = new { pc.GpuName, pc.GpuBytes, pc.MemoryBytes, pc.FreeDiskBytes, pc.HasVulkan },
            families = AudioModelCatalog.GgufFamilies.Select(family => new { family.Name, family.Purpose }).ToArray(),
            models = listed.Concat(packages.Select(package => PackageItem(package, pc))).Concat(community).ToArray(),
            job = _job is { } job ? new { job.Id, job.Name, job.Stage, bytes = Interlocked.Read(ref job.Bytes), total = Interlocked.Read(ref job.Total), job.Running, job.Error } : null
        };
    }

    private static object PackageItem(IVoiceModelPackage package, PcHardware pc) => new
    {
        package.Id, package.Name, package.Summary, package.Purpose, package.License, package.Bytes, package.InstalledBytes, packaged = true,
        package.Installed, removable = package.CanRemove, testable = false, fit = package.Rate(pc)
    };

    private object Item(InstalledAudioModel model, string? summary, bool installed, bool removable, PcHardware pc, ModelOrigin? origin = null)
    {
        var family = AudioModelCatalog.Family(model.Family)!;
        return new
        {
            model.Id, model.Name, summary, purpose = family.Purpose, model.License, model.File.Site, model.File.Repository, file = model.File.Path, bytes = model.TotalBytes,
            installed, removable, testable = installed && family.Purpose == AudioModelCatalog.LiveVoice,
            published = origin?.Published, original = origin is not null && origin.Repository != model.File.Repository,
            fit = ModelHardware.Rate(family, model.TotalBytes, _installed.HasEngine, installed, pc), speed = _speeds.GetValueOrDefault(model.Id)
        };
    }

    /// <summary>Whether the PowerShell setup command installed this model. Studio uses those copies but never deletes them.</summary>
    private static bool ScriptInstalled(AudioModelListing listing) => ScriptOption(listing) is not null;

    private static VoiceModelOption? ScriptOption(AudioModelListing listing)
    {
        if (listing.ScriptInstallPath is not { } relative) return null;
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "NeuralVoice", relative));
        return VoiceModelOption.Installed().FirstOrDefault(option => option is { Download: null, ModelFile: { } file } && Path.GetFullPath(Path.Combine(option.PathOnDisk, file)) == path);
    }

    private async Task<object> SearchAsync(ModelSite site, string category, string query, int limit, string sort)
    {
        _search?.Cancel();
        using var search = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _search = search;
        try
        {
            var found = await Client.SearchAsync(site, category, query, limit, search.Token, sort);
            return new { results = found, more = found.Length >= limit && limit < 96 };
        }
        finally { if (ReferenceEquals(_search, search)) _search = null; }
    }

    private async Task<object> SupportAsync(ModelSite site, string[] repositories)
    {
        if (repositories.Length > DetailsLimit) throw new InvalidDataException("Ask for fewer models at once.");
        return new { support = await Task.WhenAll(repositories.Distinct().Select(async repository =>
        {
            ModelSupport answer;
            try { answer = await Client.SupportAsync(site, repository, _stop.Token); }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException) { answer = ModelSupport.Unknown; }
            return new { id = repository, answer.State, answer.Reason };
        })) };
    }

    /// <summary>Descriptions and scan results, kept for as long as Studio is open. An upload that can't be read has no scan state.</summary>
    private async Task<object> DetailsAsync(ModelSite site, string[] repositories)
    {
        if (repositories.Length > DetailsLimit) throw new InvalidDataException("Ask for fewer models at once.");
        var client = Client;
        var found = await Task.WhenAll(repositories.Distinct().Select(async repository =>
        {
            if (_details.TryGetValue((site.Id, repository), out var known)) return known;
            await _detailSlots.WaitAsync(_stop.Token);
            try { return _details[(site.Id, repository)] = await client.DetailsAsync(site, repository, _stop.Token); }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException) { return new(repository, null, new("failed", [])); }
            finally { _detailSlots.Release(); }
        }));
        return new { details = found };
    }

    private async Task<object> FilesAsync(ModelSite site, string repository)
    {
        var pc = _hardware ?? throw new InvalidOperationException("Load the model list first.");
        var found = await Client.FilesAsync(site, repository, _stop.Token);
        var installed = _installed.Read();
        return new
        {
            found.Model, found.Truncated,
            files = found.Files.Select(item =>
            {
                // The same file as a built-in listing keeps that listing's name and id.
                var listing = AudioModelCatalog.Listings.FirstOrDefault(entry => entry.File.Sha256 == item.File.Sha256);
                var model = new InstalledAudioModel(1, listing?.Id ?? InstalledAudioModels.IdFor(item.File),
                    listing?.Name ?? Path.GetFileNameWithoutExtension(item.File.Name), item.Family, listing?.License ?? found.Model.License, item.File, listing?.Extras);
                _offered[(site.Id, model.Id)] = model;
                bool has = installed.Any(entry => entry.Id == model.Id) || listing is not null && ScriptInstalled(listing)
                    || model.Family == AudioModelCatalog.MusicRemoval && File.Exists(MusicRemovalPath);
                return new
                {
                    model.Id, model.Name, file = item.File.Path, bytes = model.TotalBytes, installed = has,
                    fit = ModelHardware.Rate(AudioModelCatalog.Family(model.Family)!, model.TotalBytes, _installed.HasEngine, has, pc)
                };
            }).ToArray()
        };
    }

    private void StartInstall(string id, string site)
    {
        RequireNoJob();
        if (Package(id) is { } package) { StartPackage(package); return; }
        var listing = AudioModelCatalog.Listings.FirstOrDefault(entry => entry.Id == id);
        // A site means the file was chosen from that site's own list, even when Studio also lists the same file.
        var model = site.Length == 0 && listing is not null ? listing.ToInstall()
            : _offered.GetValueOrDefault((site, id)) ?? throw new InvalidDataException("Open the model’s files again, then choose Install.");
        bool music = model.Family == AudioModelCatalog.MusicRemoval;
        if (music ? File.Exists(MusicRemovalPath) : _installed.Read().Any(entry => entry.Id == id) || listing is not null && ScriptInstalled(listing))
            throw new InvalidOperationException("This model is already installed.");
        var pc = _hardware = ReadHardware();
        _hardwareAt = DateTime.UtcNow;
        if (ModelHardware.Rate(AudioModelCatalog.Family(model.Family)!, model.TotalBytes, _installed.HasEngine, installed: false, pc) is { Level: "no" } fit)
            throw new InvalidOperationException(fit.Reason);
        Start(new(id, model.Name, "model") { Total = model.TotalBytes }, (job, token) =>
            music ? _installed.InstallFileAsync(Client, model.File, MusicRemovalPath, job.Report, token)
                : _installed.InstallAsync(Client, model, job.Report, token), changed);
    }

    private void StartPackage(IVoiceModelPackage package)
    {
        if (package.Installed) throw new InvalidOperationException(package.Name + " is already installed.");
        var pc = _hardware = ReadHardware();
        _hardwareAt = DateTime.UtcNow;
        if (package.Rate(pc) is { Level: "no" } fit) throw new InvalidOperationException(fit.Reason);
        Start(new(package.Id, package.Name, "model") { Total = package.Bytes }, (job, token) => package.InstallAsync(job.Report, token), changed);
    }

    private void StartTest(string id)
    {
        RequireNoJob();
        if (voiceBusy()) throw new InvalidOperationException("Stop voice processing before testing a model.");
        var option = AudioModelCatalog.Listings.FirstOrDefault(entry => entry.Id == id) is { } listing && ScriptOption(listing) is { } script ? script
            : VoiceModelOption.Installed().FirstOrDefault(entry => entry.Download?.Id == id) ?? throw new InvalidDataException("Install this model before testing it.");
        _speeds.Remove(id);
        Speed? speed = null;
        Start(new(id, option.Name, "test"), async (_, token) =>
        {
            var (typical, slow) = await NeuralVoiceWorker.MeasureAsync(option, token).ConfigureAwait(false);
            speed = new(typical, slow, slow <= 110 ? "good" : slow <= 160 ? "tight" : "no");
        }, () => _speeds[id] = speed!);
    }

    private async void Start(Job job, Func<Job, CancellationToken, Task> work, Action finished)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _job = job;
        _jobStop = stop;
        try
        {
            await Task.Run(() => work(job, stop.Token), stop.Token);
            _job = null;
            if (!_stop.IsCancellationRequested) finished();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { _job = null; }
        catch (OperationCanceledException) { job.Error = "The model stopped responding."; }
        catch (Exception error) { job.Error = error.Message; }
        finally { job.Running = false; _jobStop = null; }
    }

    private void Remove(string id)
    {
        RequireNoJob();
        if (voiceBusy()) throw new InvalidOperationException("Stop voice processing before removing a model.");
        if (Package(id) is { } package) package.Remove();
        else if (id == AudioModelCatalog.MusicRemoval) File.Delete(MusicRemovalPath);
        else _installed.Remove(id);
        _speeds.Remove(id);
        _job = null;
        changed();
    }

    private void RequireNoJob()
    {
        if (Busy) throw new InvalidOperationException("Wait for the current model download or test to finish.");
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _http.Dispose();
    }
}
