using System.Collections.Immutable;

namespace NexusPipeline.Core.Automation;

public static class AutomationEdits
{
    public static AutomationCatalog Apply(AutomationCatalog current, AutomationChanges changes)
    {
        AutomationCatalogPolicy.Validate(current);
        if (changes.ExpectedCatalogRevision != current.Revision) throw new AutomationConflictException();
        if (changes.Removed.IsDefault || changes.Removed.Length > 4096 ||
            changes.Removed.Any(item => item is null || !Enum.IsDefined(item.Kind) || item.Id == Guid.Empty || item.ExpectedRevision < 1) ||
            changes.Removed.Select(item => (item.Kind, item.Id)).Distinct().Count() != changes.Removed.Length)
            throw new AutomationDefinitionException("automation_removal_invalid");
        var roots = Merge(current.Roots, changes.Roots, changes.Removed, AutomationDefinitionKind.Root,
            value => value.Id, value => value.Revision, (value, revision) => value with { Revision = revision });
        VerifyScriptIdentity(current.Scripts, changes.Scripts);
        var scripts = Merge(current.Scripts, changes.Scripts, changes.Removed, AutomationDefinitionKind.Script,
            value => value.Id, value => value.Revision, (value, revision) => value with { Revision = revision });
        var users = Merge(current.Users, changes.Users, changes.Removed, AutomationDefinitionKind.User,
            value => value.Id, value => value.Revision, (value, revision) => value with { Revision = revision });
        if (changes.Bindings.IsDefault) throw new AutomationDefinitionException("automation_changes_limit");
        var priorBindings = current.Bindings.ToDictionary(value => value.Id);
        if (changes.Bindings.Any(value => value is not null && priorBindings.TryGetValue(value.Id, out var prior) &&
            (value.UserId != prior.UserId || value.ScriptId != prior.ScriptId)))
            throw new AutomationDefinitionException("automation_binding_identity_changed");
        var bindings = Merge(current.Bindings, changes.Bindings, changes.Removed, AutomationDefinitionKind.Binding,
            value => value.Id, value => value.Revision, (value, revision) => value with { Revision = revision });
        var queues = Merge(current.Queues, changes.Queues, changes.Removed, AutomationDefinitionKind.Queue,
            value => value.Id, value => value.Revision, (value, revision) => value with { Revision = revision });
        var schedules = Merge(current.Schedules, changes.Schedules, changes.Removed, AutomationDefinitionKind.Schedule,
            value => value.Id, value => value.Revision, (value, revision) => value with { Revision = revision });
        var deletedUsers = Removed(changes, AutomationDefinitionKind.User);
        var deletedScripts = Removed(changes, AutomationDefinitionKind.Script);
        if (changes.Bindings.Any(value => deletedUsers.Contains(value.UserId) || deletedScripts.Contains(value.ScriptId)))
            throw new AutomationDefinitionException("automation_deletion_reference_conflict");
        bindings = bindings.Where(value => !deletedUsers.Contains(value.UserId) && !deletedScripts.Contains(value.ScriptId)).ToImmutableArray();
        var priorQueues = current.Queues.ToDictionary(value => value.Id);
        queues = queues.Select(queue => RemoveDeadItems(queue, deletedScripts, priorQueues)).OrderBy(queue => queue.Order).ThenBy(queue => queue.Id).ToImmutableArray();
        var deletedQueues = Removed(changes, AutomationDefinitionKind.Queue);
        if (changes.Schedules.Any(value => deletedQueues.Contains(value.QueueId)))
            throw new AutomationDefinitionException("automation_deletion_reference_conflict");
        schedules = schedules.Where(value => !deletedQueues.Contains(value.QueueId)).ToImmutableArray();
        var next = new AutomationCatalog(checked(current.Revision + 1), roots, scripts, users, bindings, queues, schedules);
        next = ApplyEmulators(current, next, changes);
        AutomationCatalogPolicy.Validate(next);
        RequireQueueRunModes(current, next, priorQueues);
        return next;
    }

    private static AutomationCatalog ApplyEmulators(AutomationCatalog current, AutomationCatalog next, AutomationChanges changes)
    {
        var groups = Merge(current.EmulatorGroups, changes.EmulatorGroups, changes.Removed, AutomationDefinitionKind.EmulatorGroup,
            value => value.Id, value => value.Revision, (value, revision) => value with { Revision = revision }).ToList();
        var instances = Merge(current.EmulatorInstances, changes.EmulatorInstances, changes.Removed, AutomationDefinitionKind.EmulatorInstance,
            value => value.Id, value => value.Revision, (value, revision) => value with { Revision = revision }).ToList();
        var removedGroups = Removed(changes, AutomationDefinitionKind.EmulatorGroup);
        var removedInstances = Removed(changes, AutomationDefinitionKind.EmulatorInstance);
        removedInstances.UnionWith(current.EmulatorInstances.Where(value => removedGroups.Contains(value.GroupId)).Select(value => value.Id));
        if (changes.EmulatorInstances.Any(value => removedGroups.Contains(value.GroupId) || removedInstances.Contains(value.Id)))
            throw new AutomationDefinitionException("automation_deletion_reference_conflict");
        var references = next.Scripts.Where(value => value.Target?.Android is { } android && removedInstances.Contains(android.EmulatorInstanceId))
            .Select(value => new EmulatorScriptReference(value.Id, value.Name)).ToImmutableArray();
        if (!references.IsEmpty) throw new EmulatorInUseException(references);
        instances.RemoveAll(value => removedInstances.Contains(value.Id));
        var removedKeys = current.RemovedEmulatorKeys.ToHashSet(StringComparer.Ordinal);
        removedKeys.UnionWith(current.EmulatorInstances.Where(value => removedInstances.Contains(value.Id))
            .Select(value => EmulatorCatalogPolicy.DiscoveryKey(value.Identification)).OfType<string>());
        MergeDiscovered(groups, instances, removedKeys, changes);
        return next with { EmulatorGroups = groups.OrderBy(value => value.Order).ThenBy(value => value.Id).ToImmutableArray(),
            EmulatorInstances = instances.OrderBy(value => value.GroupId).ThenBy(value => value.Order).ThenBy(value => value.Id).ToImmutableArray(),
            RemovedEmulatorKeys = removedKeys.Order(StringComparer.Ordinal).ToImmutableArray() };
    }

    private static void MergeDiscovered(List<EmulatorGroup> groups, List<ManagedEmulatorInstance> instances, HashSet<string> removed,
        AutomationChanges changes)
    {
        if (changes.MergeEmulators.IsDefault || changes.MergeEmulators.Length > 4096)
            throw new AutomationDefinitionException("automation_changes_limit");
        var existing = instances.Where(value => value.Identification?.TargetId is not null)
            .ToLookup(value => EmulatorCatalogPolicy.DiscoveryKey(value.Identification), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in changes.MergeEmulators)
        {
            if (candidate is null || candidate.Vendor == EmulatorVendor.Adb || !Enum.IsDefined(candidate.Vendor) ||
                !EmulatorCatalogPolicy.ValidIdentification(candidate.Vendor, candidate.Identification))
                throw new AutomationDefinitionException("emulator_discovery_candidate_invalid");
            var key = EmulatorCatalogPolicy.DiscoveryKey(candidate.Identification)!;
            if (!seen.Add(key) || removed.Contains(key) && !changes.RestoreRemovedEmulators) continue;
            var group = groups.FirstOrDefault(value => value.Vendor == candidate.Vendor);
            if (group is null)
            {
                var name = candidate.Vendor switch { EmulatorVendor.Mumu => "MuMu", EmulatorVendor.LdPlayer => "LDPlayer", _ => "BlueStacks" };
                group = new(Guid.NewGuid(), 1, candidate.Vendor, name, "", groups.Select(value => value.Order).DefaultIfEmpty(-1).Max() + 1);
                groups.Add(group);
            }
            var prior = existing[key].FirstOrDefault();
            if (prior is null)
            {
                var order = instances.Where(value => value.GroupId == group.Id).Select(value => value.Order).DefaultIfEmpty(-1).Max() + 1;
                instances.Add(new(Guid.NewGuid(), group.Id, 1, candidate.DisplayName, "", order, candidate.Identification));
            }
            else if (prior.GroupId == group.Id && prior.Identification.Generation == candidate.Identification.Generation &&
                prior.Identification != candidate.Identification && !changes.EmulatorInstances.Any(value => value.Id == prior.Id))
            {
                instances[instances.IndexOf(prior)] = prior with { Identification = candidate.Identification, Revision = checked(prior.Revision + 1) };
            }
            removed.Remove(key);
        }
    }

    private static void RequireQueueRunModes(AutomationCatalog current, AutomationCatalog next,
        Dictionary<Guid, AutomationQueue> priorQueues)
    {
        var longRunning = next.Scripts.Where(script => script.Limits.StallTimeoutSeconds == 0).Select(script => script.Id).ToHashSet();
        var priorLongRunning = current.Scripts.Where(script => script.Limits.StallTimeoutSeconds == 0).Select(script => script.Id).ToHashSet();
        foreach (var queue in next.Queues)
        {
            if (!AutomationCatalogPolicy.HasMixedRunModes(queue, longRunning.Contains)) continue;
            if (priorQueues.GetValueOrDefault(queue.Id) != queue ||
                queue.ScriptIds.Any(id => longRunning.Contains(id) != priorLongRunning.Contains(id)))
                throw new AutomationDefinitionException(AutomationCatalogPolicy.MixedQueueRunModes);
        }
    }

    private static void VerifyScriptIdentity(ImmutableArray<AutomationScript> current, ImmutableArray<AutomationScript> saved)
    {
        if (saved.IsDefault) throw new AutomationDefinitionException("automation_changes_limit");
        var prior = current.ToDictionary(value => value.Id);
        if (saved.Any(value => value is not null && prior.TryGetValue(value.Id, out var original) &&
            (value.Kind != original.Kind || value.ExtensionId != original.ExtensionId)))
            throw new AutomationDefinitionException("automation_script_identity_changed");
    }

    private static AutomationQueue RemoveDeadItems(AutomationQueue queue, HashSet<Guid> deletedScripts, Dictionary<Guid, AutomationQueue> prior)
    {
        if (queue.ScriptIds.IsDefault) throw new AutomationDefinitionException("automation_queue_invalid");
        var remaining = queue.ScriptIds.Where(id => !deletedScripts.Contains(id)).ToImmutableArray();
        if (remaining.Length == queue.ScriptIds.Length) return queue;
        var dependencies = queue.SuccessDependencies.Where(item => !deletedScripts.Contains(item.ScriptId))
            .Select(item => item with { RequiredScriptIds = item.RequiredScriptIds.Where(id => !deletedScripts.Contains(id)).ToImmutableArray() })
            .Where(item => !item.RequiredScriptIds.IsEmpty).ToImmutableArray();
        return queue with { ScriptIds = remaining, SuccessDependencies = dependencies, Revision = prior.TryGetValue(queue.Id, out var old) ? checked(old.Revision + 1) : 1 };
    }

    private static HashSet<Guid> Removed(AutomationChanges changes, AutomationDefinitionKind kind) =>
        changes.Removed.Where(value => value.Kind == kind).Select(value => value.Id).ToHashSet();

    private static ImmutableArray<T> Merge<T>(ImmutableArray<T> current, ImmutableArray<T> saved,
        ImmutableArray<RemoveAutomationDefinition> removed, AutomationDefinitionKind kind,
        Func<T, Guid> id, Func<T, long> revision, Func<T, long, T> advance)
    {
        if (saved.IsDefault || saved.Length > 4096) throw new AutomationDefinitionException("automation_changes_limit");
        var next = current.ToDictionary(id);
        var seen = new HashSet<Guid>();
        foreach (var value in saved)
        {
            if (value is null || id(value) == Guid.Empty || !seen.Add(id(value)))
                throw new AutomationDefinitionException("automation_changes_identity_invalid");
            var expected = next.TryGetValue(id(value), out var prior) ? revision(prior) : 0;
            if (revision(value) != expected) throw new AutomationConflictException();
            next[id(value)] = advance(value, checked(expected + 1));
        }
        foreach (var deletion in removed.Where(value => value.Kind == kind))
        {
            if (seen.Contains(deletion.Id)) throw new AutomationDefinitionException("automation_save_and_remove_conflict");
            if (!next.TryGetValue(deletion.Id, out var value) || revision(value) != deletion.ExpectedRevision)
                throw new AutomationConflictException();
            next.Remove(deletion.Id);
        }
        return next.Values.OrderBy(id).ToImmutableArray();
    }
}

public enum AutomationImportState { Accepted, Published, Cancelled, Quarantined }
public sealed record AutomationImportResult(Guid OperationId, Guid? JournalId, AutomationImportState State,
    long? CatalogRevision, string ReasonCode, bool IsNew);

public sealed record AutomationReorder(long ExpectedCatalogRevision, AutomationDefinitionKind Kind, ImmutableArray<Guid> Ids)
{
    public Guid? GroupId { get; init; }

    public void Validate()
    {
        if (ExpectedCatalogRevision is < 0 or > 9007199254740991 ||
            Kind is not (AutomationDefinitionKind.Script or AutomationDefinitionKind.User or AutomationDefinitionKind.Queue or
                AutomationDefinitionKind.EmulatorGroup or AutomationDefinitionKind.EmulatorInstance) ||
            (Kind == AutomationDefinitionKind.EmulatorInstance) != GroupId.HasValue || GroupId == Guid.Empty ||
            Ids.IsDefaultOrEmpty || Ids.Length > 4096 || Ids.Contains(Guid.Empty) || Ids.ToHashSet().Count != Ids.Length)
            throw new AutomationDefinitionException("automation_reorder_invalid");
    }

    public AutomationCatalog Apply(AutomationCatalog catalog)
    {
        Validate();
        if (catalog.Revision != ExpectedCatalogRevision) throw new AutomationConflictException();
        var revision = Advance(catalog.Revision);
        return Kind switch
        {
            AutomationDefinitionKind.Script => catalog with { Revision = revision, Scripts = Order(catalog.Scripts,
                value => value.Id, (value, order) => value with { Order = order, Revision = Advance(value.Revision) }) },
            AutomationDefinitionKind.User => catalog with { Revision = revision, Users = Order(catalog.Users,
                value => value.Id, (value, order) => value with { Order = order, Revision = Advance(value.Revision) }) },
            AutomationDefinitionKind.Queue => catalog with { Revision = revision, Queues = Order(catalog.Queues,
                value => value.Id, (value, order) => value with { Order = order, Revision = Advance(value.Revision) }) },
            AutomationDefinitionKind.EmulatorGroup => catalog with { Revision = revision, EmulatorGroups = Order(catalog.EmulatorGroups,
                value => value.Id, (value, order) => value with { Order = order, Revision = Advance(value.Revision) }) },
            AutomationDefinitionKind.EmulatorInstance => catalog with { Revision = revision,
                EmulatorInstances = catalog.EmulatorInstances.Where(value => value.GroupId != GroupId).Concat(
                    Order(catalog.EmulatorInstances.Where(value => value.GroupId == GroupId).ToImmutableArray(),
                        value => value.Id, (value, order) => value with { Order = order, Revision = Advance(value.Revision) }))
                    .OrderBy(value => value.GroupId).ThenBy(value => value.Order).ToImmutableArray() },
            _ => throw new AutomationDefinitionException("automation_reorder_invalid")
        };
    }

    private ImmutableArray<T> Order<T>(ImmutableArray<T> current, Func<T, Guid> id, Func<T, int, T> advance)
    {
        var prior = current.ToDictionary(id);
        if (prior.Count != Ids.Length || !Ids.All(prior.ContainsKey))
            throw new AutomationDefinitionException("automation_reorder_members_invalid");
        return Ids.Select((value, order) => advance(prior[value], order)).ToImmutableArray();
    }

    private static long Advance(long revision) => revision < 9007199254740991 ? revision + 1 :
        throw new AutomationDefinitionException("automation_reorder_revision_invalid");
}
