using System.Diagnostics;
using AccessRelayStudio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.Output;
using AccessRelayStudio.Vision;

internal static class RuntimeSignalContextChecks
{
    internal static void Run()
    {
        using var input = new FakeControllerInput();
        using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
        runtime.Attach(new FakeControllerOutput());
        Wait(() => runtime.ReadVisionSignalContext().InputTimestamp > 0, "Runtime did not publish a polled input context.");
        runtime.ConfigureVision(VisionSettings.Default, new() { Kind = VisionActionKind.RightStickStroke, HoldQualificationMs = 70 });
        runtime.BeginVisionSession();
        Wait(() => runtime.ReadVisionSignalContext().HoldStartedTimestamp == 0, "Neutral input retained a hold transition.");
        var down = new ControllerState { RightY = short.MinValue };
        input.SetState(down);
        Wait(() => runtime.ReadVisionSignalContext().HoldStartedTimestamp > 0, "The host did not expose the physical transition before arming.");
        var first = runtime.ReadVisionSignalContext();
        Wait(() => runtime.ReadVisionSignalContext().InputTimestamp >= first.InputTimestamp + Stopwatch.Frequency / 8,
            "The poll timestamp did not advance during a steady hold.");
        var steady = runtime.ReadVisionSignalContext();
        Check(steady.Physical == down && steady.HoldStartedTimestamp == first.HoldStartedTimestamp
            && steady.HoldStartedTimestamp <= steady.InputTimestamp, "Polling moved the physical press time or mixed its input state.");
        Check(steady.StrokeAnchorTimestamp == 0, "An observation-only hold invented a committed stroke.");
        input.SetState(default);
        Wait(() => runtime.ReadVisionSignalContext().HoldStartedTimestamp == 0, "Neutral did not clear the physical hold timestamp.");
        input.SetState(down);
        Wait(() => runtime.ReadVisionSignalContext().HoldStartedTimestamp > first.HoldStartedTimestamp,
            "A new physical press reused the previous transition timestamp.");

        input.SetState(default);
        Wait(() => runtime.ReadVisionSignalContext().HoldStartedTimestamp == 0, "Control did not release.");
        runtime.ConfigureVision(VisionSettings.Default, new() { Kind = VisionActionKind.RightStickStroke,
            TriggerControl = ControlId.X });
        runtime.BeginVisionSession();
        Check(runtime.SetVisionArmed(true), "Could not arm a face-button shot.");
        var gathered = new ControllerState { Buttons = (ushort)ControlId.X, LeftX = -23000, LeftY = 10000 };
        input.SetState(gathered);
        Wait(() => runtime.Latest is { Output.RightY: short.MinValue } && runtime.VisionStatus.ShotToken > 0,
            "X did not generate stick-down.");
        var atPress = runtime.ReadVisionSignalContext().TriggerSample;
        Check(atPress is { LeftX: -23000, LeftY: 10000 } && runtime.Latest is { Output.Buttons: 0, Output.LeftX: < 0, Output.LeftY: > 0 },
            "The shot button leaked to the game or steering was lost.");
        input.SetState(gathered with { LeftX = 0, LeftY = 0 });
        Wait(() => runtime.ReadVisionSignalContext().Physical?.LeftX == 0, "Steering did not update.");
        Check(runtime.ReadVisionSignalContext().TriggerSample == atPress, "Later steering overwrote the gather.");
        input.SetState(default);
        Wait(() => runtime.LastVisionAttempt?.Outcome == VisionActionOutcome.Cancelled, "Releasing X did not cancel.");
        Check(runtime.LastVisionAttempt!.TriggerSample == atPress, "The receipt lost the movement at the press.");

        ShotStopsScript();
        Console.WriteLine("SUCCESS Runtime signal context: coherent polling snapshots, and neutral/repress transitions.");
    }
    private static void ShotStopsScript()
    {
        var script = new LuaControllerScript(Guid.NewGuid(), "Move", "output.axis('RightX', 80) output.axis('LeftX', -90) wait(20000)");
        var profile = StudioProfile.CreateDefault().WithLuaScript(script)
            .WithBinding(ControlId.RightBumper, new(ScriptKind.Lua, Consume: true, LuaScriptId: script.Id)) with { ScriptsEnabled = true };
        using var input = new FakeControllerInput();
        using var runtime = new StudioRuntime(input, profile, new(0, 0));
        runtime.Attach(new FakeControllerOutput());
        Wait(() => runtime.ReadVisionSignalContext().InputTimestamp > 0, "Runtime did not poll before the script.");
        runtime.ConfigureVision(VisionSettings.Default, new() { Kind = VisionActionKind.RightStickStroke,
            TriggerPaddle = PaddleButtons.LargeRight, ContinueAfterTriggerRelease = true });
        runtime.BeginVisionSession();
        Wait(() => runtime.SetVisionArmed(true), "Could not arm beside a script.");
        input.SetState(new() { Buttons = (ushort)ControlId.RightBumper });
        Wait(() => runtime.Latest is { Macro.IsActive: true, Output: { RightX: > 0, LeftX: < 0 } }, "The script did not run while assistance waited.");
        input.SetState(default);
        input.TapPaddle(PaddleButtons.LargeRight);
        Wait(() => runtime.VisionStatus.ShotToken > 0 && runtime.Latest is { Macro.IsActive: false, Output: { RightY: short.MinValue, RightX: 0, LeftX: 0 } },
            "A tap of the shot control did not stop the script and start the shot.");
        Check(runtime.ReadVisionSignalContext().TriggerSample?.MovementHistory?.Any(sample => sample.ComposedLeftX < 0) == true,
            "The movement before the shot was lost.");
    }
    private static void Wait(Func<bool> condition, string message)
    {
        long began = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(began).TotalSeconds > 5) throw new InvalidOperationException(message);
            Thread.Sleep(2);
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
