using System.Text.Json;
using EliteScriptStudio.Core;

internal static class PluginBoundaryVerification
{
    internal static void Run()
    {
        IVisionGamePlugin plugin = new MinimalPlugin();
        var settings = VisionSettings.Default;
        if (plugin.CreateFeedbackSession(settings) is not null || plugin.ReplayPractice is not null
            || plugin.UseSavedFeedback(settings) || ((IGameControllerPlugin)plugin).ResolveLegacyControllerAction("unknown") is not null)
            throw new Exception("A plugin without a policy inherited game behavior from Studio.");

        var receipt = new VisionActionReceipt(1, 1, 1, 10, 20, 30, 34, .5, "action", "run")
        {
            EligibleForFeedback = true, StreamTelemetry = new("stable", "", true, 1, null, 2)
        };
        var context = new FeedbackContext(receipt, new object(), 40, 1, null, settings, 0, true, true, null, null);
        if (!context.CanAdjust(4)) throw new Exception("A current result should allow a bounded correction.");
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, -1001, 1001 })
            if (context.CanAdjust(value)) throw new Exception("An invalid timing adjustment was accepted.");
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

    private sealed class MinimalPlugin : IVisionGamePlugin, IGameControllerPlugin
    {
        public string Id => "example";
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
