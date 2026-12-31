using AccessRelayStudio.Core;
using AccessRelayStudio.Application;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

// Both sides receive the same synthetic QPC events. Neither can open a physical device or a channel.
internal static class RustControlChecks
{
    internal static void Run()
    {
        foreach (var curve in Enum.GetValues<VisionStrokeCurve>())
        {
            Compare(new VisionControllerAction {
                Kind = VisionActionKind.RightStickStroke, TriggerControl = ControlId.X,
                StrokeDurationMs = 48, EndHoldMs = 4, Curve = curve
            }, 0);
        }
        Compare(new VisionControllerAction(), 0);
        Compare(new VisionControllerAction(), 7);
        CompareScripts();
    }

    private static void CompareScripts()
    {
        foreach (string source in new[]
        {
            "output.button('X', true) wait(8) output.release('X') wait_until(16)",
            "state.set('n',state.get('n')+1) output.axis_raw('RightX',state.get('n')) wait(16)",
            "output.replay(16,'LeftY,RightTrigger',[[0,-32768,0\n8,32767,255]])",
            "output.axis('LeftX', input.axis('RightY')) shot.review_last() wait(8) output.clear() wait(4)"
        })
        {
            SimulationEvent[] events =
            [
                new(0, default), new(8, new ControllerState { RightY = 8500, Buttons = (ushort)ControlId.A }),
                new(12, default), new(24, new ControllerState { Buttons = (ushort)ControlId.A }),
                new(28, default), new(32, default, Connected: false), new(36, default),
                new(40, new ControllerState { Buttons = (ushort)ControlId.A }), new(44, default)
            ];
            var expected = LuaSimulation.Run(new(source, DurationMs: 80, Events: events));
            if (!expected.Valid) throw new InvalidDataException(expected.Error);
            var script = new LuaControllerScript(Guid.NewGuid(), "Parity", source);
            var profile = StudioProfile.CreateDefault().WithLuaScript(script)
                .WithBinding(ControlId.A, new(ScriptKind.Lua, LuaScriptId: script.Id)) with { ScriptsEnabled = true };
            List<ScriptTick> samples = [];
            for (int ms = 0; ms <= 80; ms += 4)
            {
                var e = events.Last(row => row.TimeMs <= ms);
                samples.Add(new ScriptTick { Ms = ms, Manual = new(e.Input),
                    Input = new() { Connected = e.Connected ? (byte)1 : (byte)0, Held = (byte)e.Paddles, Pad = new(e.Input) } });
            }
            var results = Rehearse(profile, new(), samples.ToArray());
            for (int i = 0; i < samples.Count; ++i)
            {
                var before = expected.Trace.Last(row => row.TimeMs <= samples[i].Ms);
                if (results[i].Failed != 0 || before.Output != results[i].Pad.Value)
                    throw new InvalidDataException($"Lua sample {i} diverged during rehearsal.");
            }
        }
    }

    private static void Compare(VisionControllerAction action, int late)
    {
        const long hz = 10_000_000, ms = hz / 1000;
        var reference = new ControllerOutputArbiter(hz);
        var settings = VisionSettings.Default;
        reference.Configure(settings, action);
        reference.BeginSession();
        reference.Sample(default, default, true, true, false, ms);
        if (!reference.SetArmed(true)) throw new InvalidOperationException(reference.Status.Message);
        var config = ReplayConfig.From(reference.Status.SessionGeneration, hz, settings, action);
        List<ReplayInput> events = [new() { Now = ms, Action = 5 }];
        List<(int Index, ControllerState State, long Deadline, long Token)> expected = [];
        void Step(ReplayInput e)
        {
            events.Add(e);
            expected.Add((events.Count - 1, reference.Output, reference.ScheduledRelease?.Timestamp ?? 0,
                reference.Status.ShotToken));
        }
        void Poll(long at, ControllerState physical)
        {
            var composed = action.WithoutAssignedTrigger(physical);
            reference.Sample(physical, composed, true, true, false, at, at);
            Step(new() { Now = at, Flags = 1, Sample = new() { At = at, Connected = 1, Pad = new(physical) },
                Composed = new(composed) });
        }
        var down = new ControllerState { Buttons = (ushort)ControlId.X };
        Poll(2 * ms, default);
        Poll(10 * ms, down);
        var p = new VisionPrediction(reference.Status.SessionGeneration, reference.Status.ShotToken, 1,
            11 * ms, 12 * ms, 55, 1, 0, true);
        if (!reference.Submit(p, 12 * ms)) throw new InvalidOperationException(reference.Status.Message);
        Step(new() { Now = 12 * ms, Action = 1, Prediction = Prediction.From(p) });
        long nextPoll = 14 * ms;
        for (int i = 0; i < 300 && nextPoll < 160 * ms; i++)
        {
            if (reference.ScheduledRelease is { } release && release.Timestamp <= nextPoll)
            {
                long wake = release.Timestamp + late * ms;
                reference.TryAdvanceDeadline(wake);
                Step(new() { Now = wake, Action = 2 });
                reference.RecordOutputSubmitted(reference.Output, wake);
                events.Add(new() { Now = wake, Action = 3, Flags = 4, Composed = new(reference.Output) });
                nextPoll = Math.Max(nextPoll, wake);
            }
            else { Poll(nextPoll, nextPoll < 130 * ms ? down : default); nextPoll += 4 * ms; }
        }
        var results = Replay(config, events.ToArray());
        foreach (var item in expected)
        {
            var actual = results[item.Index];
            if (actual.Pad.Value != item.State || actual.Deadline != item.Deadline || actual.Token != (ulong)item.Token)
                throw new InvalidDataException($"Controller divergence at event {item.Index}, {action.Kind}/{action.Curve}, late {late} ms. " +
                    $"Managed {item.State} due {item.Deadline}, Rust {actual.Pad.Value} due {actual.Deadline}.");
        }
        if (results[^1].Missed != (ulong)reference.Status.MissedDeadlines)
            throw new InvalidDataException("Missed-deadline counts differ.");
    }
}
