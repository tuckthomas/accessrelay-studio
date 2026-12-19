using System.Security.Cryptography;
using System.Text;

namespace EliteScriptStudio.Core;

public static class ReplayIdentity
{
    public const string AdoptedPackId = "live-lua";

    public static string SourceSha256(LuaControllerScript script) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(script.Source)));

    public static string ConfigurationKey(Guid profileId, ControlId control, LuaControllerScript script) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{profileId:N}:{control}:{script.Id:N}:{SourceSha256(script)}")));

    public static void ValidateAdjustment(LuaControllerScript original, LuaControllerScript updated)
    {
        original.Validate();
        updated.Validate();
        var prior = original.Training;
        var baseline = prior?.Baseline ?? RecordedLua.ReadCanonicalReplay(original);
        if (updated.Id != original.Id || updated.Name != original.Name
            || updated.Tuning.Count != original.Tuning.Count
            || original.Tuning.Any(pair => !updated.Tuning.TryGetValue(pair.Key, out var value) || value != pair.Value)
            || updated.Training is not { } training
            || (training.Baseline with { Frames = baseline.Frames }) != baseline
            || !training.Baseline.Frames.AsSpan().SequenceEqual(baseline.Frames.AsSpan()))
            throw new InvalidDataException("A calibration adjustment cannot replace the script or its original recording.");

        // A policy may edit durations and the latest feedback. It cannot adopt custom Lua,
        // change the recorded control, or widen a selected-input replay to every channel.
        if (prior is null ? training.PackId != AdoptedPackId
            : !prior.MatchesGeneratedSource(original.Source) || prior.PackId != training.PackId
                || prior.ShotId != training.ShotId || prior.ShotInput != training.ShotInput
                || prior.BaselineTimingFeedback != training.BaselineTimingFeedback
                || prior.BaselineTempoFeedback != training.BaselineTempoFeedback)
            throw new InvalidDataException("A calibration adjustment cannot change the recorded input or its identity.");
        bool full = prior is null || RecordedLua.Convert(prior.RetimedRecording()).Source == original.Source;
        var expected = full ? training.RetimedRecording() : training.PlaybackRecording();
        if (RecordedLua.Convert(expected).Source != updated.Source)
            throw new InvalidDataException("A calibration adjustment must preserve the original replay window.");
    }
}
