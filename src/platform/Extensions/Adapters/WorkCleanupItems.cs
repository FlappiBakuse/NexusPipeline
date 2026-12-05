using NexusPipeline.Platform.Maintenance;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed class WorkCleanupItems
{
    private readonly FrozenFileCleanup _plan;
    private readonly ExtensionWorkExecution? _execution;
    private readonly IReadOnlySet<int> _previous;
    private IReadOnlySet<int> Previous => _execution?.ProtectedPrevious ?? _previous;

    internal WorkCleanupItems(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        PayloadApplyRoots roots, FrozenFileCleanup plan, ExtensionWorkExecution? execution)
    {
        _plan = plan; _execution = execution;
        _previous = new ExtensionWorkHistory(instance, database, contracts, roots).RequirePage(plan.ExtensionWork!);
    }

    internal IReadOnlyList<CleanupItemInspection> InspectItems(JsonObject journal)
    {
        var steps = FileCleanupItems.Steps(_plan);
        try
        {
            Require(journal);
            var removed = ExtensionWorkInventory.Removed(_plan, journal, Previous);
            var states = steps.ToDictionary(step => step, _ => CleanupItemState.VerifiedUnreferenced, StringComparer.Ordinal);
            foreach (var receipt in journal["receipts"]!.AsArray())
            {
                var step = receipt!["stepId"]!.GetValue<string>();
                if (!states.ContainsKey(step)) continue;
                states[step] = receipt["effect"]!.GetValue<string>() switch
                {
                    "completed" => CleanupItemState.DeletedWithEvidence,
                    "notExecuted" => CleanupItemState.SkippedWithEvidence,
                    _ => removed.Contains(FileCleanupItems.WorkNode(_plan, step).Index)
                        ? CleanupItemState.DeletedWithEvidence : CleanupItemState.VerifiedUnreferenced
                };
            }
            return steps.Select(step => new CleanupItemInspection(step, states[step])).ToArray();
        }
        catch (IOException) { return steps.Select(step => new CleanupItemInspection(step, CleanupItemState.Unknown)).ToArray(); }
    }

    internal CleanupStepResult Remove(string step, JsonObject journal)
    {
        Require(journal);
        var node = FileCleanupItems.WorkNode(_plan, step);
        var removed = ExtensionWorkInventory.Removed(_plan, journal, Previous);
        var first = _plan.ExtensionWork!.Origin.Proof.Nodes.FirstOrDefault(value => !removed.Contains(value.Index));
        if (first?.Index != node.Index) throw new IOException("extension_work_removal_order_invalid");
        var path = WorkNodeDerivation.Resolve(_plan.ExtensionWork.Origin.Proof, node);
        if (node.Kind == FileObjectKind.File) PhysicalObjectIdentity.RequireSingleLink(path);
        PhysicalObjectDeletion.DeleteVerified(new(path, node.ParentIdentity, node.Identity, node.Kind, node.SizeBytes, node.Sha256));
        _execution!.Removed(node);
        return CleanupStepResult.Deleted;
    }

    internal void Publish(Action action)
    {
        if (_execution is null) throw new IOException("extension_work_cleanup_authority_required");
        _execution.Publish(_plan, action);
    }

    internal IReadOnlyList<string> PendingCompletions(JsonObject journal)
    {
        Require(journal);
        var removed = ExtensionWorkInventory.Removed(_plan, journal, Previous);
        return FileCleanupItems.Steps(_plan).Where(step =>
            journal["receipts"]!.AsArray().LastOrDefault(value => value!["stepId"]!.GetValue<string>() == step)?["effect"]!.GetValue<string>() == "started" &&
            removed.Contains(FileCleanupItems.WorkNode(_plan, step).Index)).ToArray();
    }

    private void Require(JsonObject journal)
    {
        if (_execution is null) throw new IOException("extension_work_cleanup_authority_required");
        _execution.Require(_plan);
        _execution.RequireInventory(_plan, journal, Previous);
    }
}
