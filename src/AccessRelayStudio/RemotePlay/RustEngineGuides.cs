using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_engine_guides_v1(ulong id, ulong generation, in byte config, nuint length);
}

internal sealed partial class RustEngineSession
{
    private readonly record struct GuideRequest(IVisionGamePlugin? Plugin, uint Mask, string[]? Layers);
    private sealed class GuideScope(InstalledGamePlugins installed, IVisionGamePlugin? pilot)
    {
        internal InstalledGamePlugins Installed { get; } = installed;
        internal IVisionGamePlugin? Pilot { get; } = pilot;
        internal GuideRequest Desired;
        internal bool Attached;
        internal bool Queued;

        internal bool Select(IVisionGuideProvider? provider)
        {
            if (provider is IVisionGamePlugin plugin && (Pilot is null || ReferenceEquals(Pilot, plugin)))
            {
                var controls = provider.GuideControls;
                if (controls.Count is > 0 and <= 8)
                {
                    uint mask = 0;
                    bool same = ReferenceEquals(Desired.Plugin, plugin) && Desired.Layers?.Length == controls.Count;
                    for (int i = 0; i < controls.Count; i++)
                    {
                        var c = controls[i];
                        if (c.Kind != VisionPlayerControlKind.Toggle) return Disable();
                        if (c.BoolValue) mask |= 1u << i;
                        if (same && Desired.Layers![i] != c.Id) same = false;
                    }
                    if (mask == 0) return Disable();
                    if (same && mask == Desired.Mask) return false;
                    Desired = new(plugin, mask, same ? Desired.Layers : controls.Select(c => c.Id).ToArray());
                    return true;
                }
            }
            return Disable();
        }

        internal bool Disable()
        {
            bool changed = Desired.Mask != 0;
            Desired = default;
            return changed;
        }
    }

    private readonly object _guideGate = new();
    private GuideScope? _guideScope;

    // Only the selected package and immutable display switch IDs cross the
    // setup boundary. Keep this optional layer independent of policy setup.
    private void StageGuides(ulong id, EngineVisionPlan plan)
    {
        GuideScope? scope;
        GuideRequest request;
        lock (_guideGate)
        {
            _guideScope = scope = plan.Installed is { } installed
                ? new GuideScope(installed, plan.Movement is { Pilot: not null } p ? p.Plugin : null)
                : null;
            if (scope is null) return;
            SelectGuides(scope, scope.Pilot as IVisionGuideProvider ?? plan.Guides);
            request = scope.Desired;
        }
        ApplyGuides(id, scope, request);
    }

    private static bool SelectGuides(GuideScope scope, IVisionGuideProvider? provider)
    {
        try { return scope.Select(provider); }
        catch (Exception error)
        {
            Trace.TraceWarning("Guide controls unavailable ({0}).", error.GetType().Name);
            return scope.Disable();
        }
    }

    // The title observer can refresh the same selection repeatedly. Hash and
    // load only after a real switch change and never on the UI thread.
    internal void SetGuides(IVisionGuideProvider? provider)
    {
        GuideScope scope;
        lock (_guideGate)
        {
            if (Volatile.Read(ref _id) == 0 || _guideScope is not { } current ||
                !SelectGuides(current, provider) || current.Queued) return;
            scope = current;
            scope.Queued = true;
        }
        _ = Task.Run(async () =>
        {
            await _visionTransaction.WaitAsync().ConfigureAwait(false);
            try
            {
                GuideRequest request;
                ulong id = Volatile.Read(ref _id);
                lock (_guideGate)
                {
                    scope.Queued = false;
                    if (!_visionActive || id == 0 || !ReferenceEquals(scope, _guideScope)) return;
                    request = scope.Desired;
                }
                ApplyGuides(id, scope, request);
            }
            finally { _visionTransaction.Release(); }
        });
    }

    private void ApplyGuides(ulong id, GuideScope scope, GuideRequest request)
    {
        if (request.Mask != 0 && request.Plugin is { } plugin)
        {
            try
            {
                using var image = scope.Installed.OpenPolicy(plugin);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    id = plugin.Id, path = image.Name, layers = request.Layers, mask = request.Mask
                });
                ThrowIfFailed(ar_engine_guides_v1(id, _generation, in bytes[0], (nuint)bytes.Length),
                    nameof(ar_engine_guides_v1));
                scope.Attached = true;
                return;
            }
            catch (Exception error)
            {
                Trace.TraceWarning("Optional display provider unavailable ({0}).", error.GetType().Name);
            }
        }
        if (!scope.Attached) return;
        try
        {
            byte empty = 0;
            ThrowIfFailed(ar_engine_guides_v1(id, _generation, in empty, 0), nameof(ar_engine_guides_v1));
            scope.Attached = false;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Guide display already closed ({0}).", error.GetType().Name);
        }
    }
}
