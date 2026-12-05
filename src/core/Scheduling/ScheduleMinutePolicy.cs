using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Notifications;

namespace NexusPipeline.Core.Scheduling;

public sealed record ScheduleMinuteWatermark(long Revision, long? HighestUtcMinute);
public sealed record ScheduledOccurrenceProposal(Guid OccurrenceId, Guid RunId, Guid StartOperationId, Guid ScheduleId,
    long ScheduleRevision, Guid QueueId, long QueueRevision, long CatalogRevision, DateOnly LocalDate, int LocalMinute,
    string TimeZoneId, long TriggerUtcMinute);
public sealed record ScheduleMinuteScan(long ExpectedWatermarkRevision, long CatalogRevision, long HighestUtcMinute,
    ImmutableArray<ScheduledOccurrenceProposal> Occurrences);
public sealed record ScheduledMaintenanceBlocker(Guid ScheduleId, Guid QueueId, DateTimeOffset TriggerUtc);
public sealed record ScheduleDiagnostic(Guid ScheduleId, string ReasonCode);
public sealed record AccountNextRun(Guid UserId, Guid QueueId, DateTimeOffset NextRunAt);

public static class ScheduleMinutePolicy
{
    public static IReadOnlyList<AccountNextRun> NextForUsers(AutomationCatalog catalog, DateTimeOffset now)
    {
        AutomationCatalogPolicy.Validate(catalog); RequireNow(now);
        var users = catalog.Users.ToDictionary(item => item.Id);
        var participants = catalog.Bindings.Select(binding => AutomationBindingPolicy.Resolve(users[binding.UserId], binding))
            .Where(binding => binding.IsEnabled && binding.RunDays != 0).GroupBy(binding => binding.ScriptId)
            .ToDictionary(group => group.Key, group => group.Select(binding => binding.UserId).Distinct().ToArray());
        var queueUsers = catalog.Queues.Where(queue => queue.ScheduleEnabled).ToDictionary(queue => queue.Id,
            queue => queue.ScriptIds.Where(participants.ContainsKey).SelectMany(script => participants[script]).Distinct().ToArray());
        var result = new Dictionary<Guid, AccountNextRun>();
        foreach (var schedule in catalog.Schedules.Where(item => item.IsEnabled && queueUsers.ContainsKey(item.QueueId)))
        {
            var zone = TryTimeZone(schedule.TimeZoneId);
            if (zone is null) continue;
            var next = NextLocalMinute(now, zone, schedule.LocalMinute, schedule.Weekdays);
            if (next is null) continue;
            foreach (var user in queueUsers[schedule.QueueId])
                if (!result.TryGetValue(user, out var prior) || next < prior.NextRunAt || next == prior.NextRunAt &&
                    StringComparer.Ordinal.Compare(schedule.QueueId.ToString("D"), prior.QueueId.ToString("D")) < 0)
                    result[user] = new(user, schedule.QueueId, next.Value);
        }
        return result.Values.OrderBy(item => item.UserId).ToArray();
    }

    public static DateTimeOffset? NextOccurrence(AutomationCatalog catalog, DateTimeOffset after)
    {
        AutomationCatalogPolicy.Validate(catalog); RequireNow(after);
        var queues = catalog.Queues.Where(queue => queue.ScheduleEnabled && !queue.ScriptIds.IsEmpty).Select(queue => queue.Id).ToHashSet();
        return catalog.Schedules.Where(schedule => schedule.IsEnabled && queues.Contains(schedule.QueueId))
            .Select(schedule => NextLocalMinute(after, TryTimeZone(schedule.TimeZoneId), schedule.LocalMinute, schedule.Weekdays)).Min();
    }

    public static DateTimeOffset? NextLocalMinute(DateTimeOffset after, TimeZoneInfo? zone,
        int minute, IReadOnlyCollection<int> weekdays)
    {
        if (zone is null || weekdays.Count == 0) return null;
        var date = TimeZoneInfo.ConvertTime(after, zone).Date;
        // A weekly slot can be skipped by a spring-forward transition.
        for (var day = 0; day <= 14; day++)
        {
            var local = DateTime.SpecifyKind(date.AddDays(day).AddMinutes(minute), DateTimeKind.Unspecified);
            if (!weekdays.Contains((int)local.DayOfWeek) || zone.IsInvalidTime(local)) continue;
            var offsets = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local) : [zone.GetUtcOffset(local)];
            var candidate = offsets.Select(offset => new DateTimeOffset(local, offset).ToUniversalTime())
                .Where(value => value > after).Select(value => (DateTimeOffset?)value).Min();
            if (candidate is not null) return candidate;
        }
        return null;
    }

    public static DateTimeOffset LocalDayStart(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
    public static ScheduleMinuteScan Scan(Guid instanceId, AutomationCatalog catalog, ScheduleMinuteWatermark watermark, DateTimeOffset now,
        Action<ScheduleDiagnostic>? report)
    {
        ArgumentNullException.ThrowIfNull(catalog); ArgumentNullException.ThrowIfNull(watermark);
        AutomationCatalogPolicy.Validate(catalog);
        RequireNow(now);
        if (instanceId == Guid.Empty || watermark.Revision < 0 || watermark.HighestUtcMinute is < 0)
            throw new ArgumentException("schedule_scan_identity_invalid");
        var minute = UtcMinute(now);
        var highest = Math.Max(minute, watermark.HighestUtcMinute ?? minute);
        if (watermark.HighestUtcMinute >= minute)
            return new(watermark.Revision, catalog.Revision, highest, []);
        var queues = catalog.Queues.ToDictionary(queue => queue.Id);
        var candidates = ImmutableArray.CreateBuilder<ScheduledOccurrenceProposal>();
        var dueQueues = new HashSet<Guid>();
        foreach (var schedule in catalog.Schedules.OrderBy(item => item.Id.ToString("D"), StringComparer.Ordinal))
        {
            if (!schedule.IsEnabled || !queues[schedule.QueueId].ScheduleEnabled || queues[schedule.QueueId].ScriptIds.IsEmpty) continue;
            var zone = TryTimeZone(schedule.TimeZoneId);
            if (zone is null) { report?.Invoke(new(schedule.Id, "schedule_time_zone_unavailable")); continue; }
            var local = TimeZoneInfo.ConvertTime(FromUtcMinute(minute), zone);
            if (local.Hour * 60 + local.Minute != schedule.LocalMinute || !schedule.Weekdays.Contains((int)local.DayOfWeek)) continue;
            var date = DateOnly.FromDateTime(local.DateTime);
            if (!dueQueues.Add(schedule.QueueId)) continue;
            var key = schedule.QueueId.ToString("D") + "/" + schedule.TimeZoneId + "/" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "/" +
                schedule.LocalMinute.ToString(CultureInfo.InvariantCulture);
            candidates.Add(new(Id(instanceId, key, "occurrence"), Id(instanceId, key, "run"), Id(instanceId, key, "start"),
                schedule.Id, schedule.Revision, schedule.QueueId, queues[schedule.QueueId].Revision, catalog.Revision, date,
                schedule.LocalMinute, schedule.TimeZoneId, minute));
        }
        // A scan considers only this minute. An old checkpoint never creates work for missed minutes.
        return new(watermark.Revision, catalog.Revision, highest, candidates.ToImmutable());
    }

    public static ScheduledMaintenanceBlocker? Upcoming(AutomationCatalog catalog, DateTimeOffset now, TimeSpan horizon)
    {
        ArgumentNullException.ThrowIfNull(catalog); AutomationCatalogPolicy.Validate(catalog); RequireNow(now);
        if (horizon < TimeSpan.Zero || horizon > TimeSpan.FromDays(1)) throw new ArgumentOutOfRangeException(nameof(horizon));
        var queues = catalog.Queues.ToDictionary(queue => queue.Id);
        var schedules = catalog.Schedules.Where(schedule => schedule.IsEnabled && queues[schedule.QueueId].ScheduleEnabled && !queues[schedule.QueueId].ScriptIds.IsEmpty)
            .Select(schedule => (Schedule: schedule, Zone: TryTimeZone(schedule.TimeZoneId))).Where(item => item.Zone is not null)
            .OrderBy(item => item.Schedule.Id.ToString("D"), StringComparer.Ordinal).ToArray();
        var end = UtcMinute(now + horizon);
        for (var minute = UtcMinute(now); minute <= end; minute++)
        {
            foreach (var (schedule, zone) in schedules)
            {
                var local = TimeZoneInfo.ConvertTime(FromUtcMinute(minute), zone!);
                if (local.Hour * 60 + local.Minute == schedule.LocalMinute && schedule.Weekdays.Contains((int)local.DayOfWeek))
                    return new(schedule.Id, schedule.QueueId, FromUtcMinute(minute));
            }
        }
        return null;
    }

    public static IReadOnlyList<ScheduledProviderOccurrence> ProviderOccurrences(Guid instanceId,
        ObservedWorkPlans observed, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(observed); RequireNow(now); WorkPlanPolicy.Validate(observed.Plans);
        if (instanceId == Guid.Empty) throw new ArgumentException("scheduled_provider_instance_invalid");
        return observed.Entry.Use<IReadOnlyList<ScheduledProviderOccurrence>>(() =>
        {
            var result = new List<ScheduledProviderOccurrence>(); var minute = UtcMinute(now);
            foreach (var task in observed.Plans.Tasks)
            {
                if (!task.IsEnabled) continue;
                var local = TimeZoneInfo.ConvertTime(FromUtcMinute(minute), TimeZoneInfo.FindSystemTimeZoneById(task.TimeZoneId));
                if (local.Hour * 60 + local.Minute != task.LocalMinute || !task.Weekdays.Contains((int)local.DayOfWeek)) continue;
                result.Add(DeriveProviderOccurrence(instanceId, observed.Entry.ExtensionId, observed.Entry.ProviderId,
                    observed.Plans.Revision, task, now));
            }
            return result.AsReadOnly();
        });
    }

    public static ScheduledProviderOccurrence DeriveProviderOccurrence(Guid instanceId, string extensionId, string providerId,
        long plansRevision, WorkTaskPlan task, DateTimeOffset observedAtUtc)
    {
        RequireNow(observedAtUtc); Extensions.ExtensionIdentifiers.Require(extensionId); Extensions.ExtensionIdentifiers.Require(providerId);
        WorkPlanPolicy.Validate(new(plansRevision, [task]));
        if (instanceId == Guid.Empty || !task.IsEnabled) throw new ArgumentException("scheduled_provider_occurrence_invalid");
        var minute = UtcMinute(observedAtUtc);
        var local = TimeZoneInfo.ConvertTime(FromUtcMinute(minute), TimeZoneInfo.FindSystemTimeZoneById(task.TimeZoneId));
        if (local.Hour * 60 + local.Minute != task.LocalMinute || !task.Weekdays.Contains((int)local.DayOfWeek))
            throw new ArgumentException("scheduled_provider_not_due");
        var date = DateOnly.FromDateTime(local.DateTime);
        var key = extensionId + "/" + providerId + "/" + task.TaskId.ToString("D") + "/" +
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "/" + task.LocalMinute.ToString(CultureInfo.InvariantCulture);
        return new(new FrozenScheduledInvocation(instanceId, Id(instanceId, key, "provider-occurrence"),
            Id(instanceId, key, "provider-run"), Id(instanceId, key, "provider-attempt-1"), task.TaskId,
            Id(instanceId, key, "provider-notification"), observedAtUtc.AddSeconds(task.TimeoutSeconds), task.NotificationTaskIds),
            task, plansRevision, minute, date);
    }

    private static Guid Id(Guid instance, string key, string domain) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("nexus.schedule/1/" + domain + "/" + instance.ToString("D") + "/" + key)).AsSpan(0, 16), bigEndian: true);
    private static TimeZoneInfo? TryTimeZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }
    private static long UtcMinute(DateTimeOffset value) => value.ToUnixTimeSeconds() / 60;
    private static DateTimeOffset FromUtcMinute(long value) => DateTimeOffset.FromUnixTimeSeconds(checked(value * 60));
    private static void RequireNow(DateTimeOffset value)
    {
        if (value.Offset != TimeSpan.Zero || value < DateTimeOffset.UnixEpoch)
            throw new ArgumentException("schedule_clock_invalid");
    }
}

public sealed record WorkTaskPlan(Guid TaskId, long Revision, bool IsEnabled, string TimeZoneId,
    ImmutableArray<int> Weekdays, int LocalMinute, int TimeoutSeconds, ImmutableArray<Guid> NotificationTaskIds, Guid? OwnerTaskId);
public sealed record ScheduledWorkPlans(long Revision, ImmutableArray<WorkTaskPlan> Tasks);

public interface IWorkPlanSource : IScheduledWorkSource
{
    ValueTask<ScheduledWorkPlans> ReadPlansAsync(CancellationToken cancellation);
    ValueTask<ScheduledBusinessResult> ExecutePlannedAsync(PlannedScheduledInvocation invocation, CancellationToken cancellation);
}

public static class WorkPlanPolicy
{
    public static void Validate(ScheduledWorkPlans plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        if (plans.Revision is < 0 or > 9007199254740991 || plans.Tasks.IsDefault || plans.Tasks.Length > 4096 ||
            plans.Tasks.Any(task => task is null) || plans.Tasks.Select(task => task.TaskId).Distinct().Count() != plans.Tasks.Length)
            throw new ArgumentException("scheduled_work_plans_invalid");
        foreach (var task in plans.Tasks)
        {
            if (task.TaskId == Guid.Empty || task.OwnerTaskId == Guid.Empty || task.Revision is < 1 or > 9007199254740991 || plans.Revision < task.Revision ||
                task.TimeZoneId is null || task.TimeZoneId.Length is < 1 or > 128 || task.TimeZoneId.Contains('\0') ||
                task.Weekdays.IsDefaultOrEmpty || task.Weekdays.Length > 7 || task.Weekdays.Any(day => day is < 0 or > 6) ||
                task.Weekdays.Distinct().Count() != task.Weekdays.Length || task.LocalMinute is < 0 or > 1439 ||
                task.TimeoutSeconds is < 1 or > 604800) throw new ArgumentException("scheduled_work_plan_invalid");
            _ = TimeZoneInfo.FindSystemTimeZoneById(task.TimeZoneId);
            NotificationRoutingPolicy.RequireSelection(task.NotificationTaskIds);
        }
    }
}

public static class WorkNextPolicy
{
    public static DateTimeOffset? Find(WorkTaskPlan task, DateTimeOffset afterUtc, Func<DateOnly, int, bool> wasAccepted)
    {
        ArgumentNullException.ThrowIfNull(wasAccepted);
        WorkPlanPolicy.Validate(new(task.Revision, [task]));
        if (afterUtc.Offset != TimeSpan.Zero || afterUtc <= DateTimeOffset.UnixEpoch) throw new ArgumentException("work_clock_invalid");
        if (!task.IsEnabled) return null;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(task.TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(afterUtc, zone).DateTime);
        DateTimeOffset? next = null;
        for (var offset = 0; offset <= 7; offset++)
        {
            var date = today.AddDays(offset);
            if (!task.Weekdays.Contains((int)date.DayOfWeek) || wasAccepted(date, task.LocalMinute)) continue;
            var local = date.ToDateTime(new TimeOnly(task.LocalMinute / 60, task.LocalMinute % 60));
            if (zone.IsInvalidTime(local)) continue;
            var offsets = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local) : [zone.GetUtcOffset(local)];
            foreach (var utcOffset in offsets)
            {
                var candidate = new DateTimeOffset(local, utcOffset).ToUniversalTime();
                if (candidate > afterUtc && (next is null || candidate < next)) next = candidate;
            }
        }
        return next;
    }
}
