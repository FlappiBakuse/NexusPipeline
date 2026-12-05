using System.Globalization;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.Scheduling;
using NexusPipeline.Extensibility.Secrets;

namespace NexusPipeline.Platform.Extensions;

internal static class ScheduledInvocationWire
{
    internal static ScheduledInvocation ToWire(FrozenScheduledInvocation invocation) => new()
    {
        Format = "nexus.schedule.invocation", Version = 1, InstanceId = invocation.InstanceId.ToString("D"),
        OccurrenceId = invocation.OccurrenceId.ToString("D"), RunId = invocation.RunId.ToString("D"), AttemptId = invocation.AttemptId.ToString("D"),
        SubjectId = invocation.SubjectId.ToString("D"), NotificationOperationId = invocation.NotificationOperationId.ToString("D"),
        DeadlineUtc = invocation.DeadlineUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
        NotificationTaskIds = Array.AsReadOnly(invocation.NotificationTaskIds.Select(id => id.ToString("D")).ToArray())
    };

    internal static FrozenScheduledInvocation FromWire(ScheduledInvocation invocation) => new(Guid.Parse(invocation.InstanceId),
        Guid.Parse(invocation.OccurrenceId), Guid.Parse(invocation.RunId), Guid.Parse(invocation.AttemptId), Guid.Parse(invocation.SubjectId),
        Guid.Parse(invocation.NotificationOperationId), DateTimeOffset.Parse(invocation.DeadlineUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        invocation.NotificationTaskIds.Select(Guid.Parse).ToArray());
}

internal sealed class WorkIdentityProjector(IManualWorkHandler handler)
{
    internal string? Version { get; } = handler.IdentityVersion;
    internal bool CanRotate(string field, SecretValue before, SecretValue after)
    {
        SecretDraft? first = null, second = null;
        try
        {
            before.Use(value => first = new(value)); after.Use(value => second = new(value));
            return handler.CanRotateIdentity(field, first!, second!);
        }
        finally { first?.Dispose(); second?.Dispose(); }
    }
    internal SecretValue Project(string field, SecretValue material)
    {
        SecretDraft? draft = null;
        material.Use(value => draft = new(value));
        using var source = draft ?? throw new IOException("work_identity_material_missing");
        using var projected = handler.ProjectIdentity(field, source) ?? throw new IOException("work_identity_missing");
        SecretValue? result = null;
        projected.Use(value =>
        {
            if (value.Length is < 1 or > 16384 || value.IsWhiteSpace() || value.Contains('\0')) throw new IOException("work_identity_invalid");
            result = new(value);
        });
        return result ?? throw new IOException("work_identity_missing");
    }
}
