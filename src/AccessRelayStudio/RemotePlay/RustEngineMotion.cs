using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal sealed record EngineMovement(IVisionGamePlugin Plugin, JsonElement Settings,
    ControlId Control = 0, IVisionAutopilotSession? Pilot = null);

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_engine_stage_policy_v1(ulong id, ulong generation, in byte config, nuint length);

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct PolicyStatus
    {
        public ulong Epoch, Owner;
        public long Sequence, At;
        public uint Flags, Roles;
        public double X, Y, TargetX, TargetY;
        public uint First, Second, Third, Fourth;
        public uint MessageSize;
        public fixed byte Message[512];
        public uint GoalSize;
        public fixed byte Goal[128];
        public uint DisplaySize;
        public fixed byte Display[64];

        public string? ReadDisplay()
        {
            if (DisplaySize == 0) return null;
            if (DisplaySize > 64) throw new InvalidDataException("Invalid policy display record.");
            fixed (byte* ptr = Display)
                return Convert.ToBase64String(new ReadOnlySpan<byte>(ptr, (int)DisplaySize));
        }

        public string ReadMessage()
        {
            if (MessageSize > 512) throw new InvalidDataException("Invalid movement status.");
            fixed (byte* ptr = Message) return Encoding.UTF8.GetString(ptr, (int)MessageSize);
        }

        public string ReadGoal()
        {
            if (GoalSize > 128) throw new InvalidDataException("Invalid movement goal.");
            fixed (byte* ptr = Goal) return Encoding.UTF8.GetString(ptr, (int)GoalSize);
        }
    }

    [LibraryImport(Library)]
    internal static partial int ar_engine_policy_status_v1(ulong id, out PolicyStatus value, nuint size);
}

internal sealed partial class RustEngineSession
{
    internal PolicyStatus ReadMovement()
    {
        ThrowIfFailed(ar_engine_policy_status_v1(Id, out var status, (nuint)Marshal.SizeOf<PolicyStatus>()),
            nameof(ar_engine_policy_status_v1));
        return status;
    }

    // The installed add-on only selects action names and tuning. Studio supplies
    // the exact installed source at setup. The live API cannot pass Lua source.
    private IEnumerable<object> Actions(InstalledGamePlugins installed, IAutopilotActionSession owner)
    {
        var available = ControllerActionResolver.Actions(installed.Plugins).ToArray();
        foreach (var spec in owner.RequestedActions.Take(129))
        {
            var candidate = available.FirstOrDefault(a => a.Action.Id == spec.ActionId &&
                (a.Plugin.Id == spec.PluginId || a.Action.FormerPluginId == spec.PluginId));
            if (candidate.Action is not { Kind: PluginControllerActionKind.LuaScript, Script: { } script }) continue;
            var saved = _settings.Profile.LuaScripts.GetValueOrDefault(script.Id);
            var tuning = script.Tuning;
            foreach (var (name, value) in tuning)
                tuning = tuning.SetItem(name, saved?.Tuning.GetValueOrDefault(name, value) ?? value);
            if (spec.Parameters.Keys.Any(k => !tuning.ContainsKey(k))) continue;
            tuning = tuning.SetItems(spec.Parameters);
            int hold = spec.HoldTiming is { } key ? (int)Math.Clamp(tuning.GetValueOrDefault(key), 0, 1000) : 0;
            yield return new { key = spec.Key, hold, code = new
            {
                source = script.Source, tuning, signals = Array.Empty<string>(),
                constants = RecordedLua.Constants(script.Source).Take(8).Select(k => new object[] { k.Duration, k.Header, k.Data })
            }};
        }
    }

    private void StagePolicies(ulong engine, CancellationToken stop, EngineVisionPlan plan, bool scene)
    {
        if (plan.Installed is not { } installed)
        {
            if (plan.Movement is not null) throw new InvalidOperationException("The movement package is unavailable.");
            return;
        }
        void BindPolicy(IVisionGamePlugin plugin, uint role, JsonElement settings, int? slot, IEnumerable<object> actions)
        {
            stop.ThrowIfCancellationRequested();
            using var image = installed.OpenPolicy(plugin);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id = plugin.Id, role, path = image.Name, settings, slot, actions });
            ThrowIfFailed(ar_engine_stage_policy_v1(engine, _generation, in bytes[0], (nuint)bytes.Length), nameof(ar_engine_stage_policy_v1));
            stop.ThrowIfCancellationRequested();
        }

        if (plan.Movement is { } movement)
        {
            if (movement.Pilot is { } pilot)
            {
                if (plan.Mode != EngineVisionMode.Live || movement.Plugin is not IVisionAutopilotPlugin provider)
                    throw new InvalidOperationException("Autopilot requires an installed offline policy and a live predictor.");
                var set = provider.AutopilotModels;
                var root = installed.CaptureModelsDirectory(set)
                    ?? Path.Combine(AppContext.BaseDirectory, "CaptureModels", set.Id);
                Stage(engine, stop, "hudDetector", Path.Combine(root, "text-det.onnx"), set.TextDetectorSha256, VisionExecutionProvider.Cpu);
                Stage(engine, stop, "hudRecognizer", Path.Combine(root, "text-rec.onnx"), set.TextRecognizerSha256, VisionExecutionProvider.Cpu);
                if (pilot is not INativePolicySession native)
                    throw new InvalidOperationException("Install the matching native offline policy package.");
                BindPolicy(movement.Plugin, 2, native.ExportNativeSettings(), null,
                    pilot is IAutopilotActionSession action ? Actions(installed, action) : []);
            }
            else
            {
                if (movement.Plugin is not IVisionMovementPlugin || movement.Control == 0 || movement.Plugin.Id != plan.MovementId)
                    throw new InvalidOperationException("Choose a hold control and its movement policy.");
                BindPolicy(movement.Plugin, 1, movement.Settings, null, []);
            }
        }
        if (!scene) return;
        var keys = SignalKeys(_settings.Profile);
        for (int i = 0; i < keys.Length; i++)
        {
            var plugin = installed.Plugins.SingleOrDefault(candidate => candidate.Id == keys[i] && candidate is IControllerPoseProvider)
                ?? throw new InvalidOperationException("A configured pose signal has no installed provider.");
            BindPolicy(plugin, 4, JsonSerializer.SerializeToElement(new { }), i, []);
        }
    }
}
