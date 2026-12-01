using System.Collections.Immutable;

namespace NexusPipeline.Core.Automation;

public sealed record AutomationReorder(long ExpectedCatalogRevision, AutomationDefinitionKind Kind, ImmutableArray<Guid> Ids)
{
    public void Validate()
    {
        if (ExpectedCatalogRevision is < 0 or > 9007199254740991 ||
            Kind is not (AutomationDefinitionKind.Script or AutomationDefinitionKind.User or AutomationDefinitionKind.Queue) ||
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
