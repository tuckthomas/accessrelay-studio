using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ScriptTick
    {
        public long Ms;
        public Physical Input;
        public Pad Manual;
        public uint External, Flags;
        public fixed double Signals[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ScriptOutcome
    {
        public Pad Pad;
        public uint Control, Kind, Phase;
        public long Elapsed, Duration;
        public uint Flags, Completed, Failed;
        public fixed byte Sound[16];
        public uint LuaUs, GcUs;
        public Guid SoundId()
        {
            fixed (byte* value = Sound) return new Guid(new ReadOnlySpan<byte>(value, 16), bigEndian: true);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ScriptTelemetry
    {
        public ScriptOutcome Latest;
        public ulong Epoch;
        public long At;
        public ulong Completions, Failures;
        public long Started, Ended;
        public uint LastCompleted, MaxVmUs, MaxGcUs, MaxWorkerUs;
        public ulong TotalVmUs, TotalGcUs;
    }

    [LibraryImport(Library)]
    internal static partial int ar_engine_script_status_v1(ulong id, out ScriptTelemetry status, nuint bytes);

    [LibraryImport(Library)]
    private static partial int ar_engine_rehearse_v1(in byte profile, nuint length, in ScriptTick ticks,
        nuint inputSize, ref ScriptOutcome outcomes, nuint outputSize, nuint count);

    internal static VisionControllerAction ResolveAction(StudioProfile profile, VisionControllerAction action)
    {
        if (action.ControllerActionPluginId is not { Length: > 0 } plugin || action.ControllerActionId is not { Length: > 0 } key)
            return action;
        uint mask = 0;
        bool byScript = false;
        foreach (var (control, binding) in profile.Bindings)
        {
            if (!binding.Enabled) continue;
            if (binding.Script == ScriptKind.PluginAction && binding.PluginId == plugin && binding.PluginActionId == key)
                mask |= (uint)control;
            if (binding.Script == ScriptKind.Lua && binding.LuaScriptId is { } id && profile.LuaScripts.TryGetValue(id, out var script) &&
                LuaControllerScript.ReferencedPluginActions(script.Source).Any(a => a.PluginId == plugin && a.ActionId == key))
                byScript = true;
        }
        return action with { TriggerControlsMask = mask, AllowVirtualTrigger = byScript, TriggerControl = null,
            TriggerDirection = null, TriggerPaddle = PaddleButtons.None };
    }

    internal static string[] SignalKeys(StudioProfile profile) =>
        profile.LuaScripts.Values.SelectMany(s => s.PoseSignals?.Keys ?? Enumerable.Empty<string>())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    // Profile resolution, legacy plan decoding and replay extraction are setup work only.
    internal static byte[] ScriptProfile(StudioProfile profile, VisionControllerAction action)
    {
        profile.Validate();
        var scripts = profile.LuaScripts.Values.OrderBy(s => s.Id).ToArray();
        var recordings = profile.Recordings.Values.OrderBy(r => r.Id).ToArray();
        var active = profile.Bindings.Where(b => b.Value.Enabled &&
            b.Value.Script is not (ScriptKind.Passthrough or ScriptKind.PluginAction)).ToArray();
        var kinds = active.Select(b => b.Value.Script).Where(k => k is not (ScriptKind.Lua or ScriptKind.Recorded)).Distinct().ToArray();
        int Index(ScriptBinding binding) => binding.Script switch
        {
            ScriptKind.Lua => Array.FindIndex(scripts, s => s.Id == binding.LuaScriptId),
            ScriptKind.Recorded => Array.FindIndex(recordings, r => r.Id == binding.RecordingId),
            _ => Array.IndexOf(kinds, binding.Script)
        };
        object[] Stages(ScriptKind kind, bool alt) => Trajectory.Build(profile, kind, alt).Select(s =>
            (object)new { duration = s.DurationMs, y = s.RightY, x = s.RightX }).ToArray();
        string[]? expected = action.ControllerActionPluginId is { Length: > 0 } p && action.ControllerActionId is { Length: > 0 } a ? [p, a] : null;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            enabled = profile.ScriptsEnabled,
            bindings = active.Select(b => new { control = (uint)b.Key, kind = (uint)b.Value.Script, consume = b.Value.Consume, index = Index(b.Value) }),
            plans = kinds.Select(k => new { primary = Stages(k, false), alternate = Trajectory.Alternates(k) ? Stages(k, true) : Array.Empty<object>() }),
            recordings = recordings.Select(r => new
            {
                duration = r.DurationMs, channels = (uint)r.Channels,
                frames = r.Frames.Select(f => new { ms = f.TimeMs, buttons = f.State.Buttons,
                    lt = f.State.LeftTrigger, rt = f.State.RightTrigger, lx = f.State.LeftX, ly = f.State.LeftY,
                    rx = f.State.RightX, ry = f.State.RightY })
            }),
            scripts = scripts.Select(s => new
            {
                source = s.Source, tuning = s.Tuning, signals = s.PoseSignals?.Keys ?? Enumerable.Empty<string>(),
                constants = RecordedLua.Constants(s.Source).Take(8).Select(k => new object[] { k.Duration, k.Header, k.Data })
            }),
            signals = SignalKeys(profile), action = expected
        });
    }

    internal static unsafe ScriptOutcome[] Rehearse(StudioProfile profile, VisionControllerAction action, ScriptTick[] ticks)
    {
        if (ticks.Length is 0 or > 100000) throw new ArgumentOutOfRangeException(nameof(ticks));
        _ = ReplayAbi.Value;
        byte[] config = ScriptProfile(profile, action);
        var results = new ScriptOutcome[ticks.Length];
        if (!profile.ScriptsEnabled)
        {
            ticks = (ScriptTick[])ticks.Clone();
            for (int i = 0; i < ticks.Length; ++i) ticks[i].Flags |= 4;
        }
        ThrowIfFailed(ar_engine_rehearse_v1(in config[0], (nuint)config.Length, in ticks[0], (nuint)sizeof(ScriptTick),
            ref results[0], (nuint)sizeof(ScriptOutcome), (nuint)results.Length), nameof(ar_engine_rehearse_v1));
        return results;
    }
}

internal sealed partial class RustEngineSession
{
    internal ScriptTelemetry ReadScripts()
    {
        ThrowIfFailed(ar_engine_script_status_v1(Id, out var value, (nuint)Marshal.SizeOf<ScriptTelemetry>()),
            nameof(ar_engine_script_status_v1));
        return value;
    }
}
