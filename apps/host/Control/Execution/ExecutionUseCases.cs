using NexusPipeline.Core.Control;
using NexusPipeline.Core.Execution;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Execution;
using System.Runtime.Versioning;

namespace NexusPipeline.Host.Control.Execution;

[SupportedOSPlatform("windows")]
internal sealed class ExecutionUseCases(ExecutionAdmissionService admission, ExecutionControlService control,
    LocalCompletionAuthorization localAuthorization, DebugExecutionSimulator? simulation = null)
{
    internal object Preview(AuthenticatedControlRequest request, ExecutionSelectionRequest selection)
    {
        request.Require(ControlCapability.ExecutionPreview);
        using var draft = admission.DryRun(selection, DateTimeOffset.UtcNow);
        var explanation = draft.Explanation;
        var plan = draft.ReadPlan()?.ReadWire();
        request.Require(ControlCapability.ExecutionPreview);
        return new
        {
            draft.PlanDigest, explanation.HasRunnable, explanation.HasBlockedItems, explanation.ReasonCode,
            canPrepareInitialConfiguration = explanation.Items.Any(item => item.Source.Script.Kind == NexusPipeline.Core.Automation.AutomationKind.Generic &&
                item.Disposition == ExecutionExplanationDisposition.Blocked && item.ReasonCode == "configuration_required"),
            explanation.Selection.CatalogRevision, explanation.Selection.SettingsRevision,
            completionAction = explanation.Selection.CompletionAction,
            groups = explanation.Groups,
            disabledBindings = explanation.Selection.DisabledQueueBindings,
            items = explanation.Items.Select(item => new
            {
                item.Source.Ordinal, bindingId = item.Source.Binding.Id, scriptId = item.Source.Script.Id,
                userId = item.Source.User.Id, item.Disposition, item.ReasonCode,
                item.Source.SuccessfulRunsToday, item.Source.Binding.MaximumSuccessfulRunsPerDay,
                sourceRevisions = item.Source.SourceRevisions,
                tasks = draft.DebugAdapterPlans?.GetValueOrDefault(item.Source.Binding.Id)?.Tasks
            }).ToArray(),
            resources = plan?.PhysicalClaims.Select(item => new { item.ResourceKey, item.Mode }).ToArray() ??
                (draft.PlanDigest is null ? null : [])
        };
    }

    internal ExecutionControlAcceptance Start(AuthenticatedControlRequest request, Guid operationId,
        ExecutionSelectionRequest selection)
    {
        request.Require(ControlCapability.ExecutionStart);
        if (simulation is not null) return simulation.Start(operationId, request.SubjectId, selection, DateTimeOffset.UtcNow);
        admission.RequireReal();
        if (request.Origin != ControlOrigin.Local) return control.Start(operationId, request.SubjectId, selection, DateTimeOffset.UtcNow);
        var accepted = localAuthorization.StartLocal(admission, operationId, request.SubjectId, selection, DateTimeOffset.UtcNow);
        return control.DescribeAccepted(accepted, request.SubjectId);
    }

    internal ExecutionControlAcceptance Cancel(AuthenticatedControlRequest request, Guid operationId, Guid startOperationId,
        Guid runId, Guid attemptId)
    {
        request.Require(ControlCapability.ExecutionCancel);
        if (simulation is not null) return simulation.Cancel(operationId, request.SubjectId, startOperationId, runId, attemptId, DateTimeOffset.UtcNow);
        return control.Cancel(operationId, request.SubjectId, startOperationId, runId, attemptId, DateTimeOffset.UtcNow);
    }
}
