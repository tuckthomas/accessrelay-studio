using System.ComponentModel;
using System.Text.Json;
using AccessRelayStudio.Application;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

static class Bridge
{
    internal static string? Pipe;
    internal static async Task<CallToolResult> Call(string operation, object args, CancellationToken cancellation)
    {
        AssistantReply reply;
        try { reply = await AssistantWire.CallAsync(operation, args, cancellation, Pipe); }
        catch (AssistantException error) { reply = new(false, null, error.Code, error.Message); }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        { reply = new(false, null, "studioUnavailable", "Studio is unavailable or the request was cancelled. Check Settings before retrying."); }
        var data = reply.Ok ? reply.Result!.Value : JsonSerializer.SerializeToElement(new { code = reply.Code, message = reply.Message }, AssistantJson.Options);
        return new() { IsError = !reply.Ok, StructuredContent = data,
            Content = [new TextContentBlock { Text = data.GetRawText() }] };
    }
    internal static async Task<string> Resource(string operation, CancellationToken cancellation)
    {
        var result = await Call(operation, new { }, cancellation);
        if (result.IsError == true) throw new ModelContextProtocol.McpException(((TextContentBlock)result.Content[0]).Text);
        return ((TextContentBlock)result.Content[0]).Text;
    }
}

[McpServerToolType]
public sealed class StudioTools
{
    [McpServerTool(Name = "read_studio_status", ReadOnly = true, OpenWorld = false), Description("Read redacted runtime/effective configuration and evidence-based blocker explanations. Requires Studio access; never activates devices.")]
    public static Task<CallToolResult> Status(CancellationToken cancellation) => Bridge.Call("status", new { }, cancellation);

    [McpServerTool(Name = "draft_controls", OpenWorld = false), Description("Propose sticky/smoothing controls and optional Lua mapping. Requires draft permission. Returns an expiring draft; user reviews/applies in Studio. No activation or direct apply.")]
    public static Task<CallToolResult> Draft(ProfileDraftRequest request, CancellationToken cancellation) => Bridge.Call("draftControls", request, cancellation);

    [McpServerTool(Name = "read_tunable_settings", ReadOnly = true, OpenWorld = false), Description("Read the settings an assistant may tune: current value, default, allowed values, trade-offs, when a change takes effect, and measurements from recent sessions. Read this before draft_settings. Covers Xbox streaming settings such as the stream buffer. Requires Studio access; changes nothing.")]
    public static Task<CallToolResult> Tuning(CancellationToken cancellation) => Bridge.Call("tuning", new { }, cancellation);

    [McpServerTool(Name = "draft_settings", OpenWorld = false), Description("Propose setting changes for the user to review in Studio. Use only group ids, setting ids and values from read_tunable_settings, and give a short plain reason that cites the measurements. Requires draft permission. Never applies anything: the user applies or undoes it under Settings > Assistant. Prefer one change at a time. Read accessrelay://docs/tuning-guide first.")]
    public static Task<CallToolResult> DraftSettings(SettingDraftRequest request, CancellationToken cancellation) => Bridge.Call("draftSettings", request, cancellation);

    [McpServerTool(Name = "simulate_lua", ReadOnly = true, OpenWorld = false), Description("Rehearse the actual Lua engine in a bounded isolated process using synthetic physical events. No hardware execution or general safety certification.")]
    public static Task<CallToolResult> Simulate(LuaSimulationRequest request, CancellationToken cancellation) => Bridge.Call("simulateLua", request, cancellation);

    [McpServerTool(Name = "list_training_inputs", ReadOnly = true, OpenWorld = false), Description("List opaque IDs for dataset folders, threshold files and workspace explicitly registered in Studio. Requires offline permission; no arbitrary paths.")]
    public static Task<CallToolResult> Inputs(CancellationToken cancellation) => Bridge.Call("trainingInputs", new { }, cancellation);

    [McpServerTool(Name = "audit_dataset", OpenWorld = false), Description("Start a bounded local audit of registered sessions with actual provenance validators. Does not edit labels, certify data quality or access held-out sessions for tuning.")]
    public static Task<CallToolResult> Audit(string[] datasetIds, CancellationToken cancellation) => Bridge.Call("auditDataset", new { datasetIds }, cancellation);

    [McpServerTool(Name = "run_vision_experiment", OpenWorld = false), Description("Start a CPU-only, bounded experiment on registered train/validation IDs. Default planOnly=true. Requires registered interpreter/workspace/thresholds. Never evaluates held-out data, promotes a model or enables assistance.")]
    public static Task<CallToolResult> Experiment(string[] trainingIds, string[] validationIds, string thresholdsId,
        CancellationToken cancellation, bool planOnly = true, int epochs = 1, int seed = 20261112)
        => Bridge.Call("visionExperiment", new { trainingIds, validationIds, thresholdsId, planOnly, epochs, seed }, cancellation);

    [McpServerTool(Name = "read_training_job", ReadOnly = true, OpenWorld = false), Description("Read bounded status and metrics for this access window's offline job. Raw clips, labels and private paths are excluded.")]
    public static Task<CallToolResult> Job(string jobId, CancellationToken cancellation) => Bridge.Call("trainingJob", new { jobId }, cancellation);

    [McpServerTool(Name = "cancel_training_job", OpenWorld = false, Idempotent = true), Description("Cancel an offline job and terminate its owned process tree. Existing files remain for user review in Studio.")]
    public static Task<CallToolResult> Cancel(string jobId, CancellationToken cancellation) => Bridge.Call("cancelTrainingJob", new { jobId }, cancellation);

    [McpServerTool(Name = "read_ai_compute_status", ReadOnly = true, OpenWorld = false), Description("Read redacted status, pooled balance, burn rate, active session and cleanup state from the active AI compute provider. Requires offline permission; never allocates compute.")]
    public static Task<CallToolResult> AiComputeStatus(CancellationToken cancellation, bool refreshBalance = false)
        => Bridge.Call("aiComputeStatus", new { refreshBalance }, cancellation);

    [McpServerTool(Name = "list_ai_training_recipes", ReadOnly = true, OpenWorld = false), Description("List approved typed training recipes exposed by the active AI compute provider. Requires offline permission.")]
    public static Task<CallToolResult> AiTrainingRecipes(CancellationToken cancellation)
        => Bridge.Call("aiTrainingRecipes", new { }, cancellation);

    [McpServerTool(Name = "start_ai_compute_session", OpenWorld = false), Description("Start an owned remote compute session using the user's configured limits in Studio. Requires offline permission; never overrides unit ceilings or triggers purchases.")]
    public static Task<CallToolResult> AiComputeStart(CancellationToken cancellation)
        => Bridge.Call("aiComputeStart", new { }, cancellation);

    [McpServerTool(Name = "stop_ai_compute_session", OpenWorld = false, Idempotent = true), Description("Stop the active owned remote compute session and verify removal. Requires offline permission.")]
    public static Task<CallToolResult> AiComputeStop(CancellationToken cancellation)
        => Bridge.Call("aiComputeStop", new { }, cancellation);

    [McpServerTool(Name = "preview_ai_training_job", ReadOnly = true, OpenWorld = false), Description("Run a local dataset audit and return a redacted upload preview for an approved recipe without uploading or starting compute. Requires offline permission.")]
    public static Task<CallToolResult> AiTrainingPreview(string recipeId, CancellationToken cancellation,
        string? datasetId = null, string? datasetPath = null, int epochs = 10, int maxDurationMinutes = 30, decimal maxComputeUnits = 2)
        => Bridge.Call("aiTrainingPreview", new { recipeId, datasetId, datasetPath, epochs, maxDurationMinutes, maxComputeUnits }, cancellation);

    [McpServerTool(Name = "submit_ai_training_job", OpenWorld = false), Description("Submit an approved typed training recipe to the active remote compute session. Requires offline permission, uploadConsent=true and limits within user-configured ceilings.")]
    public static Task<CallToolResult> AiTrainingSubmit(string recipeId, string manifestSha256, CancellationToken cancellation,
        string? datasetId = null, string? datasetPath = null, int epochs = 10, int maxDurationMinutes = 30, decimal maxComputeUnits = 2, bool uploadConsent = false)
        => Bridge.Call("aiTrainingSubmit", new { recipeId, manifestSha256, datasetId, datasetPath, epochs, maxDurationMinutes, maxComputeUnits, uploadConsent }, cancellation);

    [McpServerTool(Name = "observe_ai_training_job", ReadOnly = true, OpenWorld = false), Description("Read bounded progress, state and estimated compute usage for a remote training job. Raw local paths are omitted.")]
    public static Task<CallToolResult> AiTrainingObserve(string sessionId, string jobId, CancellationToken cancellation)
        => Bridge.Call("aiTrainingObserve", new { sessionId, jobId }, cancellation);

    [McpServerTool(Name = "cancel_ai_training_job", OpenWorld = false, Idempotent = true), Description("Cancel a remote training job by sessionId and jobId.")]
    public static Task<CallToolResult> AiTrainingCancel(string sessionId, string jobId, CancellationToken cancellation)
        => Bridge.Call("aiTrainingCancel", new { sessionId, jobId }, cancellation);

    [McpServerTool(Name = "evaluate_ai_training_candidate", ReadOnly = true, OpenWorld = false), Description("Run local held-out evaluation on a downloaded candidate job output and compare with baseline. Always returns promotionApproved=false.")]
    public static Task<CallToolResult> AiTrainingEvaluate(string jobId, CancellationToken cancellation,
        string? datasetId = null, string? datasetPath = null, string split = "test")
        => Bridge.Call("aiTrainingEvaluate", new { jobId, datasetId, datasetPath, split }, cancellation);
}

[McpServerResourceType]
public sealed class StudioResources
{
    [McpServerResource(UriTemplate = "accessrelay://studio/status", Name = "studio_status", MimeType = "application/json"), Description("Redacted status, effective configuration and blocker codes.")]
    public static Task<string> Status(CancellationToken cancellation) => Bridge.Resource("status", cancellation);
    [McpServerResource(UriTemplate = "accessrelay://docs/lua-contract", Name = "lua_contract", MimeType = "text/markdown"), Description("The actual shipped Lua engine contract and limits.")]
    public static string Lua() => StudioAssistantService.LuaContract();
    [McpServerResource(UriTemplate = "accessrelay://docs/tuning-guide", Name = "tuning_guide", MimeType = "text/markdown"), Description("How to fine-tune Studio settings from measurements, one reviewed change at a time.")]
    public static string Tuning() => StudioAssistantService.TuningGuide();
    [McpServerResource(UriTemplate = "accessrelay://studio/capabilities", Name = "capabilities", MimeType = "application/json"), Description("Actual assistant capabilities and excluded device/deployment operations.")]
    public static string Capabilities() => JsonSerializer.Serialize(new { schemaVersion = 1,
        transport = "stdio to current-user-only app pipe", activation = "Settings opt-in, time-limited",
        canApplyDraftsFromMcp = false, canActivateDevices = false, canPromoteModels = false, canReadRawMedia = false,
        supportsAiComputeOrchestration = true,
        controlFlow = "inspect -> draft/rehearse -> review in Studio -> apply -> observe -> undo",
        dataFlow = "The external MCP client can send returned context to its own AI provider." }, AssistantJson.Options);
}

[McpServerPromptType]
public sealed class StudioPrompts
{
    [McpServerPrompt(Name = "accommodation_planner"), Description("Plan a small reversible change around comfortable controls and user goals.")]
    public static string Accommodation() => StudioAssistantService.Prompts["accommodation_planner"];
    [McpServerPrompt(Name = "tune_settings"), Description("Fine-tune Studio settings, such as Xbox streaming, from measurements and the user's own description.")]
    public static string Tune() => StudioAssistantService.Prompts["tune_settings"];
    [McpServerPrompt(Name = "diagnose_studio"), Description("Explain actual runtime blockers without guessing or bypassing gates.")]
    public static string Diagnose() => StudioAssistantService.Prompts["diagnose_studio"];
    [McpServerPrompt(Name = "dataset_coverage_coach"), Description("Identify useful independent recordings and retain label review/held-out isolation.")]
    public static string Coverage() => StudioAssistantService.Prompts["dataset_coverage_coach"];
    [McpServerPrompt(Name = "personal_sound_coach"), Description("Plan low-effort sound recognition trials without exporting audio or making clinical claims.")]
    public static string Sounds() => StudioAssistantService.Prompts["personal_sound_coach"];
    [McpServerPrompt(Name = "review_model_experiment"), Description("Review reproducible validation evidence without model promotion.")]
    public static string Experiments() => StudioAssistantService.Prompts["review_model_experiment"];
}
