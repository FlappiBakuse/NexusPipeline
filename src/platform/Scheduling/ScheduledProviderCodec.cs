using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using System.Text.Json.Serialization;
using NexusPipeline.Core.Execution;

namespace NexusPipeline.Platform.Scheduling;

internal sealed class ScheduledProviderCodec(RuntimeInstance instance, ContractReader contracts)
{
    internal BlobReference Persist<T>(T document) => new RuntimePayloadStore(instance, contracts).PersistPlan(Encode(document));
    internal static byte[] Encode<T>(T document)
    {
        using var timing = StartupProfile.Measure("schedule.codec.encode");
        return BoundedJson.Serialize(document, StoredPlanFormat.Options);
    }

    internal T ReadDocument<T>(BlobReference reference)
    {
        if (!StoredPlanFormat.IsReference(reference)) throw Invalid();
        using var held = new RuntimePayloadStore(instance, contracts).OpenVerified(reference);
        var bytes = new byte[checked((int)held.Length)]; held.ReadExactly(bytes);
        using var parsed = StrictJson.Parse(bytes);
        var root = parsed.RootElement;
        var result = StrictJson.DecodeExact<T>(root, StoredPlanFormat.Options) ?? throw Invalid();
        return result;
    }

    internal ScheduledProviderSnapshot Read(BlobReference reference)
    {
        var document = ReadDocument<ScheduledProviderDocument>(reference);
        Require(document);
        return new(document, reference);
    }

    internal void Require(ScheduledProviderDocument document)
    {
        if (document.Format != "nexus.schedule.provider-occurrence" || document.Version != 1 ||
            document.InstanceId != instance.InstanceId || document.ActivationId == Guid.Empty || document.OwnerGeneration == Guid.Empty ||
            document.Invocation is null || document.Task is null || document.Creator is null || document.Creator.Process is null ||
            document.OperationId != document.Invocation.OccurrenceId || document.Invocation.InstanceId != instance.InstanceId ||
            document.TriggerUtcMinute < 0 || document.MinuteOperationId != ScheduleMinuteCodec.OperationId(instance.InstanceId, document.TriggerUtcMinute) ||
            document.PlansRevision < 0 || document.Invocation.SubjectId != document.Task.TaskId ||
            !document.Invocation.NotificationTaskIds.SequenceEqual(document.Task.NotificationTaskIds) ||
            document.InitialConsumedMilliseconds < 0 || document.InitialConsumedMilliseconds > document.Task.TimeoutSeconds * 1000L)
            throw Invalid();
        WorkPlanPolicy.Validate(new(document.PlansRevision, ImmutableArray.Create(document.Task)));
        var plans = ReadDocument<ScheduledWorkPlans>(document.Plans);
        WorkPlanPolicy.Validate(plans);
        if (plans.Revision != document.PlansRevision) throw Invalid();
        var candidate = plans.Tasks.FirstOrDefault(task => task.TaskId == document.Task.TaskId);
        if (candidate is null || !Encode(candidate).AsSpan().SequenceEqual(Encode(document.Task))) throw Invalid();
        var expected = ScheduleMinutePolicy.DeriveProviderOccurrence(instance.InstanceId, document.ExtensionId, document.ProviderId,
            document.PlansRevision, document.Task, document.ObservedAtUtc);
        if (!expected.Invocation.Matches(document.Invocation) || expected.TriggerUtcMinute != document.TriggerUtcMinute ||
            expected.LocalDate != document.LocalDate) throw Invalid();
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(checked(document.TriggerUtcMinute * 60)),
            TimeZoneInfo.FindSystemTimeZoneById(document.Task.TimeZoneId));
        if (!document.Task.IsEnabled || DateOnly.FromDateTime(local.DateTime) != document.LocalDate ||
            local.Hour * 60 + local.Minute != document.Task.LocalMinute || !document.Task.Weekdays.Contains((int)local.DayOfWeek)) throw Invalid();
        JournalWriterPolicy.Require(document.Creator);
        WorkCalendar.Require(document.ObservedAtUtc, document.HostTimeZoneId, document.HostLocalDate);
        if (document.ManualTask is not null) ManualWorkPolicy.RequirePlan(document.ManualTask, document.Task);
        else if (document.Task.OwnerTaskId is not null) throw Invalid();
    }

    internal static IOException Invalid() => new("scheduled_provider_source_unbound");
}

internal sealed record ScheduledProviderDocument(
    [property: JsonRequired] string Format, [property: JsonRequired] int Version,
    [property: JsonRequired] Guid InstanceId, [property: JsonRequired] Guid OperationId,
    [property: JsonRequired] Guid MinuteOperationId, [property: JsonRequired] long TriggerUtcMinute,
    [property: JsonRequired] DateTimeOffset ObservedAtUtc,
    [property: JsonRequired] string ExtensionId, [property: JsonRequired] string ProviderId,
    [property: JsonRequired] Guid ActivationId, [property: JsonRequired] Guid OwnerGeneration,
    [property: JsonRequired] BlobReference Plans, [property: JsonRequired] long PlansRevision,
    [property: JsonRequired] FrozenScheduledInvocation Invocation, [property: JsonRequired] WorkTaskPlan Task,
    [property: JsonRequired] DateOnly LocalDate, [property: JsonRequired] JournalWriter Creator,
    [property: JsonRequired] DateOnly HostLocalDate, [property: JsonRequired] string HostTimeZoneId,
    [property: JsonRequired] long InitialConsumedMilliseconds, [property: JsonRequired] ManualWorkTask? ManualTask);
internal sealed record ScheduledProviderSnapshot(ScheduledProviderDocument Document, BlobReference Reference);
internal sealed record ScheduledProviderBegin(
    [property: JsonRequired] string Format, [property: JsonRequired] int Version,
    [property: JsonRequired] BlobReference Source, [property: JsonRequired] DateTimeOffset ObservedAtUtc,
    [property: JsonRequired] long ConsumedMilliseconds);
internal sealed record ScheduledProviderResult(
    [property: JsonRequired] string Format, [property: JsonRequired] int Version,
    [property: JsonRequired] BlobReference Source, [property: JsonRequired] BlobReference? Begin,
    [property: JsonRequired] string Completion, [property: JsonRequired] ScheduledBusinessResult? Returned,
    [property: JsonRequired] long? FinalConsumedMilliseconds, [property: JsonRequired] DateTimeOffset ObservedAtUtc,
    [property: JsonRequired] bool WallClockRegressed, [property: JsonRequired] string ReasonCode);
internal sealed record ScheduledProviderClose(
    [property: JsonRequired] string Format, [property: JsonRequired] int Version,
    [property: JsonRequired] BlobReference Source, [property: JsonRequired] string ReasonCode);

internal static class WorkCalendar
{
    internal static DateOnly Date(DateTimeOffset observedAt, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(observedAt, zone).DateTime);

    internal static void Require(DateTimeOffset observedAt, string zoneId, DateOnly date)
    {
        if (observedAt.Offset != TimeSpan.Zero || observedAt <= DateTimeOffset.UnixEpoch || zoneId is not { Length: >= 1 and <= 128 } ||
            zoneId.Contains('\0') || Date(observedAt, TimeZoneInfo.FindSystemTimeZoneById(zoneId)) != date)
            throw new IOException("work_calendar_unbound");
    }
}
