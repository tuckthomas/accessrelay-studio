using System.Text.Json;

namespace AccessRelayStudio.Application;

public sealed partial class StudioAssistantService
{
    public Func<AssistantRequest, CancellationToken, Task<object?>>? OfflineDispatch { get; set; }
    public Func<AssistantRequest, AssistantGrant, CancellationToken, Task<object?>>? AiComputeDispatch { get; set; }
    public async Task<object?> DispatchAsync(AssistantRequest request, CancellationToken cancellation)
    {
        switch (request.Operation)
        {
            case "status": return await ReadStatusAsync(cancellation);
            case "draftControls": return await CreateDraftAsync(AssistantJson.Read<ProfileDraftRequest>(request.Arguments), cancellation);
            case "tuning": return await ReadTuningAsync(cancellation);
            case "draftSettings": return await CreateSettingDraftAsync(AssistantJson.Read<SettingDraftRequest>(request.Arguments), cancellation);
            case "simulateLua":
            {
                var grant = Access.Require(drafts: true);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, grant.Cancellation);
                if (Rehearsal is null) throw new AssistantException("workerUnavailable", "The isolated rehearsal worker is unavailable.");
                var result = await Rehearsal.RunAsync(AssistantJson.Read<LuaSimulationRequest>(request.Arguments), linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                Access.Check(grant); return result;
            }
            case "trainingInputs" or "auditDataset" or "visionExperiment" or "trainingJob" or "cancelTrainingJob":
                Access.Require(offline: true);
                if (OfflineDispatch is null) throw new AssistantException("offlineUnavailable", "Register offline tools and inputs in Studio Settings.");
                return await OfflineDispatch(request, cancellation);
            case "aiComputeStatus" or "aiTrainingRecipes" or "aiComputeStart" or "aiComputeStop"
                or "aiTrainingPreview" or "aiTrainingSubmit" or "aiTrainingObserve" or "aiTrainingCancel" or "aiTrainingEvaluate":
            {
                var grant = Access.Require(offline: true);
                if (AiComputeDispatch is null)
                    throw new AssistantException("aiComputeUnavailable", "Select an installed AI compute provider in Settings → AI providers.");
                bool isTeardown = request.Operation is "aiComputeStop" or "aiTrainingCancel";
                using var linked = isTeardown ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellation, grant.Cancellation);
                var result = await AiComputeDispatch(request, grant, linked?.Token ?? cancellation);
                if (!isTeardown)
                {
                    linked!.Token.ThrowIfCancellationRequested();
                    Access.Check(grant);
                }
                return result;
            }
            default: throw new AssistantException("unknownOperation", "This assistant operation is not supported.");
        }
    }
}
