using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private readonly RtmoLibrary _poseLibrary = new(DesktopEnvironment.GamePackDirectory);
    private CancellationTokenSource? _poseWork;
    private volatile string _poseProgress = "";

    private RtmoPolicy PosePolicy(VisionExecutionProvider provider) =>
        new(_poseLibrary, _installedPlugins?.PoseGames() ?? [], provider);

    private VisionAnalysisModels CaptureAnalysis(VisionCaptureModelSet models, VisionExecutionProvider provider,
        RtmoPolicy? policy)
    {
        string id = RequirePlugin().Id;
        var root = _installedPlugins?.ModelDirectory(id);
        return root != null && policy?.For(id) is { } plan
            ? plan.OpenCapture(models, provider, root)
            : new(models, provider, root);
    }

    private object PoseState()
    {
        var provider = _settings.ExecutionProvider;
        var games = _installedPlugins?.PoseGames() ?? [];
        var preferences = _poseLibrary.Preferences();
        var report = _poseLibrary.Results(provider);
        var installed = RtmoModel.All.Where(_poseLibrary.Present).ToArray();
        string Pick(PoseGame game) => RtmoPolicy.Rank(preferences.Choice(game), game.IntervalMs, report?.Samples ?? [], installed)[0].Id;
        return new
        {
            provider = provider == VisionExecutionProvider.Cuda ? "CUDA" : "CPU",
            active = _session?.ActivePoseModel, movement = _session?.MovementPoseModel, capturing = _session?.Status.Running == true,
            busy = _poseWork != null, progress = _poseProgress,
            selected = preferences.Default, measuredAt = report?.MeasuredAt, source = report?.Source,
            models = RtmoModel.All.Select(m => new
            {
                m.Id, m.Size, m.Bytes, installed = installed.Contains(m),
                timing = report?.Samples.FirstOrDefault(s => s.Id == m.Id)
            }).ToArray(),
            games = games.GroupBy(g => g.Key).Select(group => new
            {
                key = group.Key, name = group.First().Name,
                selected = preferences.Overrides.GetValueOrDefault(group.Key, "inherit"),
                choices = group.OrderBy(g => g.IntervalMs).ThenBy(g => g.PluginName)
                    .Select(g => new
                    {
                        g.PluginId, g.PluginName, ms = g.IntervalMs, id = Pick(g),
                        selected = preferences.Overrides.GetValueOrDefault(g.PluginKey, "inherit")
                    }).ToArray()
            }).OrderBy(g => g.name).ToArray()
        };
    }

    private void RequireIdleForBenchmark()
    {
        if (HasActiveTrainingRecording || AssistantBusy || _runtime()?.Autopilot.Active != null ||
            _runtime()?.Movement.Active != null || _runtime()?.NativeStatus.Motion > 0 || _runtime()?.VisionStatus.ShotToken > 0)
            throw new InvalidOperationException("Finish recording or active assistance before testing models.");
    }

    private async Task<List<CapturedCropFrame>> BenchmarkFramesAsync(VisionSession? session, CancellationToken ct)
    {
        List<CapturedCropFrame> frames = [];
        if (session != null)
        {
            _poseProgress = "Sampling the current capture…";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            for (int i = 0; i < 4; i++)
            {
                var frame = await session.CaptureRegionOnceAsync(new(0, 0, 1, 1), deadline.Token);
                if (frame is null) throw new InvalidOperationException("Capture stopped during sampling.");
                frames.Add(frame);
                await Task.Delay(120, ct);
            }
        }
        else
        {
            // A reproducible hardware test when no game is connected.
            // Do not label this as gameplay or persist the input frames.
            byte[] input = new byte[1280 * 720 * 4];
            new Random(42).NextBytes(input);
            frames.Add(new(input, 1280, 720, 1280 * 4, 0));
        }
        return frames;
    }

    internal async Task<object> PoseCommandAsync(string action, JsonElement args)
    {
        if (action == "app.poseSettings") return PoseState();
        if (action == "app.poseCancel")
        {
            _poseWork?.Cancel();
            return PoseState();
        }
        if (_poseWork != null) throw new InvalidOperationException("Wait for the current pose operation to finish.");
        using var work = _poseWork = new CancellationTokenSource();
        var ct = work.Token;
        try
        {
            if (action == "app.poseSelectionSet")
            {
                string game = args.Text("game"), choice = args.Text("model");
                string key = game;
                if (args.TryGetProperty("pluginId", out _))
                {
                    string pluginId = args.Text("pluginId");
                    key = _installedPlugins?.PoseGames().FirstOrDefault(g => g.Key == game && g.PluginId == pluginId)?.PluginKey
                        ?? throw new InvalidDataException("Choose an installed pose add-on for this game.");
                }
                else if (game.Length > 0 && _installedPlugins?.PoseGames().Any(g => g.Key == game) != true)
                    throw new InvalidDataException("Choose an installed game that uses pose detection.");
                var next = _poseLibrary.Preferences().With(key, choice);
                if (choice is not ("auto" or "inherit"))
                {
                    var model = RtmoModel.Require(choice);
                    _poseProgress = $"Preparing {model.Id}…";
                    await Task.Run(() => _poseLibrary.EnsureAsync(model, ct), ct);
                }
                ct.ThrowIfCancellationRequested();
                _poseLibrary.SavePreferences(next);
            }
            else if (action == "app.poseBenchmark")
            {
                var provider = _settings.ExecutionProvider;
                RequireIdleForBenchmark();
                var session = _session?.Status.Running == true ? _session : null;
                await Task.Run(async () =>
                {
                    foreach (var model in RtmoModel.All)
                    {
                        _poseProgress = $"Preparing {model.Id}…";
                        await _poseLibrary.EnsureAsync(model, ct);
                    }
                    var frames = await BenchmarkFramesAsync(session, ct);
                    List<RtmoTiming> samples = [];
                    foreach (var model in RtmoModel.All)
                    {
                        _poseProgress = $"Timing {model.Id} ({samples.Count + 1} of 4)…";
                        samples.Add(RtmoBenchmark.Measure(_poseLibrary, model, provider, frames, 40, ct));
                    }
                    ct.ThrowIfCancellationRequested();
                    var report = new RtmoReport(provider, RtmoReport.DeviceKey(provider), DateTimeOffset.UtcNow,
                        session == null ? "Synthetic test frame" : "Live capture", samples.ToArray());
                    _poseLibrary.SaveResults(report);
                    await IndexPoseReportAsync(report);
                }, ct);
            }
            else throw new InvalidDataException("Unknown pose action.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _poseWork = null;
            _poseProgress = "";
        }
        return PoseState();
    }
}
