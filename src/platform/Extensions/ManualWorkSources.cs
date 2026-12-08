using System.Collections.Immutable;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Extensibility.Scheduling;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Extensions;

internal static class ManualWorkSources
{
    internal static IScheduledWorkSource Create(IManualWorkHandler handler) =>
        handler is IScheduledWorkPlanningHandler planning ? new Combined(handler, planning) : new Manual(handler);

    private sealed class Manual : ScheduleRegistrationPort.Source, IManualWorkSource
    {
        private readonly IManualWorkHandler _handler;
        private readonly WorkIdentityProjector _identity;
        internal Manual(IManualWorkHandler handler) : base(handler)
        { _handler = handler; _identity = new(handler); }
        public string? IdentityVersion => _identity.Version;
        public Core.Secrets.SecretValue ProjectIdentity(string field, Core.Secrets.SecretValue material) => _identity.Project(field, material);
        public bool CanRotateIdentity(string field, Core.Secrets.SecretValue before, Core.Secrets.SecretValue after) => _identity.CanRotate(field, before, after);
        public ValueTask<Core.Scheduling.ManualWorkTask?> ReadTaskAsync(Guid taskId, CancellationToken cancellation) => ReadAsync(_handler, taskId, cancellation);
        public ValueTask<ScheduledBusinessResult> ExecuteManualAsync(ManualInvocation invocation, CancellationToken cancellation) =>
            ManualWorkSources.ExecuteAsync(_handler, invocation, cancellation);
    }

    private sealed class Combined : ScheduleRegistrationPort.PlanningSource, IManualWorkSource
    {
        private readonly IManualWorkHandler _handler;
        private readonly WorkIdentityProjector _identity;
        internal Combined(IManualWorkHandler handler, IScheduledWorkPlanningHandler planning) : base(planning)
        { _handler = handler; _identity = new(handler); }
        public string? IdentityVersion => _identity.Version;
        public Core.Secrets.SecretValue ProjectIdentity(string field, Core.Secrets.SecretValue material) => _identity.Project(field, material);
        public bool CanRotateIdentity(string field, Core.Secrets.SecretValue before, Core.Secrets.SecretValue after) => _identity.CanRotate(field, before, after);
        public ValueTask<Core.Scheduling.ManualWorkTask?> ReadTaskAsync(Guid taskId, CancellationToken cancellation) => ReadAsync(_handler, taskId, cancellation);
        public ValueTask<ScheduledBusinessResult> ExecuteManualAsync(ManualInvocation invocation, CancellationToken cancellation) =>
            ManualWorkSources.ExecuteAsync(_handler, invocation, cancellation);
    }

    private static async ValueTask<Core.Scheduling.ManualWorkTask?> ReadAsync(IManualWorkHandler handler,
        Guid taskId, CancellationToken cancellation)
    {
        var wire = await handler.ReadTaskAsync(taskId, cancellation).ConfigureAwait(false);
        if (wire is null) return null;
        if (wire.Format != "nexus.manual.work-task" || wire.Version != 1 ||
            !ControlRequestJson.IsUuid(wire.TaskId) || !ControlRequestJson.Revision(wire.Revision, 1) ||
            !ControlRequestJson.Text(wire.TimeZoneId, 1, 128) || wire.TimeoutSeconds is < 1 or > 604800)
            throw ControlRequestJson.Invalid();
        var notifications = ScheduledInvocationWire.ReadIds(wire.NotificationTaskIds, 99);
        var scheduled = ScheduledInvocationWire.ReadIds(wire.ScheduledTaskIds, 4096);
        var result = new Core.Scheduling.ManualWorkTask(Guid.ParseExact(wire.TaskId, "D"), wire.Revision, wire.IsEnabled,
            wire.TimeZoneId, checked((int)wire.TimeoutSeconds), notifications, scheduled);
        ManualWorkPolicy.Validate(result);
        if (result.TaskId != taskId) throw new InvalidOperationException("manual_work_task_unbound");
        return result;
    }

    private static async ValueTask<ScheduledBusinessResult> ExecuteAsync(IManualWorkHandler handler,
        ManualInvocation invocation, CancellationToken cancellation)
    {
        var wire = new ManualWorkInvocation
        {
            Format = "nexus.manual.work-invocation", Version = 1,
            Invocation = ScheduledInvocationWire.ToWire(invocation.Invocation), TaskRevision = invocation.TaskRevision
        };
        var result = await handler.ExecuteManualAsync(wire, cancellation).ConfigureAwait(false)
            ?? throw new System.Text.Json.JsonException("manual_work_result_missing");
        return ScheduleRegistrationPort.Source.ReadResult(invocation.Invocation, result);
    }
}
