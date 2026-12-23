using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

/// <summary>Names a package that a local build already placed in the installed library.</summary>
internal sealed record LocalAddOnRequest(string Id, string Version, string ManifestSha256);
/// <summary>State is "updated", "waiting" (Studio switches when it is idle) or "failed" (nothing changed).</summary>
internal sealed record LocalAddOnReply(string State, string Message);

/// <summary>Switches to a locally built add-on without closing Studio. Runs on the window dispatcher.</summary>
internal sealed class LocalAddOnUpdates(string directory, IMarketplaceInstallation controller, InstalledGamePlugins plugins,
    Action requireIdle, Action changed, CancellationToken lifetime, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(2);
    private LocalAddOnRequest? _pending;
    private bool _waiting;

    internal async Task<LocalAddOnReply> ApplyAsync(LocalAddOnRequest request)
    {
        if (!GamePackManifest.Identifier(request.Id, 60) || !GamePackManifest.Identifier(request.Version, 40))
            return new("failed", "The add-on name or version is invalid.");
        try
        {
            string manifest = Path.Combine(directory, request.Id + "@" + request.Version, "pack.json");
            var pack = await Task.Run(() => GamePackDefinition.Read(manifest), lifetime);
            if (pack.Manifest.Id != request.Id || pack.Manifest.Version != request.Version
                || !pack.ManifestSha256.Equals(request.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                return new("failed", "The installed add-on differs from the requested build.");
            // A build that cannot load must never replace the working one, now or after a wait.
            plugins.Verify(pack);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        { return new("failed", error.GetBaseException().Message); }

        // The newest request replaces an earlier one that is still waiting.
        _pending = request;
        var reply = await SwitchAsync(request);
        if (reply.State != "waiting") { if (_pending == request) _pending = null; }
        else if (!_waiting) _ = WaitAsync();
        return reply;
    }

    private async Task WaitAsync()
    {
        _waiting = true;
        try
        {
            while (_pending is { } request)
            {
                await (delay ?? Task.Delay)(Retry, lifetime);
                if (_pending != request) continue;
                var reply = await SwitchAsync(request);
                if (reply.State == "waiting") continue;
                if (reply.State == "failed") Trace.TraceWarning("Local add-on update: {0}", reply.Message);
                if (_pending == request) _pending = null;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceError("Local add-on update: {0}", error.Message); _pending = null; }
        finally { _waiting = false; }
    }

    private async Task<LocalAddOnReply> SwitchAsync(LocalAddOnRequest request)
    {
        // The player can open before any add-on has loaded. The first scan then finds this build.
        if (!plugins.HasInventory) return new("updated", "Studio will use it when it loads add-ons.");
        try { requireIdle(); }
        catch (InvalidOperationException error) { return new("waiting", error.Message); }
        await controller.RefreshInstalledPacksAsync(plugins, requireIdle, lifetime, (request.Id, request.Version));
        if (plugins.IsActive(request.ManifestSha256))
        {
            changed();
            return new("updated", "Studio is using the new version.");
        }
        if (!controller.HasMarketplacePack(request.Id, request.Version, request.ManifestSha256))
            return new("waiting", "Studio is finishing another action.");
        changed();
        return new("failed", plugins.Errors.Length != 0 ? string.Join(" ", plugins.Errors)
            : "Studio kept a newer installed version of this add-on.");
    }
}

/// <summary>One line of JSON in, one line out. Only this Windows account can connect.</summary>
internal static class LocalAddOnPipe
{
    private const int MaximumBytes = 4096;
    internal static string NameFor(int processId) => "AccessRelayStudio.AddOns." + processId;

    internal static async Task RunAsync(string name, Func<LocalAddOnRequest, Task<LocalAddOnReply>> apply, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                LocalAddOnReply reply;
                try
                {
                    var request = JsonSerializer.Deserialize<LocalAddOnRequest>(await ReadLineAsync(pipe, deadline.Token).ConfigureAwait(false), DesktopJson.Options);
                    if (request is not { Id: not null, Version: not null, ManifestSha256: not null }) throw new JsonException();
                    deadline.CancelAfter(TimeSpan.FromSeconds(90));
                    reply = await apply(request).WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                { reply = new("failed", "The add-on request is invalid."); }
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                byte[] line = [.. JsonSerializer.SerializeToUtf8Bytes(reply, DesktopJson.Options), (byte)'\n'];
                await pipe.WriteAsync(line, deadline.Token).ConfigureAwait(false);
                // Closing first would discard a reply the script has not read yet.
                _ = await pipe.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (OperationCanceledException) { /* The script stopped answering. */ }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Local add-on pipe: {0}", error.GetType().Name);
                try { await Task.Delay(1000, stop).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }
    }

    private static async Task<string> ReadLineAsync(Stream pipe, CancellationToken cancellation)
    {
        var data = new byte[MaximumBytes];
        for (int length = 0; length < data.Length;)
        {
            int read = await pipe.ReadAsync(data.AsMemory(length), cancellation).ConfigureAwait(false);
            if (read == 0) break;
            int end = Array.IndexOf(data, (byte)'\n', length, read);
            length += read;
            if (end >= 0) return Encoding.UTF8.GetString(data, 0, end);
        }
        throw new InvalidDataException("Incomplete request.");
    }
}
