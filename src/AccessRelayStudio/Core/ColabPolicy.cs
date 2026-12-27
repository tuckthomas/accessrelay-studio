using System.Collections.Immutable;

namespace AccessRelayStudio.Core;

// The host supplies the intersection of enabled workloads and reviewed, currently available recipes.
// Approval of the exact staged manifest is separate from workload preference.
internal sealed record ColabPolicy(ImmutableDictionary<ColabWorkload, ImmutableHashSet<string>> EnabledRecipes)
{
    internal static readonly ColabPolicy LocalOnly = new(ImmutableDictionary<ColabWorkload, ImmutableHashSet<string>>.Empty);

    // No ambient AI provider lookup. Even a configured cloud default is outside this set.
    internal static ColabJobUpdate Reject(ColabJob job, ColabFailure reason)
    {
        var offer = job.Fallback == ColabFallback.OfferLocal && reason is
            ColabFailure.Unavailable or ColabFailure.NotEnabled or ColabFailure.UsageUnknown or
            ColabFailure.SignInRequired or ColabFailure.AcceleratorUnavailable or ColabFailure.InsufficientUnits
            ? job.Workload switch
            {
                ColabWorkload.TextGeneration => ColabLocalTarget.LocalGguf,
                ColabWorkload.ClipTranscription => ColabLocalTarget.ClipTranscriber,
                ColabWorkload.StandardSpeech => ColabLocalTarget.SpeechSynthesizer,
                ColabWorkload.VisionTraining or ColabWorkload.VisionExperiment => ColabLocalTarget.LocalWorkflow,
                _ => ColabLocalTarget.None
            } : ColabLocalTarget.None;
        return ColabJobUpdate.Reject(job.JobId, reason, offer);
    }

    internal ColabFailure Validate(ColabJob job, bool manifestApproved)
    {
        var failure = ValidateEnvelope(job);
        if (failure != ColabFailure.None) return failure;
        if (!EnabledRecipes.TryGetValue(job.Workload, out var recipes)) return ColabFailure.NotEnabled;
        return manifestApproved && recipes.Contains(job.RecipeId) ? ColabFailure.None : ColabFailure.NotApproved;
    }

    // Validate shape before routing, including when the only possible route is a local offer.
    internal static ColabFailure ValidateEnvelope(ColabJob job)
    {
        if (job.SchemaVersion != ColabJob.CurrentVersion || job.JobId == Guid.Empty || job.SessionId == Guid.Empty
            || !Enum.IsDefined(job.Fallback) || !GamePackManifest.Identifier(job.RecipeId, 80)
            || job.Limits is not { MaxComputeUnits: > 0 } || job.Limits.MaxDuration <= TimeSpan.Zero)
            return ColabFailure.InvalidRequest;

        var input = job.Workload switch
        {
            ColabWorkload.TextGeneration => ColabArtifactKind.Conversation,
            ColabWorkload.ClipTranscription => ColabArtifactKind.AudioClip,
            ColabWorkload.StandardSpeech => ColabArtifactKind.TypedText,
            ColabWorkload.VisionTraining or ColabWorkload.VisionExperiment => ColabArtifactKind.ReviewedDataset,
            _ => ColabArtifactKind.Unknown
        };
        if (input == ColabArtifactKind.Unknown) return ColabFailure.LocalOnly;
        if (job.Inputs.IsDefaultOrEmpty || job.Outputs.IsDefaultOrEmpty
            || (input != ColabArtifactKind.ReviewedDataset && job.Inputs.Length != 1)
            || !ValidArtifacts(job.Inputs) || job.Inputs.Any(a => a.Kind != input))
            return ColabFailure.InvalidRequest;

        bool supported = job.Workload switch
        {
            ColabWorkload.TextGeneration => job.Outputs is [ColabArtifactKind.Response],
            ColabWorkload.ClipTranscription => job.Outputs is [ColabArtifactKind.Transcript],
            ColabWorkload.StandardSpeech => job.Outputs is [ColabArtifactKind.Speech],
            ColabWorkload.VisionTraining => job.Outputs is [ColabArtifactKind.ModelBundle, ColabArtifactKind.Metrics],
            ColabWorkload.VisionExperiment => job.Outputs is [ColabArtifactKind.Metrics]
                or [ColabArtifactKind.ModelBundle, ColabArtifactKind.Metrics],
            _ => false
        };
        return supported ? ColabFailure.None : ColabFailure.InvalidRequest;
    }

    internal static bool ValidArtifacts(ImmutableArray<ColabArtifact> artifacts) =>
        !artifacts.IsDefaultOrEmpty && artifacts.All(a => a is not null && a.Id != Guid.Empty &&
            a.Bytes > 0 && GamePackManifest.Hash(a.Sha256)) && artifacts.DistinctBy(a => a.Id).Count() == artifacts.Length;
}
