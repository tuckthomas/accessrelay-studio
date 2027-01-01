using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private VisionObjectLibrary? _objectLibrary;
    private VisionObjectLibrary Objects => _objectLibrary ??= new(DesktopEnvironment.GamePackDirectory,
        () => _installedPlugins?.ObjectManifests() ?? []);

    // A mode change or rollback reaches the next frame. Only a new model needs time to load.
    private void ApplyObjectPolicy(VisionExecutionProvider provider)
    {
        if (_session is { } session) session.ObjectPolicy = new(Objects, _installedPlugins?.ObjectConsumers() ?? [], provider);
    }

    private object ObjectState()
    {
        var provider = _settings.ExecutionProvider;
        var modes = Objects.Modes();
        var live = _session?.ObjectTelemetry ?? VisionObjectTelemetry.Off;
        static object? Time(RtmoTiming? timing) => timing is null ? null : new { timing.Count, timing.MedianMs, timing.P95Ms };
        return new
        {
            provider = provider == VisionExecutionProvider.Cuda ? "CUDA" : "CPU",
            capturing = _session?.Status.Running == true, busy = _poseWork != null, progress = _poseProgress,
            selected = VisionObjectModes.Name(modes.Default),
            live = new
            {
                state = live.State.ToString().ToLowerInvariant(), live.ModelId, live.Provider, live.Reason, live.Consumers, live.Admitted,
                live.Completed, live.QueueDrops, live.StaleDrops, live.OutOfOrder, live.HistoryGaps, live.Reads, live.LateReads,
                live.MetricsAvailable, live.ThumbnailDrops, live.InferenceDrops,
                live.Inference, live.CaptureToUse, live.Copy
            },
            games = (_installedPlugins?.ObjectConsumers() ?? []).GroupBy(c => c.Addon.Key).Select(group =>
            {
                var installed = Objects.Installed(group.Key);
                var manifest = installed ?? Objects.For(group.Key);
                return new
                {
                    key = group.Key, name = group.First().Addon.Name,
                    selected = modes.Overrides.TryGetValue(group.Key, out var mode) ? VisionObjectModes.Name(mode) : "inherit",
                    model = manifest is null ? null : new
                    {
                        id = manifest.ModelId, manifest.License, manifest.Classes, width = manifest.Input!.Width, height = manifest.Input.Height,
                        imported = installed is not null, cpuBudgetMs = manifest.CpuBudgetMs,
                        cuda = Time(Objects.Result(VisionExecutionProvider.Cuda, manifest)), cpu = Time(Objects.Result(VisionExecutionProvider.Cpu, manifest))
                    },
                    addons = group.Select(c => new
                    {
                        c.Addon.PluginId, name = c.Addon.PluginName,
                        selected = modes.Overrides.TryGetValue(c.Addon.PluginKey, out var own) ? VisionObjectModes.Name(own) : "inherit",
                        effective = VisionObjectModes.Name(modes.For(c.Addon)),
                        comparison = _installedPlugins?.ObjectComparison(c.Addon.PluginId)
                    }).OrderBy(a => a.name).ToArray()
                };
            }).OrderBy(g => g.name).ToArray()
        };
    }

    internal async Task<object> ObjectCommandAsync(string action, JsonElement args)
    {
        if (action == "app.objectSettings") return ObjectState();
        var consumers = _installedPlugins?.ObjectConsumers() ?? [];
        if (action == "app.objectModeSet")
        {
            // Allow this during a benchmark. Rollback must never wait.
            string game = args.Text("game"), key = game;
            if (args.TryGetProperty("pluginId", out _))
            {
                string plugin = args.Text("pluginId");
                key = consumers.FirstOrDefault(c => c.Addon.Key == game && c.Addon.PluginId == plugin).Addon?.PluginKey
                    ?? throw new InvalidDataException("Choose an installed add-on that uses object detection.");
            }
            else if (game.Length > 0 && !consumers.Any(c => c.Addon.Key == game))
                throw new InvalidDataException("Choose an installed game that uses object detection.");
            Objects.SaveModes(Objects.Modes().With(key, args.Text("mode")));
            ApplyObjectPolicy(_settings.ExecutionProvider);
            return ObjectState();
        }
        if (_poseWork != null) throw new InvalidOperationException("Wait for the current model operation to finish.");
        using var work = _poseWork = new CancellationTokenSource();
        var ct = work.Token;
        try
        {
            if (action == "app.objectImport")
            {
                if (await OpenJsonPicker().PickSingleFileAsync() is not { } file) return ObjectState();
                _poseProgress = "Checking the detector…";
                await Task.Run(() =>
                {
                    var title = VisionObjectManifest.Parse(File.ReadAllBytes(file.Path)).TitleKey;
                    if (!consumers.Any(c => c.Addon.Key == title))
                        throw new InvalidDataException("Install an add-on that uses object detection for this game first.");
                    Objects.Import(file.Path, ct);
                }, ct);
            }
            else if (action == "app.objectRemove") Objects.Remove(Game());
            else if (action == "app.objectBenchmark")
            {
                RequireIdleForBenchmark();
                var manifest = Objects.For(Game()) ?? throw new InvalidOperationException("Import a detector for this game first.");
                var session = _session?.Status.Running == true ? _session : null;
                bool cuda = _settings.ExecutionProvider == VisionExecutionProvider.Cuda;
                await Task.Run(async () =>
                {
                    var frames = await BenchmarkFramesAsync(session, ct);
                    string source = session == null ? "Synthetic test frame" : "Live capture";
                    // The CPU result decides whether the processor can take over from CUDA.
                    foreach (var provider in new[] { VisionExecutionProvider.Cuda, VisionExecutionProvider.Cpu })
                    {
                        if (provider == VisionExecutionProvider.Cuda ? !cuda : manifest.Fp32 is null) continue;
                        _poseProgress = $"Timing {manifest.ModelId} on {(provider == VisionExecutionProvider.Cuda ? "CUDA" : "the CPU")}…";
                        Objects.AddResult(provider, source, VisionObjectBenchmark.Measure(Objects, manifest, provider, frames, 100, ct));
                    }
                }, ct);
            }
            else throw new InvalidDataException("Unknown detector action.");
            ApplyObjectPolicy(_settings.ExecutionProvider);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _poseWork = null;
            _poseProgress = "";
        }
        return ObjectState();

        string Game()
        {
            string game = args.Text("game");
            return consumers.Any(c => c.Addon.Key == game) ? game : throw new InvalidDataException("Choose an installed game that uses object detection.");
        }
    }
}
