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

/// <summary>Entry point for a contract-35+ Marketplace AI provider add-on.</summary>
public interface IAiProviderPluginFactory
{
    IAiProviderPlugin Create(GamePluginContext context);
}
