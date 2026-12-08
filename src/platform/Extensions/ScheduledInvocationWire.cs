using System.Globalization;
using System.Collections.Immutable;
using NexusPipeline.Platform.Serialization;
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

    internal static FrozenScheduledInvocation FromWire(ScheduledInvocation invocation)
    {
        if (invocation is null || invocation.Format != "nexus.schedule.invocation" || invocation.Version != 1 ||
            !Guid.TryParseExact(invocation.InstanceId, "D", out var instance) ||
            !Guid.TryParseExact(invocation.OccurrenceId, "D", out var occurrence) ||
            !Guid.TryParseExact(invocation.RunId, "D", out var run) || !Guid.TryParseExact(invocation.AttemptId, "D", out var attempt) ||
            !Guid.TryParseExact(invocation.SubjectId, "D", out var subject) ||
            !Guid.TryParseExact(invocation.NotificationOperationId, "D", out var operation) ||
            !DateTimeOffset.TryParseExact(invocation.DeadlineUtc, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var deadline) || invocation.DeadlineUtc is not { Length: >= 20 })
            throw ControlRequestJson.Invalid();
        return new(instance, occurrence, run, attempt, subject, operation, deadline, ReadIds(invocation.NotificationTaskIds, 99));
    }

    internal static ImmutableArray<Guid> ReadIds(IReadOnlyList<string> values, int maximum)
    {
        if (values is null || values.Count > maximum) throw ControlRequestJson.Invalid();
        var ids = ImmutableArray.CreateBuilder<Guid>(values.Count);
        var seen = new HashSet<Guid>();
        foreach (var value in values)
        {
            if (!Guid.TryParseExact(value, "D", out var id) || !seen.Add(id))
                throw ControlRequestJson.Invalid();
            ids.Add(id);
        }
        return ids.MoveToImmutable();
    }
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
