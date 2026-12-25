using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>Event streamed from a workspace sidebar-page plugin to its UI.</summary>
public sealed record WorkspacePluginEvent(string Type, object? Payload = null);

/// <summary>Summary of an installed plugin exposed to workspace plugins.</summary>
public sealed record StudioInstalledPluginInfo(
    string Id,
    string Name,
    string Version,
    string PackageDirectory,
    string? GameId,
    string? TrainingEntry,
    string? AuditEntry,
    string? ExperimentsEntry);

/// <summary>Host directory and installed-plugin context exposed to workspace plugins.</summary>
public sealed record StudioWorkspaceInfo(
    string AppDirectory,
    string DataRoot,
    string GamePackDirectory,
    IReadOnlyList<StudioInstalledPluginInfo> InstalledPlugins);

/// <summary>Installed, trusted non-game plugin that contributes a sidebar workspace page.</summary>
public interface IWorkspacePlugin : IDisposable
{
    string Id { get; }
    Task<object?> InvokeAsync(string action, JsonElement args, CancellationToken cancellationToken);
}

/// <summary>Entry point for a contract-24+ sidebar-page workspace plugin.</summary>
public interface IWorkspacePluginFactory
{
    IWorkspacePlugin Create(GamePluginContext context);
}
