using System.Text;

namespace AccessRelayStudio.Core;

// Persisted version 1-5 names and public signatures are also used by previously installed
// extensions. They decode saved inputs only. New controller profiles have no timing table.
public enum ScriptKind { Passthrough, Rhythm, IntentionalMiss, Moving, Stepback, Recorded, Lua, PluginAction }
public enum ShotVariant { Rhythm, MissEarly, MissLate, Moving, Stepback }

public sealed record ScriptTiming(
    int StartDelay, int DownSweep, int DownHold, int UpSweep,
    int UpHold, int CenterHold, int Flick, int Settle,
    short FlickX, short FlickY)
{
    // Some version 1–5 documents omitted unchanged fields inside their timing rows.
    // Only the serializer can fill in those wire values. This does not create any rows.
    [System.Text.Json.Serialization.JsonConstructor]
    private ScriptTiming() : this(0, 0, 512, 80, 48, 120, 64, 240, 0, -32767) { }

    public const int MaxMs = 10000;

    public void Validate()
    {
        Check(nameof(StartDelay), StartDelay, 0);
        if (DownSweep != 0)
            Check(nameof(DownSweep), DownSweep, 3);
        Check(nameof(DownHold), DownHold, 1);
        Check(nameof(UpSweep), UpSweep, 4);
        Check(nameof(UpHold), UpHold, 1);
        Check(nameof(CenterHold), CenterHold, 1);
        Check(nameof(Flick), Flick, 1);
        Check(nameof(Settle), Settle, 1);
    }

    private static void Check(string field, int value, int min)
    {
        if (value < min || value > MaxMs)
            throw new InvalidDataException($"{field} must be between {min} and {MaxMs} ms.");
    }
}

public readonly record struct StickPhase(string Label, int DurationMs, short RightY, short? RightX = null);

/// <summary>Compatibility decoder for the original serialized stick phases.</summary>
public static class Trajectory
{
    private static readonly short[] DownPoints = [-8192, -16384, -24575];
    private static readonly short[] UpPoints = [-24575, -8192, 8192, 24575];

    public static IReadOnlyList<StickPhase> Build(StudioProfile profile, ScriptKind script, bool lateMiss = false) =>
        script == ScriptKind.Passthrough ? [] : Build(profile, VariantFor(script, lateMiss));

    public static IReadOnlyList<StickPhase> Build(StudioProfile profile, ShotVariant variant)
    {
        var timing = profile.GetTiming(variant);
        timing.Validate();
        var phases = new List<StickPhase>();
        if (timing.StartDelay > 0)
            phases.Add(new("Start delay", timing.StartDelay, 0));
        if (variant == ShotVariant.Stepback)
        {
            short? x = timing.FlickX == 0 ? null : timing.FlickX;
            phases.Add(new("Stepback flick", timing.Flick, timing.FlickY, x));
            phases.Add(new("Stepback settle", timing.Settle, 0, x.HasValue ? (short)0 : null));
        }
        if (timing.DownSweep > 0)
            AddSweep(phases, "Down sweep", timing.DownSweep, DownPoints);
        phases.Add(new("Down hold", timing.DownHold, -32767));
        AddSweep(phases, "Up sweep", timing.UpSweep, UpPoints);
        phases.Add(new("Up hold", timing.UpHold, 32767));
        phases.Add(new("Center hold", timing.CenterHold, 0));
        return phases.AsReadOnly();
    }

    public static ShotVariant VariantFor(ScriptKind script, bool lateMiss = false) => script switch
    {
        ScriptKind.Rhythm => ShotVariant.Rhythm,
        ScriptKind.IntentionalMiss => lateMiss ? ShotVariant.MissLate : ShotVariant.MissEarly,
        ScriptKind.Moving => ShotVariant.Moving,
        ScriptKind.Stepback => ShotVariant.Stepback,
        _ => throw new ArgumentOutOfRangeException(nameof(script))
    };

    private static void AddSweep(List<StickPhase> phases, string label, int duration, short[] points)
    {
        int baseTime = duration / points.Length;
        int remainder = duration % points.Length;
        for (int i = 0; i < points.Length; i++)
            phases.Add(new(label, baseTime + (i < remainder ? 1 : 0), points[i]));
    }

    internal static bool Alternates(ScriptKind kind) => kind == ScriptKind.IntentionalMiss;

    internal static LuaControllerScript ConvertSavedInput(StudioProfile profile, ScriptKind kind, Guid id)
    {
        var source = new StringBuilder("-- Converted controller action. Edit this Lua script to change its behavior.\n");
        void Append(ShotVariant variant)
        {
            int time = 0;
            foreach (var phase in Trajectory.Build(profile, variant))
            {
                source.Append("output.axis_raw(\"RightY\", ").Append(phase.RightY).Append(")\n");
                if (phase.RightX is { } x) source.Append("output.axis_raw(\"RightX\", ").Append(x).Append(")\n");
                else source.Append("output.release(\"RightX\")\n");
                time += phase.DurationMs;
                source.Append("wait_until(").Append(time).Append(")\n");
            }
            if (time > 60000) throw new InvalidDataException("The old action exceeds the Lua runtime's 60-second limit; its original profile was kept.");
        }
        if (Alternates(kind))
        {
            source.Append("if state.get(\"late\") == 0 then\n"); Append(ShotVariant.MissEarly);
            source.Append("state.set(\"late\", 1)\nelse\n"); Append(ShotVariant.MissLate);
            source.Append("state.set(\"late\", 0)\nend\n");
        }
        else Append(Trajectory.VariantFor(kind));
        var name = kind switch { ScriptKind.Rhythm => "Timed input", ScriptKind.Moving => "Moving input", ScriptKind.Stepback => "Stepback", _ => "Alternating input" };
        return new(id, name, source.ToString());
    }
}
