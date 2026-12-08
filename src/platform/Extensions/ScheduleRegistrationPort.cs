using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Extensibility.Scheduling;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Extensions;

public sealed class ScheduleRegistrationPort : IScheduleRegistrationPort
{
    private readonly ExtensionScope _scope;
    private readonly ScheduledWorkRegistry _registry;
    private readonly bool _declared;

    public ScheduleRegistrationPort(ExtensionManifest manifest, ExtensionScope scope, ScheduledWorkRegistry registry, ContractReader reader)
    {
        var admitted = new ExtensionManifestAdmission(reader).ReadCurrent(JsonSerializer.SerializeToUtf8Bytes(manifest), scope.Activation.ExtensionId);
        _scope = scope; _registry = registry;
        _declared = admitted.Capabilities.Contains("schedule.register", StringComparer.Ordinal);
    }

    public async ValueTask RegisterAsync(string providerId, IScheduledWorkHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        cancellationToken.ThrowIfCancellationRequested();
        _scope.Cancellation.ThrowIfCancellationRequested();
        if (!_declared) throw new UnauthorizedAccessException("schedule_register_capability_required");
        var registration = _registry.Register(_scope.Activation, providerId, CreateSource(handler));
        await _scope.OwnAsync(new Lifetime(registration)).ConfigureAwait(false);
        _scope.Cancellation.ThrowIfCancellationRequested();
    }

    private static IScheduledWorkSource CreateSource(IScheduledWorkHandler handler) => handler switch
    {
        IManualWorkHandler manual => ManualWorkSources.Create(manual),
        IScheduledWorkPlanningHandler planning => new PlanningSource(planning),
        _ => new Source(handler)
    };

    internal class PlanningSource(IScheduledWorkPlanningHandler handler) : IWorkPlanSource
    {
        private readonly Source _execution = new(handler);
        public ValueTask<ScheduledBusinessResult> ExecuteAsync(FrozenScheduledInvocation invocation, CancellationToken cancellationToken) =>
            _execution.ExecuteAsync(invocation, cancellationToken);

        public async ValueTask<ScheduledBusinessResult> ExecutePlannedAsync(PlannedScheduledInvocation invocation, CancellationToken cancellationToken)
        {
            var context = new ScheduledPlannedInvocation { Format = "nexus.schedule.planned-invocation", Version = 1,
                Invocation = ScheduledInvocationWire.ToWire(invocation.Invocation), PlansRevision = invocation.PlansRevision,
                TaskRevision = invocation.TaskRevision, OwnerTaskId = invocation.OwnerTaskId?.ToString("D") };
            var result = await handler.ExecutePlannedAsync(context, cancellationToken).ConfigureAwait(false)
                ?? throw new JsonException("scheduled_work_result_missing");
            return Source.ReadResult(invocation.Invocation, result);
        }

        public async ValueTask<NexusPipeline.Core.Scheduling.ScheduledWorkPlans> ReadPlansAsync(CancellationToken cancellationToken)
        {
            var wire = await handler.ReadPlansAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new JsonException("scheduled_plans_missing");
            if (wire.Format != "nexus.schedule.work-plans" || wire.Version != 1 ||
                !ControlRequestJson.Revision(wire.Revision) || wire.Tasks is not { Count: <= 4096 })
                throw ControlRequestJson.Invalid();
            var result = new NexusPipeline.Core.Scheduling.ScheduledWorkPlans(wire.Revision, wire.Tasks.Select(task =>
            {
                if (task is null || !Guid.TryParseExact(task.TaskId, "D", out var id) ||
                    task.OwnerTaskId is not null && !ControlRequestJson.IsUuid(task.OwnerTaskId) ||
                    !ControlRequestJson.Revision(task.Revision, 1) || !ControlRequestJson.Text(task.TimeZoneId, 1, 128) ||
                    task.LocalMinute is < 0 or > 1439 || task.TimeoutSeconds is < 1 or > 604800 ||
                    task.Weekdays is not { Count: >= 1 and <= 7 } || task.Weekdays.Any(day => day is < 0 or > 6) ||
                    task.Weekdays.Distinct().Count() != task.Weekdays.Count)
                    throw ControlRequestJson.Invalid();
                return new WorkTaskPlan(id, task.Revision, task.IsEnabled, task.TimeZoneId,
                    task.Weekdays.Select(day => (int)day).ToImmutableArray(), (int)task.LocalMinute, (int)task.TimeoutSeconds,
                    ScheduledInvocationWire.ReadIds(task.NotificationTaskIds, 99),
                    task.OwnerTaskId is null ? null : Guid.ParseExact(task.OwnerTaskId, "D"));
            }).ToImmutableArray());
            WorkPlanPolicy.Validate(result); return result;
        }
    }

    private sealed class Lifetime(IDisposable registration) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { registration.Dispose(); return ValueTask.CompletedTask; }
    }

    internal class Source(IScheduledWorkHandler handler) : IScheduledWorkSource
    {
        public async ValueTask<ScheduledBusinessResult> ExecuteAsync(FrozenScheduledInvocation invocation, CancellationToken cancellationToken)
        {
            var request = ScheduledInvocationWire.ToWire(invocation);
            var result = await handler.ExecuteAsync(request, cancellationToken).ConfigureAwait(false) ?? throw new JsonException("scheduled_work_result_missing");
            return ReadResult(invocation, result);
        }

        internal static ScheduledBusinessResult ReadResult(FrozenScheduledInvocation invocation, ScheduledWorkResult result)
        {
            if (result.Format != "nexus.schedule.work-result" || result.Version != 1 ||
                result.BusinessOutcome is not ("unverified" or "succeeded" or "partial" or "failed" or "notApplicable" or "cancelled") ||
                result.ReasonCode is not { Length: >= 1 and <= 80 } reason || reason[0] is < 'a' or > 'z' ||
                reason.Any(character => character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')))
                throw ControlRequestJson.Invalid();
            var request = ScheduledInvocationWire.ToWire(invocation);
            if (result.Invocation is not { NotificationTaskIds: { } ids } returned || ids.Count != request.NotificationTaskIds.Count ||
                !ids.SequenceEqual(request.NotificationTaskIds, StringComparer.Ordinal) ||
                returned with { NotificationTaskIds = request.NotificationTaskIds } != request)
                throw new JsonException("scheduled_work_result_invocation_unbound");
            return new(Enum.Parse<BusinessOutcome>(result.BusinessOutcome, true), reason);
        }
    }
}
