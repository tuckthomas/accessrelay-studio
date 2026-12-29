using System.Text.Json;
using AccessRelayStudio.Core;

internal static class PluginBoundaryVerification
{
    internal static void Run()
    {
        IVisionGamePlugin plugin = new MinimalPlugin();
        var settings = VisionSettings.Default;
        if (plugin.CreateFeedbackSession(settings) is not null || plugin.ReplayPractice is not null
            || plugin.UseSavedFeedback(settings) || ((IGameControllerPlugin)plugin).ResolveLegacyControllerAction("unknown") is not null)
            throw new Exception("An add-on without a policy inherited game behavior from Studio.");

        var receipt = new VisionActionReceipt(1, 1, 1, 10, 20, 30, 34, .5, "action", "run")
        {
            EligibleForFeedback = true, StreamTelemetry = new("stable", "", true, 1, null, 2)
        };
        var context = new FeedbackContext(receipt, new object(), 40, 1, null, settings, 0, true, true, null, null);
        foreach (var value in new[] { 4, -120.125, 120.125, -1020.125, 1020.125 })
        {
            if (!context.CanAdjust(value)) throw new Exception("A qualified correction was blocked by its size.");
            var stored = settings.WithFeedbackCorrection("action", value);
            var restored = JsonSerializer.Deserialize<VisionSettings>(JsonSerializer.Serialize(stored))!;
            restored.Validate();
            var active = restored.WithActiveFeedback(restored.FeedbackCorrection("action", true));
            active.Validate();
            if (active.CorrectionMs != value || restored.CorrectionMs != settings.CorrectionMs)
                throw new Exception("Reopening the profile clipped the correction or overwrote manual timing.");
        }
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, double.MinValue })
            if (context.CanAdjust(value)) throw new Exception("An invalid timing adjustment was accepted.");
        var unkeyed = context with { Receipt = receipt with { ConfigurationKey = "" } };
        if (unkeyed.CanAdjust(1020) || !unkeyed.CanAdjust(120))
            throw new Exception("Legacy actions that write manual settings lost their input validation.");
        foreach (var invalid in new[]
        {
            context with { Current = false }, context with { AssignedTrigger = false },
            context with { Result = null }, context with { Disposition = "unavailable" },
            context with { CaptureTicks = 25 }, context with { CurrentCorrectionMs = 6 },
            context with { Receipt = receipt with { EligibleForFeedback = false } },
            context with { Receipt = receipt with { Outcome = VisionActionOutcome.Cancelled } },
            context with { Receipt = receipt with { RunId = "" } },
            context with { Receipt = receipt with { ShotToken = 0 } },
            context with { Receipt = receipt with { StreamTelemetry = null } },
            context with { Receipt = receipt with { TempoCorrectionMs = 2 } }
        })
            if (invalid.CanAdjust(4)) throw new Exception("An unqualified result could change the next action.");

        var saved = settings.WithFeedbackCorrection("action", 5);
        if (saved.FeedbackCorrection("action", true) != 5 || saved.FeedbackCorrection("other", true) != 0
            || saved.FeedbackCorrection("action", false) != 0 || settings.FeedbackCorrection("action", true) != 0)
            throw new Exception("An adjustment escaped the selected policy or mutated the source settings.");
    }

    internal static void PlayerTitles()
    {
        var primary = new MinimalPlugin("primary");
        var pilot = new Pilot();
        var guard = new Movement("guard");
        var other = new Movement("other");
        var alternate = new Movement("alternate");
        var unassigned = new Movement("unassigned");
        PlayerPlugin[] entries = [new(other, 22, [22]), new(alternate, 22, []), new(primary, 11, [11, 111]),
            new(guard, 11, []), new(pilot, 11, []), new(unassigned, null, [])];
        foreach (var order in new[] { entries, entries.Reverse().ToArray() })
        {
            var catalog = new PlayerPluginCatalog(order);
            if (catalog.MatchXboxTitle(11) != primary || catalog.MatchXboxTitle(22) != other)
                throw new Exception("Sharing a title changed which workspace opens.");
            var first = catalog.Resolve(true, 11, primary, null, null);
            if (first != new PlayerPlugins(primary, pilot, guard) || catalog.Resolve(true, 111, primary, null, null) != first)
                throw new Exception("Missing companion controls for the focused title.");
            var menu = first.AddCompanions(primary.DescribePlayerMenu(VisionSettings.Default), VisionSettings.Default, null, null);
            if (menu?.Movement?.MovementId != guard.Id || menu.Companion?.AutopilotId != pilot.Id ||
                menu.Movement.AssistanceTarget != true)
                throw new Exception("The player composed the wrong add-on launchers.");

            var switched = catalog.Resolve(true, 22, primary, pilot.Id, guard.Id);
            var current = switched.AddCompanions(null, VisionSettings.Default, pilot.Id, guard.Id);
            if (switched != new PlayerPlugins(null, null, other) || current?.MovementId != other.Id ||
                current.Assistance?.Id == menu.Movement.Assistance?.Id || current.AssistanceTarget != true)
                throw new Exception("Controls from the previous title followed the switch.");
            if (catalog.Resolve(true, 22, alternate, null, null).Movement != alternate ||
                catalog.Resolve(true, 22, other, null, alternate.Id).Movement != alternate ||
                catalog.Resolve(true, 11, other, null, other.Id).Movement != guard)
                throw new Exception("Movement selection ignored the title or the active provider.");
            if (catalog.Resolve(true, 0, other, pilot.Id, other.Id) != default ||
                catalog.Resolve(true, 33, primary, pilot.Id, guard.Id) != default ||
                catalog.Resolve(false, 0, null, null, other.Id) != default ||
                catalog.Resolve(false, 0, primary, null, other.Id) != first ||
                catalog.Resolve(false, 0, unassigned, null, null) != new PlayerPlugins(null, null, unassigned))
                throw new Exception("A launcher leaked into an unrelated or unfocused source.");
        }
    }

    private sealed class Movement(string id) : MinimalPlugin(id), IVisionMovementPlugin
    {
        public VisionCaptureModelSet MovementModels => throw new NotSupportedException();
        public IVisionMovementTracker CreateMovementTracker(JsonElement settings) => throw new NotSupportedException();
    }

    private sealed class Pilot() : MinimalPlugin("pilot"), IVisionAutopilotPlugin
    {
        public VisionCaptureModelSet AutopilotModels => throw new NotSupportedException();
        public IVisionAutopilotSession CreateAutopilotSession(JsonElement settings) => throw new NotSupportedException();
        public JsonElement ExportAutopilotState() => default;
        public JsonElement UpdateAutopilotSettings(JsonElement settings) => default;
        public JsonElement ResetAutopilotProgress(JsonElement request) => default;
    }

    private class MinimalPlugin(string id = "example") : IVisionGamePlugin, IGameControllerPlugin
    {
        public string Id => id;
        public VisionPlayerMenu DescribePlayerMenu(VisionSettings settings, bool outputArmed = false) => new(Id, "", []);
        public string Name => "Example";
        public string OutputContract => "temporal-release-v1";
        public IReadOnlyList<string> CameraViews => [];
        public IReadOnlyList<IVisionCaptureProfile> Profiles => [];
        public IVisionCaptureProfile? SelectedProfile => null;
        public void SelectProfile(Guid id) => throw new NotSupportedException();
        public void DeleteProfile(Guid id) => throw new NotSupportedException();
        public IVisionCaptureProfile SaveProfile(JsonElement profile, string fingerprint) => throw new NotSupportedException();
        public IVisionCaptureProfile DuplicateProfile(Guid id, string name) => throw new NotSupportedException();
        public (StudioProfile Profile, object Result) ApplyControllerAction(StudioProfile profile, string action, JsonElement args)
            => throw new NotSupportedException();
    }
}
