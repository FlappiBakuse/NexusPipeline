using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record RawReplayResult(bool Continuous, BusinessOutcome Business, string? ReasonCode);

internal sealed class AttemptReadCache : IDisposable
{
    private readonly object _gate = new();
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly RuntimePayloadStore _blobs;
    private readonly ContractReader _contracts;
    private readonly OperationStateStore _journals;
    private readonly AttemptBoundInputs _inputs;
    private readonly BlobReference _planReference;
    private readonly ExecutionPlan _total;
    internal AttemptReadMemo ParsedHistory { get; }
    private readonly DatabaseValidationLease _cancellationSql;
    private ExecutionCancellationIntent? _close;
    private readonly Action _released;
    private readonly DirectoryAttributeProtection _paths;
    private readonly Dictionary<(StepEvidenceBinding, RawOutputReference), (AutomationJudgement Definition, RawReplayResult Result)> _replays = [];
    private AutomationBundle? _definitions;
    private BoundPreparedAttempt? _bound;
    private AttemptHistoryCursor? _prefix;
    private string? _latestDigest;
    private bool _disposed;
    internal Guid JournalId { get; }
    internal OperationStateStore Journals => _journals;

    internal AttemptReadCache(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Guid journal, Action released)
    {
        _instance = instance; _database = database; _contracts = contracts; JournalId = journal; _released = released;
        _blobs = new(instance, contracts); _journals = new(instance, contracts);
        var registered = new OperationRecoveryStore(database).ReadJournal(journal);
        _planReference = AttemptPreparedBinding.Reference(instance, registered);
        _inputs = AttemptPreparedBinding.ReadPlanInputs(instance, contracts, registered);
        _total = _inputs.Total;
        ParsedHistory = new(_total);
        try
        {
            _paths = DirectoryAttributeProtection.Acquire(instance);
            try
            {
                _cancellationSql = new(database, "attempt.cancel.validate", DatabaseDomain.Runtime);
            }
            catch { _paths.Dispose(); throw; }
        }
        catch { _inputs.Dispose(); throw; }
    }

    internal bool Matches(ExecutionPlan total) => !_disposed && _total.RunId == total.RunId &&
        _total.DefinitionBundle.RelativePath == total.DefinitionBundle.RelativePath &&
        _total.DefinitionBundle.SizeBytes == total.DefinitionBundle.SizeBytes &&
        _total.DefinitionBundle.Sha256 == total.DefinitionBundle.Sha256;

    internal ExecutionCancellationIntent? ReadClose(RegisteredJournal parent)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (parent.JournalId != JournalId || parent.OperationId.ToString("D") != _inputs.Plan.OperationId)
                throw new IOException("attempt_read_context_unbound");
            using var paths = DirectoryAttributeScope.Enter(_paths);
            _cancellationSql.RequireCurrent((connection, transaction) =>
                _close = ExecutionCancellationRows.Read(connection, transaction, parent, _inputs.Plan));
            return _close;
        }
    }

    internal BoundPreparedAttempt ReadBinding(Func<OperationStateStore?, AttemptBoundInputs?, BoundPreparedAttempt> read)
    {
        lock (_gate)
        {
            if (_disposed) return read(null, null);
            using var paths = DirectoryAttributeScope.Enter(_paths);
            using var instance = _database.RuntimeLease is { } owner
                ? InstanceReadScope.Hold(_instance, owner) : InstanceReadScope.Hold(_instance, _contracts);
            var latest = _journals.Read(JournalId);
            if (_latestDigest != latest.Sha256)
            { _bound = null; _latestDigest = latest.Sha256; }
            if (_bound is not null) RequireBinding(new OperationRecoveryStore(_database).ReadJournal(JournalId));
            if (_bound is not null) return _bound;
            var current = read(_journals, _inputs) ?? throw new IOException("attempt_read_binding_missing");
            _bound = current;
            return current;
        }
    }

    private void RequireBinding(RegisteredJournal journal)
    {
        if (journal.PlanPath != _planReference.RelativePath || journal.PlanDigest != _planReference.Sha256)
            throw new IOException("attempt_read_binding_changed");
        AttemptPreparedBinding.RequireRegistration(journal, _inputs.Plan);
    }

    internal AttemptHistoryCursor? ReadHistoryPrefix(IReadOnlyList<JournalDocument> history, EffectGateState gate)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            return _prefix?.Fork(history, gate);
        }
    }

    internal void RememberHistory(AttemptHistoryCursor cursor, IReadOnlyList<JournalDocument> history, EffectGateState gate)
    {
        lock (_gate)
        {
            if (_disposed) { _prefix = null; return; }
            cursor.Complete(history, gate); _prefix = cursor;
        }
    }

    internal (ExecutionPlan Total, StepWriterState Job, ProcessIdentity? Root)? ReadContext(
        StepEvidenceReader reader, RegisteredJournal journal, StepEvidenceBinding binding, string role)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (journal.JournalId != JournalId) throw new IOException("attempt_read_context_unbound");
            using var paths = DirectoryAttributeScope.Enter(_paths);
            return reader.ContextFromValidatedRead(binding, journal, _inputs.Plan, _total, _journals.Read(JournalId), role);
        }
    }

    internal AutomationBundle? ReadDefinitions()
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (_definitions is not null) return _definitions;
            var content = _inputs.Total.DefinitionBundle;
            using var input = _blobs.OpenVerified(new(content.RelativePath, content.SizeBytes, content.Sha256));
            var bytes = new byte[checked((int)input.Length)];
            input.ReadExactly(bytes);
            _definitions = ExecutionPlanCodec.ReadDefinitions(bytes);
            return _definitions;
        }
    }

    internal AttemptMetadataPlan? ReadPlanMetadata(RegisteredJournal journal, BlobReference reference)
    {
        lock (_gate)
        {
            if (_disposed || reference != _planReference) return null;
            AttemptPreparedBinding.RequireRegistration(journal, _inputs.Plan);
            return new(_inputs.Plan, _total);
        }
    }

    internal RawReplayResult Replay(StepEvidenceBinding binding, RawOutputReference reference, RawOutputManifest raw, AutomationJudgement definition)
    {
        lock (_gate)
        {
            var key = (binding, reference);
            if (_replays.TryGetValue(key, out var previous) && previous.Definition.Language == definition.Language &&
                previous.Definition.Script == definition.Script &&
                previous.Definition.SuccessKeywords.IsDefault == definition.SuccessKeywords.IsDefault &&
                previous.Definition.FailureKeywords.IsDefault == definition.FailureKeywords.IsDefault &&
                previous.Definition.SuccessKeywords.AsSpan().SequenceEqual(definition.SuccessKeywords.AsSpan()) &&
                previous.Definition.FailureKeywords.AsSpan().SequenceEqual(definition.FailureKeywords.AsSpan())) return previous.Result;
            var judgement = new AttemptBusinessJudgement(binding.AttemptId, definition);
            var continuous = RawOutputReplay.Read(_blobs, raw, line => judgement.ObserveLine(judgement.InputIdentity, line), false, null);
            var result = new RawReplayResult(continuous, judgement.Business, judgement.Decision?.ReasonCode);
            if (!_disposed && _replays.Count < 64) _replays[key] = (definition, result);
            return result;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _replays.Clear(); _bound = null; _prefix = null; _definitions = null;
                ParsedHistory.Dispose();
                _cancellationSql.Dispose(); _inputs.Dispose(); _paths.Dispose();
            }
            finally { _released(); }
        }
    }
}
