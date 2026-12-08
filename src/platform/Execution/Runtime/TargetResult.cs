using NexusPipeline.Core.Configuration;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

internal sealed record TargetResult(string Format, string StepId, EngineOutcome Engine, string Reason)
{
    internal const string FormatId = "nexus.execution.target-result";

    internal static bool Matches(JsonElement participant) => participant.TryGetProperty("identity", out var identity) &&
        identity.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String && format.GetString() == FormatId;

    internal static TargetResult? Read(AttemptJournalView view, string stepId) =>
        ExecutionInvocationCodec.Current(view).Participants.Where(Matches).Where(item => item.GetProperty("identity").GetProperty("stepId").GetString() == stepId)
            .Select(item => item.GetProperty("identity").Deserialize<TargetResult>(StepResultCodec.Options) ?? throw Invalid()).SingleOrDefault();

    internal static JsonObject Participant(TargetResult result, string scriptId) => new()
    {
        ["participantId"] = Guid.NewGuid().ToString("D"), ["kind"] = "database", ["resourceKey"] = "automation:" + scriptId,
        ["identity"] = JsonSerializer.SerializeToNode(result, StepResultCodec.Options)
    };

    internal static void Record(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        AttemptWriterState state, TargetResult result)
    {
        if (Read(state.Latest.Root, result.StepId) is { } previous)
        {
            if (previous != result) throw Invalid();
            return;
        }
        if (state.Latest.Phase != JournalPhase.Applying || state.Latest.Revision != state.Journal.Revision ||
            state.Gate.State != EffectGateState.Entered) throw Invalid();
        var step = state.Total.Steps.Single(step => step.StepId == result.StepId);
        var document = JsonNode.Parse(state.Latest.Export())!.AsObject();
        document["revision"] = state.Latest.Revision + 1;
        document["updatedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'");
        document["participants"]!.AsArray().Add(Participant(result, step.ScriptId));
        new OperationStateStore(instance, contracts).Append(state.Journal.JournalId, state.Latest.Revision,
            JsonSerializer.SerializeToUtf8Bytes(document), null, false);
        ExecutionAttemptProjection.Synchronize(instance, database, contracts,
            AttemptWriterState.Read(instance, database, contracts, state.Journal.JournalId), false, null, null);
    }

    internal static TargetResult? Create(string stepId, TargetExecutionOutcome? outcome, TargetCleanupFact? cleanup, bool launcherFailed)
    {
        if (launcherFailed) return new(FormatId, stepId, EngineOutcome.Failed, "execution_provider_launcher_start_failed");
        return outcome switch
        {
            TargetExecutionOutcome.LaunchFailed => new(FormatId, stepId, EngineOutcome.Failed, "execution_target_launch_failed"),
            TargetExecutionOutcome.ReadinessTimedOut => new(FormatId, stepId, EngineOutcome.Failed, "execution_target_readiness_timeout"),
            TargetExecutionOutcome.ReadinessUnknown => new(FormatId, stepId, EngineOutcome.Unknown, "execution_target_readiness_unverified"),
            _ when cleanup is { Outcome: TargetCleanupOutcome.Failed } => new(FormatId, stepId, EngineOutcome.Failed, cleanup.ReasonCode),
            _ when cleanup is { Outcome: TargetCleanupOutcome.Unverified } => new(FormatId, stepId, EngineOutcome.Unknown, cleanup.ReasonCode),
            TargetExecutionOutcome.OwnedReady or TargetExecutionOutcome.ControlledReady =>
                new(FormatId, stepId, EngineOutcome.Succeeded, "execution_target_ready"),
            _ => null
        };
    }

    internal static ExecutionTargetCleanup Cleanup(ExecutionPlan total, AttemptJournalView journal, string stepId, TargetExecutionOutcome? outcome)
    {
        var step = total.Steps.Single(item => item.StepId == stepId);
        if (step.Target is not { } target || target.Kind == "pc" && (target.Pc is null || target.Android is not null) ||
            target.Kind == "android" && (target.Android is null || target.Pc is not null) || target.Kind is not ("pc" or "android"))
            throw new IOException("execution_target_definition_required");
        var result = StepResultCodec.Read(journal, total).SingleOrDefault(item => item.Binding.StepId == stepId);
        var main = result is null ? new ExecutionStepFact(stepId, EngineOutcome.NotStarted, BusinessOutcome.Unverified, "execution_primary_not_dispatched") :
            new(stepId, result.Latest.Engine, result.Latest.Business, result.Latest.ReasonCode);
        var localStop = result?.Latest.ReasonCode switch
        {
            "execution_business_failed" => StepStopCause.BusinessFailed,
            "execution_step_stall_timeout" => StepStopCause.StallTimeout,
            "execution_step_total_timeout" => StepStopCause.StepTotalTimeout,
            _ => StepStopCause.Continue
        };
        var stop = DispatchIntentCodec.Read(journal, total)?.ReasonCode switch
        {
            null or DispatchIntentCodec.CompletionReason => ExecutionStopReason.Completed,
            DispatchIntentCodec.Reason => ExecutionStopReason.Cancelled,
            DispatchIntentCodec.BudgetReason => ExecutionStopReason.TotalBudgetExhausted,
            DispatchIntentCodec.InterruptionReason or DispatchIntentCodec.TargetReason => ExecutionStopReason.Interrupted,
            _ => throw new IOException("execution_target_cleanup_close_unrecognized")
        };
        var stage = outcome switch
        {
            TargetExecutionOutcome.LaunchFailed when target.LaunchByHost => TargetStageOutcome.LaunchFailed,
            TargetExecutionOutcome.ReadinessTimedOut when target.LaunchByHost => TargetStageOutcome.ReadinessTimedOut,
            TargetExecutionOutcome.OwnedReady or TargetExecutionOutcome.ExternalReady or
                TargetExecutionOutcome.ControlledReady => TargetStageOutcome.Ready,
            _ => TargetStageOutcome.NotAttempted
        };
        var cleanup = TargetLifecyclePolicy.Cleanup(new(target.Kind == "pc" ? ExecutionTargetKind.Pc : ExecutionTargetKind.Android,
            target.LaunchByHost, target.ForceCloseAtEnd), target.Kind == "pc" ? ExecutionTargetAuthority.OwnedPcProcess :
            ExecutionTargetAuthority.ExplicitAndroidControl, main, stop, ExecutionRunContinuation.Final, localStop, stage);
        if (target.Android is not { } android) return cleanup;
        if (android.Package is null && cleanup.Application == TargetCleanupAction.StopAndroidApplication)
            cleanup = cleanup with { Application = TargetCleanupAction.None };
        if (cleanup.Device == TargetCleanupAction.ShutdownAndroid && android.Driver == "genericAdb" &&
            (android.Emulator is not { } emulator || !ExecutionAndroidCommands.SupportsDevicePower(emulator)))
            cleanup = cleanup with { Device = TargetCleanupAction.None, ReasonCode = "execution_target_device_preserved" };
        return cleanup;
    }

    private static IOException Invalid() => new("execution_target_result_unbound");
}
