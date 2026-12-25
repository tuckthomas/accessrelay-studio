using System.Runtime.CompilerServices;
using System.Text.Json;

namespace AccessRelayStudio.Core;

public sealed record LlmToolCall(string Id, string Name, string ArgumentsJson);

public sealed record LlmToolDefinition(string Name, string Description, JsonElement Parameters);

public sealed record LlmMessage(
    string Role,
    string Content,
    string? Name = null,
    string? ToolCallId = null,
    IReadOnlyList<LlmToolCall>? ToolCalls = null);

public sealed record LlmChatRequest(
    IReadOnlyList<LlmMessage> Messages,
    IReadOnlyList<LlmToolDefinition>? Tools = null,
    string? ProviderId = null,
    string? ModelOverride = null,
    double? Temperature = null,
    int? MaxTokens = null);

public sealed record LlmUsage(int PromptTokens, int CompletionTokens, int TotalTokens);

public sealed record LlmStreamChunk(
    string Kind,
    string? Text = null,
    LlmToolCall? ToolCall = null,
    LlmUsage? Usage = null,
    string? FinishReason = null);

public sealed record LlmLocalModelInfo(
    string Id,
    string Name,
    long Bytes,
    string FitLevel,
    string FitReason,
    bool Active);

public sealed record LlmProviderStatus(
    string Id,
    string Name,
    AiProviderKind Kind,
    string BaseUrl,
    string Model,
    string LocalModelId,
    int ContextLength,
    int GpuLayers,
    int IdleUnloadMinutes,
    bool HasApiKey,
    string ApiKeyHint,
    bool IsActive,
    bool Available,
    string? StatusMessage = null);

public sealed record LlmServiceState(
    string ActiveProviderId,
    IReadOnlyList<LlmProviderStatus> Providers,
    IReadOnlyList<LlmLocalModelInfo> LocalModels,
    bool EngineInstalled,
    string? LoadedLocalModelId,
    string? LoadedLocalModelName,
    string? ServerState,
    string? LastError,
    string? VramWarning = null);

public sealed record LlmConnectionTestResult(
    bool Ok,
    string Message,
    long LatencyMs,
    IReadOnlyList<string>? Models = null);

public interface IStudioLlmService
{
    Task<LlmServiceState> GetStateAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<LlmStreamChunk> StreamChatAsync(LlmChatRequest request, CancellationToken cancellationToken = default);
    Task<LlmConnectionTestResult> TestConnectionAsync(string providerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListModelsAsync(string providerId, CancellationToken cancellationToken = default);
    Task UnloadLocalModelAsync(CancellationToken cancellationToken = default);
}

public sealed class NullStudioLlmService : IStudioLlmService
{
    public static readonly NullStudioLlmService Instance = new();

    private NullStudioLlmService() { }

    public Task<LlmServiceState> GetStateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new LlmServiceState("", [], [], false, null, null, "unavailable", "No AI provider service is configured."));

    public async IAsyncEnumerable<LlmStreamChunk> StreamChatAsync(
        LlmChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("No AI provider service is available in this host.");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    public Task<LlmConnectionTestResult> TestConnectionAsync(string providerId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LlmConnectionTestResult(false, "No AI provider service is configured.", 0));

    public Task<IReadOnlyList<string>> ListModelsAsync(string providerId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task UnloadLocalModelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
