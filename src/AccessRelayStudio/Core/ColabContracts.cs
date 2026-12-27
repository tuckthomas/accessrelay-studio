using System.Collections.Immutable;

namespace AccessRelayStudio.Core;

public enum ColabWorkload
{
    Unknown, TextGeneration, ClipTranscription, StandardSpeech, VisionTraining, VisionExperiment,
    VoiceCloning, ReferenceSpeech, VoiceTraining, LiveConversion, VoiceCommands, GameplayInference, XboxAudio
}

public enum ColabSessionState { Disconnected, Ready, Starting, Running, Stopping, Stopped, CleanupUnconfirmed }
public enum ColabCleanup { None, Pending, Confirmed, Unconfirmed }
public enum ColabJobState { Rejected, Running, Completed, Cancelled, Failed }
public enum ColabFallback { Stop, OfferLocal }
public enum ColabLocalTarget { None, LocalGguf, ClipTranscriber, SpeechSynthesizer, LocalWorkflow }
public enum ColabArtifactKind { Unknown, Conversation, AudioClip, TypedText, ReviewedDataset, Response, Transcript, Speech, ModelBundle, Metrics }
public enum ColabFailure
{
    None, Unavailable, LocalOnly, NotEnabled, InvalidRequest, NotApproved, WrongSession,
    UsageUnknown, InsufficientUnits, Busy, Duplicate, Cancelled, UnknownJob, CleanupRequired,
    SignInRequired, AcceleratorUnavailable, TimedOut, TransferFailed, ExecutionFailed
}

// IDs reference host-staged artifacts. They never resolve to plugin-supplied paths or commands.
public sealed record ColabArtifact(Guid Id, ColabArtifactKind Kind, long Bytes, string Sha256);
public sealed record ColabLimits(decimal MaxComputeUnits, TimeSpan MaxDuration);

/// <summary>RecipeId selects a reviewed model or training recipe from a host-owned catalog.</summary>
public sealed record ColabJob(
    int SchemaVersion, Guid JobId, Guid SessionId, ColabWorkload Workload, string RecipeId,
    ImmutableArray<ColabArtifact> Inputs, ColabLimits Limits, ImmutableArray<ColabArtifactKind> Outputs,
    ColabFallback Fallback = ColabFallback.Stop)
{
    public const int CurrentVersion = 1;
}

public sealed record ColabAccountUsage(decimal Balance, decimal UnitsPerHour, int ActiveAssignments, DateTimeOffset ObservedAt);

// SessionId is an opaque local generation ID, never a remote identifier or credential.
public sealed record ColabStatus(ColabSessionState State, Guid? SessionId, Guid? ActiveJobId,
    ColabAccountUsage? AccountUsage, ColabCleanup Cleanup, ColabFailure Failure = ColabFailure.None);

public sealed record ColabJobUpdate(Guid JobId, ColabJobState State, ColabFailure Failure,
    int Percent, decimal? EstimatedJobUnits, ImmutableArray<ColabArtifact> Results,
    ColabLocalTarget LocalOffer = ColabLocalTarget.None)
{
    internal static ColabJobUpdate Reject(Guid id, ColabFailure failure, ColabLocalTarget offer = ColabLocalTarget.None) =>
        new(id, ColabJobState.Rejected, failure, 0, null, [], offer);
}

/// <summary>Workspace surface. Observation reads a snapshot. Local offers always require a new user action.</summary>
public interface IColabJobs
{
    Task<ColabStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<ColabJobUpdate> SubmitAsync(ColabJob job, CancellationToken cancellationToken = default);
    Task<ColabJobUpdate> ObserveAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default);
    Task<ColabJobUpdate> CancelAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default);
}

// The host alone can allocate or release a runtime. Stage 3 supplies the transport.
internal enum ColabAccelerator { Unspecified, T4, L4, A100, H100, G4 }
internal sealed record ColabStartRequest(ColabAccelerator Accelerator, ColabLimits Limits, decimal ReserveUnits);
internal interface IStudioColabService : IColabJobs
{
    Task<ColabStatus> StartAsync(ColabStartRequest request, CancellationToken cancellationToken = default);
    Task<ColabStatus> StopAsync(Guid sessionId, CancellationToken cancellationToken = default);
}

internal sealed class DisabledColabJobs : IColabJobs
{
    internal static readonly DisabledColabJobs Instance = new();
    private DisabledColabJobs() { }

    public Task<ColabStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Reply(new ColabStatus(ColabSessionState.Disconnected, null, null, null, ColabCleanup.None,
            ColabFailure.Unavailable), cancellationToken);

    public Task<ColabJobUpdate> SubmitAsync(ColabJob job, CancellationToken cancellationToken = default)
    {
        var failure = ColabPolicy.ValidateEnvelope(job);
        return Reply(ColabPolicy.Reject(job, failure == ColabFailure.None ? ColabFailure.Unavailable : failure),
            cancellationToken);
    }

    public Task<ColabJobUpdate> ObserveAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default) =>
        Reply(ColabJobUpdate.Reject(jobId, ColabFailure.UnknownJob), cancellationToken);

    public Task<ColabJobUpdate> CancelAsync(Guid sessionId, Guid jobId, CancellationToken cancellationToken = default) =>
        ObserveAsync(sessionId, jobId, cancellationToken);

    private static Task<T> Reply<T>(T result, CancellationToken token) =>
        token.IsCancellationRequested ? Task.FromCanceled<T>(token) : Task.FromResult(result);
}
