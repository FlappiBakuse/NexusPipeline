using NexusPipeline.Platform.Maintenance;
using System.Collections.Immutable;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed class ExtensionWorkHistory(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, PayloadApplyRoots roots)
{
    internal const int MaximumPages = 256;

    internal ImmutableHashSet<int> Completed(BoundExtensionWork origin, Guid? previous, BlobReference? reference)
    {
        var chain = new List<(BoundWorkPage Work, IReadOnlyList<FileEffect> Effects)>();
        var seen = new HashSet<Guid>();
        while (previous is { } id)
        {
            if (reference is null || !seen.Add(id) || chain.Count >= MaximumPages) throw Invalid();
            var registered = new OperationRecoveryStore(database).ReadJournal(id);
            if (registered.Phase != JournalPhase.Committed || registered.PlanPath != reference.RelativePath ||
                registered.PlanDigest != reference.Sha256) throw Invalid();
            var effects = new FileEffectOutbox(database).Read(id);
            var bound = CleanupJournalBinding.ReadHistoryPage(instance, contracts, registered, effects, database, roots);
            var work = bound.Plan.ExtensionWork ?? throw Invalid();
            if (work.Origin.Reference != origin.Reference || bound.Document["phase"]!.GetValue<string>() != "committed" ||
                bound.Document["revision"]!.GetValue<long>() != registered.Revision) throw Invalid();
            chain.Add((work, effects));
            previous = work.Page.PreviousJournalId; reference = work.Page.PreviousPlan;
        }
        if (reference is not null) throw Invalid();
        var removed = ImmutableHashSet.CreateBuilder<int>();
        foreach (var item in chain.AsEnumerable().Reverse())
        {
            RequireNext(origin, removed, item.Work.Page.Indices);
            var effects = item.Effects;
            for (var index = 0; index < item.Work.Page.Indices.Length; index++)
            {
                var effect = effects.Single(value => value.StepId == $"remove-{index:000}");
                if (effect.State == FileEffectState.Completed) removed.Add(item.Work.Page.Indices[index]);
                else if (effect.State != FileEffectState.NotExecuted) throw Invalid();
            }
        }
        return removed.ToImmutable();
    }

    internal ImmutableHashSet<int> RequirePage(BoundWorkPage work)
    {
        var completed = Completed(work.Origin, work.Page.PreviousJournalId, work.Page.PreviousPlan);
        RequireNext(work.Origin, completed, work.Page.Indices);
        return completed;
    }

    private static void RequireNext(BoundExtensionWork origin, IEnumerable<int> completed, ImmutableArray<int> indices)
    {
        var removed = completed.ToHashSet();
        if (!indices.SequenceEqual(origin.Proof.Nodes.Select(item => item.Index).Where(index => !removed.Contains(index)).Take(indices.Length)))
            throw Invalid();
    }
    private static IOException Invalid() => new("extension_work_cleanup_history_unbound");
}
