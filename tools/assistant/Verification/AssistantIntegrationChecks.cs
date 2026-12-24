using System.Buffers.Binary;
using System.Text.Json;
using AccessRelayStudio.Application;
using AccessRelayStudio.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

static class AssistantIntegrationChecks
{
    internal static async Task Run(string[] args)
    {
        int bridgeIndex = Array.IndexOf(args, "--bridge");
        string bridge = bridgeIndex >= 0 ? Path.GetFullPath(args[bridgeIndex+1]) : Path.GetFullPath("src/AccessRelayStudio.Mcp/bin/Release/net10.0/AccessRelayStudio.Mcp.dll");
        string command = bridge.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? Environment.ProcessPath! : bridge;
        // dotnet run can use an apphost; prefer the known dotnet host for framework-dependent helpers.
        if (bridge.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? (OperatingSystem.IsWindows() ? "dotnet" : "/workspace/.dotnet/dotnet");
        var rehearsal = new IsolatedLuaRehearsal(command, command == bridge ? null : bridge);
        var held = await rehearsal.RunAsync(new("output.button(\"A\", true)\nwait(5000)", DurationMs: 32), default);
        Check(held.Valid && held.Started && !held.SafetyCertified && held.StopPreservesManual && held.DisconnectNeutral
            && held.Trace.Any(point => (point.Output.Buttons & 0x1000) != 0), "Actual-engine hold, stop and disconnect failed.");
        var failure = await rehearsal.RunAsync(new("while true do end"), default);
        Check(!failure.Valid && failure.Error is not null, "Unyielding Lua was accepted.");
        var nonAligned = await rehearsal.RunAsync(new("output.button(\"B\", true)\nwait(40)", Events: [new(0, default), new(3, new(0x1000,0,0,0,0,0,0)), new(19, default)]), default);
        Check(nonAligned.Started && nonAligned.Valid, "Non-tick-aligned physical events were lost.");
        using var access = new AssistantSession(); access.Configure(new(true, true));
        var host = new FakeContext(); var service = new StudioAssistantService(host, access) { Rehearsal = rehearsal };
        var draft = await service.CreateDraftAsync(new([ControlId.A], 20), default);
        Check(host.Profile.StickyControls.Count == 0, "Draft mutated profile.");
        await service.ApplyDraftFromStudioAsync(draft.Id, default);
        Check(host.Profile.StickyControls.Contains(ControlId.A) && !host.Profile.ScriptsEnabled, "Reviewed draft was not applied inactive.");
        await service.UndoFromStudioAsync(default); Check(host.Profile.StickyControls.Count == 0, "Undo did not restore original.");
        var stale = await service.CreateDraftAsync(new([ControlId.B]), default); host.Revision++;
        try { await service.ApplyDraftFromStudioAsync(stale.Id, default); throw new Exception("Stale draft applied"); }
        catch (AssistantException error) when (error.Code == "staleContext") { }
        access.Configure(new()); Check(service.Drafts().Length == 0, "Revoked drafts survived.");
        byte[] badHeader = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(badHeader, AssistantWire.MaximumBytes + 1);
        try { await AssistantWire.ReadAsync(new MemoryStream(badHeader), default); throw new Exception("Oversized frame accepted"); }
        catch (AssistantException error) when (error.Code == "messageTooLarge") { }
        string pipe = "AccessRelayTest." + Guid.NewGuid().ToString("N");
        await using var server = new AssistantPipeServer(service.DispatchAsync, pipe);
        var startArgs = command == bridge ? new List<string>() : new List<string> { bridge };
        startArgs.AddRange(["--pipe", pipe]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new() { Command = command, Arguments = startArgs,
            Name = "AccessRelay verification", InheritEnvironmentVariables = true }), cancellationToken: timeout.Token);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Check(tools.Any(tool => tool.Name == "draft_controls") && tools.All(tool => !tool.Name.Contains("apply") && !tool.Name.Contains("output_start")), "Wrong MCP capabilities.");
        var disabled = await client.CallToolAsync("read_studio_status", cancellationToken: timeout.Token);
        Check(disabled.IsError == true, "Disabled MCP access succeeded.");
        access.Configure(new(true, true));
        var state = await client.CallToolAsync("read_studio_status", cancellationToken: timeout.Token);
        Check(state.IsError != true && state.StructuredContent is not null, "SDK structured status failed: " + Describe(state));
        var resources = await client.ListResourcesAsync(cancellationToken: timeout.Token);
        Check(resources.Any(item => item.Uri == "accessrelay://docs/lua-contract"), "Lua resource missing.");
        var prompts = await client.ListPromptsAsync(cancellationToken: timeout.Token); Check(prompts.Count >= 5, "Coaching prompts missing.");
        var rpcDraft = await client.CallToolAsync("draft_controls", new Dictionary<string, object?> { ["request"] = new { stickyControls = new[] { "a" }, leftSmoothingMs = 10, rightSmoothingMs = 0 } }, cancellationToken: timeout.Token);
        Check(rpcDraft.IsError != true && service.Drafts().Length == 1, "SDK draft creation failed.");
        var tunables = new FakeTunables(); service.Tunables = tunables;
        var tuning = await client.CallToolAsync("read_tunable_settings", cancellationToken: timeout.Token);
        Check(tuning.IsError != true && tuning.StructuredContent?.GetProperty("groups")[0].GetProperty("settings")[0].GetProperty("choices").GetArrayLength() == 2
            && tuning.StructuredContent?.GetProperty("groups")[0].GetProperty("measurements").GetProperty("latePackets").GetInt32() == 42, "SDK settings read failed: " + Describe(tuning));
        async Task<CallToolResult> Propose(string value) => await client.CallToolAsync("draft_settings", new Dictionary<string, object?> { ["request"] = new {
            group = "stream", changes = new[] { new { id = "buffer", value } }, reason = "Late packets" } }, cancellationToken: timeout.Token);
        var refused = await Propose("400ms");
        Check(refused.IsError == true && Describe(refused).Contains("invalidValue") && Describe(refused).Contains("40ms"), "The SDK accepted a value outside the allowed list.");
        var proposed = await Propose("40ms");
        Check(proposed.IsError != true && service.SettingDrafts().Length == 1 && tunables.Values["buffer"] == "25ms", "SDK settings proposal failed or applied itself: " + Describe(proposed));
        Check(resources.Any(item => item.Uri == "accessrelay://docs/tuning-guide") && prompts.Any(item => item.Name == "tune_settings"), "Tuning guidance missing.");
        var legacyArgs = command == bridge ? new List<string>() : new List<string> { bridge };
        legacyArgs.AddRange(["--pipe", pipe]);
        await using var legacy = await McpClient.CreateAsync(new StdioClientTransport(new() { Command = command, Arguments = legacyArgs,
            Name = "AccessRelay legacy verification", InheritEnvironmentVariables = true }),
            new McpClientOptions { ProtocolVersion = "2025-11-25" }, cancellationToken: timeout.Token);
        var legacyStatus = await legacy.CallToolAsync("read_studio_status", cancellationToken: timeout.Token);
        Check(legacyStatus.IsError != true, "Legacy client tool-call failed: " + Describe(legacyStatus));
        string cancelPipe = "AccessRelayCancel." + Guid.NewGuid().ToString("N");
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var waitingServer = new AssistantPipeServer(async (request, cancellation) =>
        {
            if (request.Operation == "ping") return new { ready = true };
            requestStarted.SetResult();
            try { await Task.Delay(Timeout.Infinite, cancellation); }
            catch (OperationCanceledException) { observedCancellation.TrySetResult(); throw; }
            return null;
        }, cancelPipe);
        // Cancel an in-flight request. A timer can expire before a busy runner even connects.
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var pendingCall = AssistantWire.CallAsync("wait", new { }, abandon.Token, cancelPipe);
        if (await Task.WhenAny(requestStarted.Task, pendingCall) == requestStarted.Task) abandon.Cancel();
        try { await pendingCall; throw new Exception("The abandoned request returned a reply."); }
        catch (OperationCanceledException) when (abandon.IsCancellationRequested && !timeout.IsCancellationRequested) { }
        await observedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var recovered = await AssistantWire.CallAsync("ping", new { }, timeout.Token, cancelPipe);
        Check(recovered.Ok, "The private endpoint did not recover after an abandoned connection.");
        string deliveryPipe = "AccessRelayDelivery." + Guid.NewGuid().ToString("N"), payload = new('x', 100_000);
        await using var deliveryServer = new AssistantPipeServer((_, _) => Task.FromResult<object?>(new { payload }), deliveryPipe);
        for (int count = 0; count < 12; count++)
        {
            var delivered = await AssistantWire.CallAsync("read", new { }, timeout.Token, deliveryPipe);
            Check(delivered.Ok && delivered.Result?.GetProperty("payload").GetString() == payload, "A reply was truncated across a pipe disconnect.");
        }
        Console.WriteLine("PASS isolated actual-engine Lua, hold/stop/disconnect/budgets, draft review/undo/staleness, bounded framing, real SDK stdio tools/resources/prompts and current-user IPC.");
    }
    static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    static string Describe(CallToolResult result) => string.Join(" ", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
}
