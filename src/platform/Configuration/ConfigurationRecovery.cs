using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Security.Cryptography;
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

public sealed class ConfigurationRecoverySession : IConfigurationRecoverySession
{
    private readonly FrozenConfigurationExchange _plan;
    private readonly OperationStateStore _store;
    private readonly OperationRecoveryStore _registry;
    private readonly FileEffectOutbox _outbox;
    private readonly ConfigurationSwap _swap;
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
        Action<string>? phase, ActiveRunBackups? backups)
    {
        if (database.InstanceId != instance.InstanceId) throw new IOException("configuration_database_instance_unbound");
        _instance = instance; _database = database; _contracts = contracts;
        _observeWriters = observeWriters;
        _observer = observer; _phase = phase; _backups = backups;
        _store = store;
        _registry = new(database);
        _outbox = new(database);
        var physical = _store.Read(journalId);
        _binding = ConfigurationJournalBinding.ReadForRestoration(instance, physical, contracts, database, null, false);
        _journal = _binding.Document;
        _plan = _binding.Plan;
        _prepared = _binding.Prepared;
        _scanner = new(SnapshotBudget.Default);
        _swap = new(_scanner, new(_scanner, new RuntimePayloadStore(instance, contracts)));
    }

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
        if (phase == JournalPhase.Committed && agrees)
        {
            if (_prepared is { Reconstruction: not null } rebuilt)
            {
                var stopped = RequireStopped();
                using var held = _swap.HoldRestored(rebuilt, stopped, OperatingSystem.IsWindows() && ConfigurationWorkspaceCleanup.IsRetired(_instance, _binding));
            }
            return new(phase, true, false, WriterState.Unknown, false, false, false, false);
        }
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
                    var scene = _swap.InspectRestoration(_prepared, writers, hasTrustedCopy);
                    restorationFailure = scene.FailureCode;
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
        var scene = _swap.InspectRestoration(prepared, writers, hasTrustedCopy);
        if (scene.FailureCode is not null) throw new IOException(scene.FailureCode);
        ReconcileAcceptedHistory(false);
        if (CurrentPhase != JournalPhase.Reverting || !HasReceipt("retire-candidate", "started"))
            Save(JournalPhase.Reverting, "retire-candidate", "started", recoveryVerified: true, noEffect: null, detailCode: "configuration_recovery_observed");
        if (scene.NeedsReconstruction)
        {
            if (!prepared.ReconstructionStarted)
            {
                Save(JournalPhase.Reverting, ConfigurationRestorationProof.Step, "started", detailCode: ConfigurationRestorationProof.Intent, noEffect: null, recoveryVerified: false);
                prepared = prepared with { ReconstructionStarted = true };
            }
            var proof = _swap.StageOriginal(prepared, RequireStopped(), hasTrustedCopy ?
                destination => _backups!.StageOriginal(_plan.JournalId, _plan.TargetPath, destination) : null);
            var participants = _journal["participants"]!.AsArray();
            participants.Add(proof.Participant(_plan.JournalId, _binding.Physical.PlanDigest, participants[0]!["resourceKey"]!.GetValue<string>()));
            _prepared = prepared with { Reconstruction = proof };
            Save(JournalPhase.Reverting, ConfigurationRestorationProof.Step, "completed", detailCode: "configuration_original_reconstructed", noEffect: null, recoveryVerified: false);
        }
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
                ProjectRestorationEffect(next, step, receipt.GetProperty("effect").GetString()!);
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
        ProjectRestorationEffect(next, step, effect);
        var registered = _registry.ReadJournal(_plan.JournalId);
        _registry.Advance(registered with { Revision = next.Revision, Phase = next.Phase }, previous, noEffect, recoveryVerified);
        _observer?.Reached(ConfigurationPersistencePoint.SqlProjectionCommitted, _plan.JournalId, next.Revision, next.Phase);
    }

    private void ProjectRestorationEffect(JournalDocument next, string step, string effect)
    {
        if (step is not ("retire-candidate" or "restore-original")) return;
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
