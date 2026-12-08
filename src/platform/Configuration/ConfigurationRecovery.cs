using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Configuration;

public sealed class ConfigurationRecoveryHandler : IJournalRecoveryHandler
{
    private readonly RuntimeInstance _instance;
    private readonly ContractReader _contracts;
    private readonly NexusStateDatabase _database;
    private readonly Func<Guid, ConfigurationWriterObservation> _writers;
    private readonly InstanceLease? _executionLease;
    public JournalKind Kind { get; }

    public ConfigurationRecoveryHandler(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database, JournalKind kind,
        Func<Guid, ConfigurationWriterObservation> writers, InstanceLease? executionLease)
    {
        if (kind is not (JournalKind.ConfigExchange or JournalKind.ConfigEdit)) throw new ArgumentException("configuration_recovery_kind_invalid");
        _instance = instance; _contracts = contracts; _database = database; _writers = writers; Kind = kind;
        _executionLease = executionLease;
    }

    public IJournalRecoveryWork Prepare(RegisteredJournal journal)
    {
        if (journal.Kind != Kind) throw new InvalidOperationException("configuration_recovery_handler_unbound");
        var frozen = journal with { ResourceKeys = Array.AsReadOnly(journal.ResourceKeys.ToArray()) };
        var initial = new InitialConfigurationJournal(_instance, _contracts, _database);
        if (new OperationStateStore(_instance, _contracts).Exists(journal.JournalId)) _ = CreateSession(journal.JournalId, null);
        else initial.VerifyPreparedPlan(journal);
        var run = RunRecoveryBinding.Read(_instance, _database, _contracts, journal.JournalId, out var runId);
        return new Work(() =>
        {
            initial.MaterializeIfAbsent(frozen);
            var backups = _executionLease is null || run is null && Kind != JournalKind.ConfigEdit
                ? null : new ActiveRunBackups(_instance, _executionLease);
            if (_executionLease is not null)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                var trusted = run is not null && backups?.Contains(runId, frozen.JournalId) == true ? backups : null;
                new EditOutputRecorder(_instance, _database, _contracts, _executionLease, null).SealRecoveredRun(frozen.JournalId,
                    trusted is null ? null : target => trusted.MatchesStoppedScene(frozen.JournalId, target));
            }
            var session = CreateSession(frozen.JournalId, backups);
            var retry = _executionLease is not null && frozen.Phase == JournalPhase.Quarantined && session.Inspect() is { CanRestore: true };
            var result = new ConfigurationRecovery(session).Recover(retry);
            if (result != ConfigurationRecoveryResult.Quarantined) backups?.ReleaseRestored(frozen.JournalId, session.TargetPath);
            return result switch
            {
                ConfigurationRecoveryResult.NotExecuted => JournalRecoveryResult.NotExecuted,
                ConfigurationRecoveryResult.Restored => JournalRecoveryResult.Restored,
                ConfigurationRecoveryResult.Quarantined => JournalRecoveryResult.Quarantined,
                ConfigurationRecoveryResult.AlreadyCompleted => JournalRecoveryResult.AlreadyCompleted,
                _ => throw new InvalidOperationException("configuration_recovery_result_unknown")
            };
        }, run is not null ? [run.ParentJournalId] : []);
    }

    private ConfigurationRecoverySession CreateSession(Guid id, ActiveRunBackups? backups) =>
        new(_instance, id, _contracts, _database, () => _writers(id), null, new(_instance, _contracts), backups: backups, phase: null);

    private sealed class Work(Func<JournalRecoveryResult> execute, IReadOnlyList<Guid> dependencies) : IJournalRecoveryWork
    {
        public IReadOnlyList<Guid> MustRunAfter => dependencies;
        public JournalRecoveryResult Execute() => execute();
    }
}

internal sealed class ConfigurationRestorationFailure(Exception error) : IOException("configuration_restore_failed", error) { }

public sealed class ConfigurationRecoverySession : IConfigurationRecoverySession
{
    private readonly FrozenConfigurationExchange _plan;
    private readonly OperationStateStore _store;
    private readonly OperationRecoveryStore _registry;
    private readonly FileEffectOutbox _outbox;
    private readonly ScriptConfigSwapService _swap;
    private readonly FileTreeScanner _scanner;
    private readonly Func<ConfigurationWriterObservation> _observeWriters;
    private readonly IConfigurationPersistenceObserver? _observer;
    private PreparedConfigurationExchange? _prepared;
    private readonly BoundConfigurationJournal _binding;
    private readonly JsonObject _journal;
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly Action<string>? _phase;
    private readonly ActiveRunBackups? _backups;
    internal string TargetPath => _plan.TargetPath;

    public ConfigurationRecoverySession(RuntimeInstance instance, Guid journalId, ContractReader contracts, NexusStateDatabase database,
        Func<ConfigurationWriterObservation> observeWriters, IConfigurationPersistenceObserver? observer)
        : this(instance, journalId, contracts, database, observeWriters, observer, new(instance, contracts), null, null)
    {
    }

    internal ConfigurationRecoverySession(RuntimeInstance instance, Guid journalId, ContractReader contracts, NexusStateDatabase database,
        Func<ConfigurationWriterObservation> observeWriters, IConfigurationPersistenceObserver? observer, OperationStateStore store,
        Action<string>? phase, ActiveRunBackups? backups, bool installing = false)
    {
        if (database.InstanceId != instance.InstanceId) throw new IOException("configuration_database_instance_unbound");
        _instance = instance; _database = database; _contracts = contracts;
        _observeWriters = observeWriters;
        _observer = observer; _phase = phase; _backups = backups;
        _store = store;
        _registry = new(database);
        _outbox = new(database);
        var physical = _store.Read(journalId);
        _binding = installing ? ConfigurationJournalBinding.Read(instance, physical, contracts, database, null)
            : ConfigurationJournalBinding.ReadForRestoration(instance, physical, contracts, database, null, false);
        _journal = _binding.Document;
        _plan = _binding.Plan;
        _prepared = _binding.Prepared;
        _scanner = new(SnapshotBudget.Default);
        _swap = new(_scanner, new(_scanner, new RuntimePayloadStore(instance, contracts)));
    }

    internal static void Materialize(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Guid journalId)
    {
        var journal = new OperationRecoveryStore(database).ReadJournal(journalId);
        if (journal.Kind is not (JournalKind.ConfigEdit or JournalKind.ConfigExchange))
            throw new IOException("configuration_edit_journal_unbound");
        new InitialConfigurationJournal(instance, contracts, database).MaterializeIfAbsent(journal);
    }

    internal static void Install(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        Guid journalId, CancellationToken cancellationToken, ActiveRunBackups? backups = null)
    {
        var writers = new OperationWriterStore(database);
        if (!writers.IsRegistered(journalId, JournalWriterRegistration.CurrentWriter.WriterId))
            throw new IOException("configuration_edit_executor_unbound");
        OpenCurrent(instance, database, contracts, journalId, null, null, backups, installing: true)
            .Install(cancellationToken);
    }

    private void Install(CancellationToken cancellationToken)
    {
        if (CurrentPhase != JournalPhase.Prepared || _prepared is not null)
            throw new IOException("configuration_edit_install_requires_reconciliation");
        _backups?.RequireProtectedTarget(_plan.JournalId, _plan.TargetPath);
        var writers = RequireCurrentStopped();
        var prepared = _swap.Prepare(_plan, writers, cancellationToken);
        _journal["participants"]!.AsArray().Add(new JsonObject
        {
            ["participantId"] = Guid.NewGuid().ToString("D"), ["kind"] = "directory",
            ["resourceKey"] = _binding.Physical.Root.GetProperty("resourceKeys").EnumerateArray().Select(item => item.GetString()!)
                .Single(key => key.StartsWith("configuration:", StringComparison.Ordinal) && !key.StartsWith("configuration:script:", StringComparison.Ordinal)),
            ["identity"] = JsonSerializer.SerializeToNode(new ConfigurationWorkspaceCodec().Encode(prepared, _binding.Physical.PlanDigest))
        });
        const string code = "configuration_edit_exchange_observed";
        Save(JournalPhase.Prepared, "prepare-workspace", "completed", null, false, code);
        Save(JournalPhase.Applying, "preserve-original", "started", null, false, code);
        _swap.PreserveOriginal(prepared, RequireCurrentStopped());
        Save(JournalPhase.Applying, "preserve-original", "completed", null, false, code);
        Save(JournalPhase.Applying, "install-candidate", "started", null, false, code);
        _swap.InstallCandidate(prepared, RequireCurrentStopped());
        Save(JournalPhase.Applied, "install-candidate", "completed", null, false, code);
    }

    private ConfigurationWriterObservation RequireCurrentStopped()
    {
        var writers = _observeWriters();
        if (!writers.IsComplete || writers.State != WriterState.Stopped)
            throw new IOException("configuration_writer_stop_unconfirmed");
        return writers;
    }

    private static ConfigurationRecoverySession OpenCurrent(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        Guid id, IConfigurationPersistenceObserver? observer, Action<string>? phase, ActiveRunBackups? backups, bool installing = false)
    {
        Materialize(instance, database, contracts, id);
        var writers = new OperationWriterStore(database);
        return new(instance, id, contracts, database, () =>
        {
            var current = writers.ObserveForCurrentExecutor(id, null);
            return new(instance.InstanceId, id, current.IsComplete, current.State);
        }, observer, new(instance, contracts), phase, backups, installing);
    }

    internal static ConfigurationRecoveryResult Restore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        Guid journalId, IConfigurationPersistenceObserver? observer = null, ActiveRunBackups? backups = null, Action<string>? phase = null)
    {
        var session = OpenCurrent(instance, database, contracts, journalId, observer, phase, backups);
        var result = new ConfigurationRecovery(session).Recover(false);
        if (result != ConfigurationRecoveryResult.Quarantined) backups?.ReleaseRestored(journalId, session.TargetPath);
        return result;
    }

    internal static async Task RestoreCancelledRunAsync(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        ConfigurationRunStatus session, Guid journalId, IConfigurationPersistenceObserver? observer, ActiveRunBackups backups)
    {
        var phase = "configuration-read";
        Exception initial;
        try { RestoreCurrent(); return; }
        catch (Exception error) when (IsRetryableRestoreError(error))
        {
            initial = error;
            RecordFailure("configuration_restore_retry", error);
        }
        catch (Exception error)
        {
            RecordFailure("configuration_restore_failed", error);
            throw new ConfigurationRestorationFailure(error);
        }
        await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
        phase = "configuration-read";
        try { RestoreCurrent(); }
        catch (Exception error)
        {
            RecordFailure("configuration_restore_failed", error);
            throw new ConfigurationRestorationFailure(new AggregateException(initial, error));
        }

        void RestoreCurrent()
        {
            if (Restore(instance, database, contracts, journalId, observer, backups, next => phase = next) == ConfigurationRecoveryResult.Quarantined)
                throw new IOException("configuration_run_restoration_unverified");
        }

        void RecordFailure(string reason, Exception error)
        {
            try { new RunDiagnosticStore(instance, database).Record(session.ParentJournalId, session.StepId, null, phase, reason, error, journalId); }
            catch (Exception diagnostic) when (diagnostic is IOException or UnauthorizedAccessException or JsonException or SqliteException)
            {
                Console.Error.WriteLine(JsonSerializer.Serialize(new { kind = "execution.configuration.restore", session.ParentJournalId,
                    journalId, phase, reason, exceptionType = error.GetType().Name, diagnosticExceptionType = diagnostic.GetType().Name }));
            }
        }
    }

    private static bool IsRetryableRestoreError(Exception error) => error switch
    {
        SqliteException { SqliteErrorCode: 5 or 6 } => true,
        IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => true,
        IOException { Message: "journal_publication_busy" or "journal_revision_conflict" or "journal_protected_history_changed" } => true,
        System.ComponentModel.Win32Exception { NativeErrorCode: 32 or 33 } => true,
        IOException { InnerException: { } cause } => IsRetryableRestoreError(cause),
        _ => false
    };

    public ConfigurationRecoveryInspection Inspect()
    {
        _phase?.Invoke("configuration-read");
        var registered = _registry.ReadJournal(_plan.JournalId);
        if (registered.OperationId != _plan.OperationId || registered.Kind != _plan.Kind || registered.PlanDigest != _binding.Physical.PlanDigest ||
            registered.PlanPath != _binding.Physical.PlanPath || !_binding.Physical.Root.GetProperty("resourceKeys").EnumerateArray()
                .Select(key => key.GetString()!).Order(StringComparer.Ordinal).SequenceEqual(registered.ResourceKeys))
            throw new IOException("configuration_journal_registration_unbound");
        var phase = CurrentPhase;
        var agrees = registered.Phase == phase && registered.Revision == CurrentRevision;
        if (phase == JournalPhase.Committed && agrees) return new(phase, true, false, WriterState.Unknown, false, false, false, false);
        var writers = Observe();
        if (_phase is not null && phase != JournalPhase.Quarantined && (!writers.IsComplete || writers.State != WriterState.Stopped))
            throw new IOException("configuration_writer_stop_unconfirmed");
        var noEffects = false;
        var canRestore = false;
        var restored = false;
        string? restorationFailure = null;
        if (writers.IsComplete && writers.State == WriterState.Stopped)
        {
            _phase?.Invoke("configuration-scene");
            try
            {
                var hasTrustedCopy = _backups?.Verify(_plan.JournalId, _plan.TargetPath) == true;
                if (_prepared is not null && phase is JournalPhase.Applied or JournalPhase.Reverting or JournalPhase.Quarantined)
                {
                    var spent = HasReceipt("retire-candidate", "started") ? Path.Combine(_prepared.WorkPath, "spent") : null;
                    _backups?.RequireStoppedScene(_plan.JournalId, _plan.TargetPath, spent);
                }
                if (_prepared is null) noEffects = VerifyNoEffects() &&
                    (phase == JournalPhase.Prepared ? _outbox.Read(_plan.JournalId).All(effect => effect.State == FileEffectState.Pending) :
                        phase == JournalPhase.Committed && IsUnexecutedCommit());
                else
                {
                    restorationFailure = _swap.InspectRestoration(_prepared, writers, hasTrustedCopy);
                    canRestore = restorationFailure is null;
                }
                if (_prepared is not null && canRestore && (_phase is null || phase is JournalPhase.Reverted or JournalPhase.Committed))
                {
                    try { _swap.VerifyRestored(_prepared, writers); restored = true; }
                    catch (IOException) when (_phase is null) { }
                }
            }
            catch (IOException error) when (_phase is null && error.Message.StartsWith("configuration_backup_", StringComparison.Ordinal))
            {
                restorationFailure = error.Message;
            }
            catch (Exception error) when (_phase is null && error is IOException or UnauthorizedAccessException) { }
        }
        if (_phase is not null && phase != JournalPhase.Quarantined && !noEffects && !canRestore &&
            restorationFailure is not ("configuration_original_lost" or "configuration_backup_unverified"))
            throw new IOException("configuration_restoration_unverified");
        var effectsClosed = _outbox.Read(_plan.JournalId).All(effect => effect.Action == FileEffectAction.RemoveOwned ||
            effect.State is FileEffectState.Completed or FileEffectState.NotExecuted);
        return new(phase, agrees, writers.IsComplete, writers.State, noEffects, canRestore, restored,
            phase == JournalPhase.Committed && effectsClosed && (restored || noEffects)) { RestorationFailureCode = restorationFailure };
    }

    public void CommitNoEffects()
    {
        RequireStopped();
        if (!VerifyNoEffects()) throw new IOException("configuration_no_effect_unverified");
        ReconcileAcceptedHistory(false);
        if (!HasReceipt("verify-no-effect", "notExecuted")) Save(JournalPhase.Prepared, "verify-no-effect", "notExecuted", null, false, "configuration_recovery_observed");
        CloseInterruptedEffects();
        Save(JournalPhase.Committed, "verify-no-effect", "notExecuted", new(true, false, false, false), false, "configuration_recovery_observed");
    }

    public void BeginRestoration()
    {
        var writers = RequireStopped();
        _phase?.Invoke("configuration-scene");
        var prepared = _prepared ?? throw new IOException("configuration_workspace_unverified");
        var hasTrustedCopy = _backups?.Verify(_plan.JournalId, _plan.TargetPath) == true;
        if (_swap.InspectRestoration(prepared, writers, hasTrustedCopy) is { } failure) throw new IOException(failure);
        ReconcileAcceptedHistory(false);
        if (CurrentPhase != JournalPhase.Reverting || !HasReceipt("retire-candidate", "started"))
            Save(JournalPhase.Reverting, "retire-candidate", "started", recoveryVerified: true, noEffect: null, detailCode: "configuration_recovery_observed");
        if (hasTrustedCopy)
            _swap.PrepareRestoration(prepared, RequireStopped(), destination => _backups!.StageOriginal(_plan.JournalId, _plan.TargetPath, destination));
    }

    public void RetireCandidate()
    {
        var prepared = _prepared ?? throw new IOException("configuration_workspace_unverified");
        var writers = RequireStopped();
        _phase?.Invoke("configuration-scene");
        _swap.RetireCandidate(prepared, writers);
        if (!HasReceipt("retire-candidate", "reverted")) Save(JournalPhase.Reverting, "retire-candidate", "reverted", null, false, "configuration_recovery_observed");
    }

    public void RestoreOriginal()
    {
        var prepared = _prepared ?? throw new IOException("configuration_workspace_unverified");
        if (!HasReceipt("restore-original", "started")) Save(JournalPhase.Reverting, "restore-original", "started", null, false, "configuration_recovery_observed");
        using (var history = new HistoryReadScope(_instance, _database, _contracts, false))
        {
            var writers = RequireStopped();
            _phase?.Invoke("configuration-scene");
            _swap.RestoreOriginal(prepared, writers);
            writers = RequireStopped();
            _phase?.Invoke("configuration-scene");
            _swap.VerifyRestored(prepared, writers);
        }
        Save(JournalPhase.Reverted, "restore-original", "reverted", null, false, "configuration_recovery_observed");
    }

    public void CommitRestoration()
    {
        var prepared = _prepared ?? throw new IOException("configuration_workspace_unverified");
        var writers = RequireStopped();
        _phase?.Invoke("configuration-scene");
        _swap.VerifyRestored(prepared, writers);
        ReconcileAcceptedHistory(false);
        CloseInterruptedEffects();
        Save(JournalPhase.Committed, "interruption-recovered", "reverted", null, false, "configuration_recovery_observed");
    }

    public void Quarantine(string reasonCode)
    {
        ReconcileAcceptedHistory(false);
        Save(JournalPhase.Quarantined, "isolate-configuration", "unknown", detailCode: reasonCode, noEffect: null, recoveryVerified: false);
    }

    public void ReconcileRecordedCommit()
    {
        var inspection = Inspect();
        if (inspection.Phase != JournalPhase.Committed || !inspection.CanReconcileRecordedCommit)
            throw new IOException("configuration_recorded_commit_unverified");
        ReconcileAcceptedHistory(allowCommitted: true);
    }

    private bool IsUnexecutedCommit() =>
        _outbox.Read(_plan.JournalId).All(effect => effect.State == FileEffectState.NotExecuted) &&
        _store.ReadAllRevisions(_plan.JournalId).All(item => item.Phase is JournalPhase.Prepared or JournalPhase.Committed) &&
        _journal["receipts"]!.AsArray().LastOrDefault()?["effect"]?.GetValue<string>() == "notExecuted";

    private bool VerifyNoEffects()
    {
        _phase?.Invoke("configuration-scene");
        if (_prepared is not null || PhysicalObjectIdentity.Read(Path.GetDirectoryName(_plan.TargetPath)!) != _plan.ParentIdentity) return false;
        var adjacent = Path.Combine(Path.GetDirectoryName(_plan.TargetPath)!, ".nexus-" + _plan.JournalId.ToString("D"));
        if (_scanner.Capture(adjacent, CancellationToken.None).Shape != FileObjectKind.Missing) return false;
        var actual = _scanner.Capture(_plan.TargetPath, CancellationToken.None);
        return actual.Shape == _plan.Before.Snapshot.Shape && actual.Entries.SequenceEqual(_plan.Before.Snapshot.Entries) &&
            PhysicalTreeIdentity.Capture(_plan.TargetPath, actual).SequenceEqual(_plan.Before.OriginalObjects);
    }

    private ConfigurationWriterObservation Observe()
    {
        _phase?.Invoke("configuration-stop");
        var observed = _observeWriters();
        if (observed.InstanceId != _plan.InstanceId || observed.JournalId != _plan.JournalId)
            return new(_plan.InstanceId, _plan.JournalId, false, WriterState.Unknown);
        if (observed.IsComplete && observed.State == WriterState.Stopped)
        {
            try
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                StepWritersEvidence.RequireConfigurationStopped(_instance, _database, _contracts, _plan.JournalId, null);
            }
            catch (IOException) when (_phase is null) { return new(_plan.InstanceId, _plan.JournalId, false, WriterState.Unknown); }
        }
        return observed;
    }

    private ConfigurationWriterObservation RequireStopped()
    {
        var observed = Observe();
        if (!observed.IsComplete || observed.State != WriterState.Stopped) throw new IOException("configuration_writer_stop_unconfirmed");
        return observed;
    }

    private void ReconcileAcceptedHistory(bool allowCommitted)
    {
        _phase?.Invoke("configuration-publication");
        var registered = _registry.ReadJournal(_plan.JournalId);
        foreach (var next in _store.ReadAfter(_plan.JournalId, registered.Revision))
        {
            if (next.Phase == JournalPhase.Committed && !allowCommitted) throw new IOException("committed_journal_requires_reconciliation");
            var receipt = next.Root.GetProperty("receipts").EnumerateArray().Last();
            var step = receipt.GetProperty("stepId").GetString()!;
            var recoveryVerified = _prepared is not null && Observe() is { IsComplete: true, State: WriterState.Stopped };
            _phase?.Invoke("configuration-publication");
            if (step is "retire-candidate" or "restore-original")
            {
                if (!recoveryVerified) throw new IOException("configuration_writer_stop_unconfirmed");
                ProjectEffect(next, step, receipt.GetProperty("effect").GetString()!);
            }
            _registry.Advance(registered with { Revision = next.Revision, Phase = next.Phase }, next.Revision - 1,
                noEffect: next.Phase == JournalPhase.Committed && _prepared is null && IsUnexecutedCommit() ? new(true, false, false, false) : null,
                hasVerifiedRecoveryEvidence: recoveryVerified);
        }
    }

    private void CloseInterruptedEffects()
    {
        var digest = _store.Read(_plan.JournalId).Sha256;
        foreach (var effect in _outbox.Read(_plan.JournalId))
        {
            if (effect.State == FileEffectState.Pending)
                _outbox.Record(_plan.JournalId, effect.StepId, effect.State, FileEffectState.NotExecuted, digest, new(true, false, false, false));
            else if (effect.State == FileEffectState.Started)
                _outbox.Record(_plan.JournalId, effect.StepId, effect.State, FileEffectState.Completed, digest, null);
        }
    }

    private void Save(JournalPhase phase, string step, string effect, NoEffectEvidence? noEffect,
        bool recoveryVerified, string detailCode)
    {
        _phase?.Invoke("configuration-publication");
        var previous = CurrentRevision;
        _journal["revision"] = previous + 1;
        _journal["phase"] = phase.ToString().ToLowerInvariant();
        _journal["updatedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'");
        _journal["receipts"]!.AsArray().Add(new JsonObject
        {
            ["receiptId"] = Guid.NewGuid().ToString("D"), ["recordedAt"] = _journal["updatedAt"]!.GetValue<string>(),
            ["stepId"] = step, ["effect"] = effect, ["detailCode"] = detailCode
        });
        var next = _store.Append(_plan.JournalId, previous, JsonSerializer.SerializeToUtf8Bytes(_journal), noEffect, recoveryVerified);
        _observer?.Reached(ConfigurationPersistencePoint.JournalFlushed, _plan.JournalId, next.Revision, next.Phase);
        ProjectEffect(next, step, effect);
        var registered = _registry.ReadJournal(_plan.JournalId);
        _registry.Advance(registered with { Revision = next.Revision, Phase = next.Phase }, previous, noEffect, recoveryVerified);
        _observer?.Reached(ConfigurationPersistencePoint.SqlProjectionCommitted, _plan.JournalId, next.Revision, next.Phase);
    }

    private void ProjectEffect(JournalDocument next, string step, string effect)
    {
        if (step is not ("preserve-original" or "install-candidate" or "retire-candidate" or "restore-original")) return;
        var pending = _outbox.Read(_plan.JournalId).SingleOrDefault(item => item.StepId == step);
        if (pending is not null && pending.State is FileEffectState.Pending or FileEffectState.Started)
        {
            var state = effect == "started" ? FileEffectState.Started : FileEffectState.Completed;
            if (state != pending.State) _outbox.Record(_plan.JournalId, step, pending.State, state, next.Sha256, null);
        }
    }

    private bool HasReceipt(string step, string effect) => _journal["receipts"]!.AsArray().Any(item =>
        item!["stepId"]!.GetValue<string>() == step && item["effect"]!.GetValue<string>() == effect);

    private long CurrentRevision => _journal["revision"]!.GetValue<long>();
    private JournalPhase CurrentPhase => Enum.Parse<JournalPhase>(_journal["phase"]!.GetValue<string>(), true);
}
