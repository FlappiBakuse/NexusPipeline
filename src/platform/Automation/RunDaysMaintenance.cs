using NexusPipeline.Platform.Composition;
using System.Collections.Immutable;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

internal sealed class RunDaysMaintenance(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, TimeProvider clock)
{
    private bool _observed;
    private DateOnly? _lastObservedDay;
    private long _workRevision = -1;
    private bool _hasWork;
    internal Task? ConflictReleased { get; private set; }

    internal DateTimeOffset? NextDue(DateTimeOffset now)
    {
        if (!HasWork()) return null;
        var zone = clock.LocalTimeZone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var last = _lastObservedDay is { } observed && observed > today ? observed : today;
        return ScheduleMinutePolicy.LocalDayStart(last.AddDays(1), zone);
    }

    internal void Tick()
    {
        lease.VerifyHeld(instance);
        ConflictReleased = null;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), clock.LocalTimeZone).DateTime);
        if (_lastObservedDay is { } observed && today <= observed) return;
        if (!HasWork())
        {
            _observed = true;
            _lastObservedDay = today;
            return;
        }
        var admission = resources.TryAcquire(Guid.NewGuid(), [new("automation:definitions", ResourceClaimMode.Mutation)]);
        ConflictReleased = admission.ConflictReleased;
        if (admission.Lease is null) return;
        using var held = admission.Lease;
        lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "SELECT local_day FROM main.automation_run_days_state WHERE singleton=1;";
            var prior = command.ExecuteScalar() is long day ? DateOnly.FromDayNumber(checked((int)day)) : (DateOnly?)null;
            if (prior is { } saved && saved >= today) return false;
            // A new host begins at today's date; missed offline days are never caught up.
            if (_observed)
            {
                var snapshot = database.AutomationConfig.Read(connection, transaction);
                var before = snapshot.Catalog;
                var users = before.Users.Select(user => user.BindingOverrides.General is { SyncEnabled: true, RunDays: > 0 } general
                    ? user with { Revision = checked(user.Revision + 1), BindingOverrides = user.BindingOverrides with
                        { General = general with { RunDays = general.RunDays - 1 } } } : user).ToImmutableArray();
                var synchronized = before.Users.Where(user => user.BindingOverrides.General.SyncEnabled).Select(user => user.Id).ToHashSet();
                var bindings = before.Bindings.Select(binding => !synchronized.Contains(binding.UserId) && binding.RunDays > 0
                    ? binding with { Revision = checked(binding.Revision + 1), RunDays = binding.RunDays - 1 } : binding).ToImmutableArray();
                if (!users.SequenceEqual(before.Users) || !bindings.SequenceEqual(before.Bindings))
                    database.AutomationConfig.PrepareInside(connection, transaction, snapshot, before with
                        { Revision = checked(before.Revision + 1), Users = users, Bindings = bindings });
            }
            command.CommandText = "INSERT INTO main.automation_run_days_state VALUES(1,$day) ON CONFLICT(singleton) DO UPDATE SET local_day=$day;";
            command.Parameters.AddWithValue("$day", today.DayNumber); command.ExecuteNonQuery();
            return true;
        }, durable: true));
        _observed = true;
        _lastObservedDay = today;
    }

    private bool HasWork()
    {
        var definitions = new AutomationDefinitionStore(database);
        var revision = definitions.ReadRevision();
        if (revision == _workRevision) return _hasWork;
        var catalog = definitions.Read();
        var synchronized = catalog.Users.Where(user => user.BindingOverrides.General.SyncEnabled).Select(user => user.Id).ToHashSet();
        _hasWork = catalog.Users.Any(user => user.BindingOverrides.General is { SyncEnabled: true, RunDays: > 0 }) ||
            catalog.Bindings.Any(binding => !synchronized.Contains(binding.UserId) && binding.RunDays > 0);
        _workRevision = catalog.Revision;
        return _hasWork;
    }
}
