using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using NexusPipeline.Platform.Processes;

namespace NexusPipeline.Platform.Configuration;

[SupportedOSPlatform("windows")]
public sealed class ConfigurationSessionFactory(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    InstanceLease lease, RecoveryIndex recovery)
{
    internal IConfigurationPersistenceObserver? RestorationObserver { get; init; }

    internal void Begin(Guid sessionId, string subject, Guid parentJournalId, string stepId, PreparedConfigurationRun prepared)
    {
        var runs = new ConfigurationRunStore(instance, database, contracts);
        var identity = ConfigurationRunStore.BeginIdentity(sessionId, subject, parentJournalId, stepId, prepared);
        var session = runs.Begin(identity, parentJournalId, stepId, prepared, DateTimeOffset.UtcNow);
        var exchange = new ConfigurationEditExchange(instance, database, contracts, null);
        foreach (var resource in session.Resources) exchange.Materialize(resource.JournalId);
    }

    internal ConfigurationRunController Control(Guid sessionId, string subject, PreparedConfigurationRun prepared,
        IConfigurationWriterScope writer, PayloadApplyRoots payloadRoots) =>
        new(instance, database, contracts, lease, recovery, sessionId, subject, prepared, writer,
            deferRegistration: true, payloadRoots: payloadRoots, restorationObserver: RestorationObserver);

    internal async Task RestoreAsync(Guid sessionId, string subject, bool cancellationAccepted)
    {
        var session = new ConfigurationRunStore(instance, database, contracts).Read(sessionId, subject)
            ?? throw new IOException("configuration_run_missing");
        var exchange = new ConfigurationEditExchange(instance, database, contracts, null);
        var backups = new ActiveRunBackups(instance, database, lease);
        foreach (var resource in session.Resources)
            if (cancellationAccepted)
                await exchange.RestoreCancelledRunAsync(session, resource.JournalId, RestorationObserver, backups).ConfigureAwait(false);
            else if (exchange.Restore(resource.JournalId, RestorationObserver, backups: backups, phase: null) == ConfigurationRecoveryResult.Quarantined)
                throw new IOException("execution_configuration_restoration_unverified");
    }
}

public enum ConfigurationPersistencePoint { JournalFlushed, SqlProjectionCommitted }

public interface IConfigurationPersistenceObserver
{
    void Reached(ConfigurationPersistencePoint point, Guid journalId, long revision, JournalPhase phase);
}

internal interface IConfigurationWriterScope
{
    Guid OperationId { get; }
    Guid ProcessScopeId { get; }
    ImmutableArray<Guid> JournalIds { get; }
    ConfigurationEditorCommand? Command { get; }
    CommandLineSyntax CommandLineSyntax => CommandLineSyntax.ArgumentVector;
    void RequirePrepared();
    void RequireStart();
    void RegisterJob(OwnedWorkerJob job);
    void RecordRoot(string jobName, ProcessIdentity root);
    void CloseAdmission(long elapsedMilliseconds);
    FrozenJobClosure BindClosure(FrozenJobClosure closure, long elapsedMilliseconds);
    BlobReference RecordClosed(FrozenJobClosure closure);
    void RequirePreviousWriter(RunWriterProcess previous, StoppedConfigurationEditor stopped) =>
        throw new IOException("configuration_writer_continuation_unavailable");
}
