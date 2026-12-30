using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>Live status reported by an installed Marketplace AI provider add-on.</summary>
public sealed record AiProviderPluginStatus(
    string Model,
    int ContextLength,
    bool Available,
    string StatusMessage);

/// <summary>Installed, trusted non-game add-on that registers an AI provider inside Development and Settings.</summary>
public interface IAiProviderPlugin : IDisposable
{
    string Id { get; }
    string Name { get; }
    string DefaultModel { get; }
    int DefaultContextLength { get; }

    Task<AiProviderPluginStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<LlmStreamChunk> StreamChatAsync(LlmChatRequest request, CancellationToken cancellationToken = default);
    Task<LlmConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default);
    Task<object?> InvokeAsync(string action, JsonElement args, CancellationToken cancellationToken = default);
}

/// <summary>Speech model exposed by an AI provider add-on that supports remote TTS.</summary>
public sealed record AiProviderVoiceModel(
    string Id,
    string Name,
    bool OwnVoice,
    bool SavedVoices,
    bool NeedsWords,
    string Description = "");

/// <summary>Readiness state of an AI provider add-on's remote voice offloading capability.</summary>
public sealed record AiProviderVoiceStatus(bool Ready, string StatusMessage);

/// <summary>Parameters for offloading RVC voice training to an active AI provider.</summary>
public sealed record AiVoiceTrainingRequest(
    string AudioPath,
    string ScriptPath,
    string OutputDirectory,
    int Epochs);

/// <summary>Progress update reported by an active AI provider during remote voice training.</summary>
public readonly record struct AiVoiceTrainingProgress(string Stage, int Percent);

/// <summary>Parameters for synthesizing speech WAV audio through an active AI provider.</summary>
public sealed record AiSpeechSynthesisRequest(
    string ModelId,
    string Text,
    string? ReferenceWavPath,
    string ReferenceTranscript);

/// <summary>Optional capability implemented by AI provider add-ons that support voice training and/or TTS offloading.</summary>
public interface IAiProviderVoiceOffload
{
    bool SupportsVoiceTraining { get; }
    bool SupportsSpeechSynthesis { get; }
    IReadOnlyList<AiProviderVoiceModel> ListSpeechModels();
    AiProviderVoiceStatus GetVoiceOffloadStatus();
    Task TrainVoiceAsync(AiVoiceTrainingRequest request, Action<AiVoiceTrainingProgress> progress, CancellationToken cancellationToken = default);
    Task<byte[]> SynthesizeSpeechWavAsync(AiSpeechSynthesisRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Optional provider-agnostic ML compute and training orchestration capability exposed through Studio's MCP bridge.</summary>
public interface IAiProviderTrainingOrchestrator
{
    Task<object> GetComputeStatusAsync(bool refreshBalance, CancellationToken cancellationToken = default);
    IReadOnlyList<object> ListTrainingRecipes();
    Task<object> StartComputeSessionAsync(CancellationToken cancellationToken = default);
    Task<object> StopComputeSessionAsync(CancellationToken cancellationToken = default);
    Task<object> PreviewTrainingJobAsync(JsonElement args, CancellationToken cancellationToken = default);
    Task<object> SubmitTrainingJobAsync(JsonElement args, CancellationToken cancellationToken = default);
    Task<object> ObserveTrainingJobAsync(JsonElement args, CancellationToken cancellationToken = default);
    Task<object> CancelTrainingJobAsync(JsonElement args, CancellationToken cancellationToken = default);
    Task<object> EvaluateTrainingCandidateAsync(JsonElement args, CancellationToken cancellationToken = default);
}

/// <summary>Entry point for a contract-35+ Marketplace AI provider add-on.</summary>
public interface IAiProviderPluginFactory
{
    IAiProviderPlugin Create(GamePluginContext context);
}
