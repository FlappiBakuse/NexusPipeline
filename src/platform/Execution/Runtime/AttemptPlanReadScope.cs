using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Runtime.Versioning;

namespace NexusPipeline.Platform.Execution;

internal sealed class AttemptPlanReadScope : IDisposable
{
    [ThreadStatic] private static AttemptPlanReadScope? _current;
    private readonly AttemptPlanReadScope? _previous = _current;
    private readonly RuntimeInstance _instance;
    private readonly ContractReader _contracts;
    private readonly AttemptReadRegistry? _attempts;
    private readonly Guid? _journalId;
    private AttemptBoundInputs? _inputs;
    private BlobReference? _planReference;
    private bool _disposed;

    private AttemptPlanReadScope(RuntimeInstance instance, ContractReader contracts, Guid? journalId, AttemptReadRegistry? attempts)
    {
        _instance = instance;
        _contracts = contracts;
        _journalId = journalId;
        _attempts = attempts ?? (_previous?._instance == instance ? _previous._attempts : null);
        _current = this;
    }

    internal static AttemptPlanReadScope HoldAttempt(RuntimeInstance instance, ContractReader contracts,
        NexusStateDatabase database, Guid journalId) => new(instance, contracts, journalId, database.AttemptReads);

    internal static AttemptPlanReadScope HoldParents(RuntimeInstance instance, ContractReader contracts,
        AttemptReadRegistry? attempts) => new(instance, contracts, null, attempts);

    internal static AutomationBundle? ReadDefinitions(RuntimeInstance instance, ExecutionPlan total) =>
        _current is { } scope && scope._instance == instance ? scope._attempts?.Find(total)?.ReadDefinitions() : null;

    internal static void SelectParent(RuntimeInstance instance, ContractReader contracts, Guid journalId)
    {
        if (_current is not { } scope || scope._instance != instance ||
            scope._inputs?.Plan.JournalId == journalId.ToString("D")) return;
        scope._inputs?.Dispose();
        scope._inputs = null;
        scope._planReference = null;
    }

    internal static AttemptMetadataPlan? ReadPlanGraph(RuntimeInstance instance, ContractReader contracts, RegisteredJournal journal)
    {
        if (_current is not { } scope || scope._instance != instance || scope._journalId is not null) return null;
        SelectParent(instance, contracts, journal.JournalId);
        var reference = AttemptPreparedBinding.Reference(instance, journal);
        if (scope._attempts?.Find(journal.JournalId)?.ReadPlanMetadata(journal, reference) is { } owned) return owned;
        if (scope._planReference != reference)
        {
            scope._inputs?.Dispose();
            scope._inputs = new AttemptPlanCodec(instance, contracts, new(instance, contracts)).ReadBound(reference);
            scope._planReference = reference;
        }
        AttemptPreparedBinding.RequireRegistration(journal, scope._inputs!.Plan);
        return new(scope._inputs.Plan, scope._inputs.Total);
    }

    internal JournalDocument ReadTerminal(JournalDocument expected)
    {
        if (_disposed || !ReferenceEquals(_current, this) || expected.InstanceId != _instance.InstanceId ||
            expected.JournalId != _journalId || expected.Phase != JournalPhase.Committed)
            throw new IOException("execution_terminal_history_unbound");
        var current = new OperationStateStore(_instance, _contracts).Read(expected.JournalId);
        return current.HasSameBytes(expected) ? current : throw new IOException("execution_terminal_history_unbound");
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (!ReferenceEquals(_current, this)) throw new InvalidOperationException("attempt_plan_read_scope_order");
        _disposed = true;
        _current = _previous;
        _inputs?.Dispose();
    }
}

[SupportedOSPlatform("windows")]
internal static class ExecutionHistoryInventory
{
    internal static void Verify(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, RegisteredJournal expected)
    {
        using var timing = StartupProfile.Measure("inventory.execution-history");
        using var paths = DirectoryAttributeScope.Hold(instance);
        using var parents = AttemptPlanReadScope.HoldParents(instance, contracts, null);
        AttemptPlanReadScope.SelectParent(instance, contracts, expected.JournalId);
        var state = AttemptWriterState.Read(instance, database, contracts, expected.JournalId);
        var actual = state.Journal;
        if (actual.OperationId != expected.OperationId || actual.Kind != expected.Kind || actual.Phase != expected.Phase ||
            actual.Revision != expected.Revision || actual.PlanPath != expected.PlanPath || actual.PlanDigest != expected.PlanDigest ||
            !actual.ResourceKeys.SequenceEqual(expected.ResourceKeys)) throw new IOException("attempt_registration_changed_after_preflight");
        new JobClosureStore(instance, database, contracts).VerifyAttempt(state);
        LogCatalogInventory.VerifyAttempt(instance, database, contracts, state);
        ImageCatalogInventory.VerifyAttempt(instance, database, contracts, state);
    }
}
