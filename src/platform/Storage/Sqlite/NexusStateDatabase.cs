using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Configuration;
using NexusPipeline.Platform.Storage.Automation;
using NexusPipeline.Platform.Storage.Settings;

namespace NexusPipeline.Platform.Storage.Sqlite;

public sealed record DatabaseSettings(string JournalMode, long Synchronous, long ForeignKeys, string NativeVersion);
public sealed record DatabaseBackupFile(string Name, long SizeBytes, string Sha256);
public sealed record DatabaseBackup(string Path, Guid InstanceId, long SizeBytes, string Sha256)
{
    public IReadOnlyList<DatabaseBackupFile> Files { get; init; } = [];
}

internal sealed record NexusStateRecovery(string? Reason, string? PreservedDatabase, DateTimeOffset? AcknowledgedAt)
{
    internal bool RequiresConfirmation => Reason is not null && AcknowledgedAt is null;
}

public sealed class NexusStateDatabase
{
    private static readonly string[] Sidecars = ["", "-wal", "-shm"];
    internal const int Version = 1;
    internal const int ApplicationId = 0x4e585031;
    private readonly RuntimeInstance _instance;
    private readonly RuntimeLayout _layout;
    private NexusStateRecovery _recovery = new(null, null, null);
    private int _historyRebuildPending;
    internal bool HistoryRebuildPending => Volatile.Read(ref _historyRebuildPending) != 0;

    private sealed record Receipt(Guid InstanceId, string? PendingReason, string? ArchiveName);

    internal NexusStateRecovery Recovery => Volatile.Read(ref _recovery);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<RuntimeConfigDiagnostic, byte> _storageDiagnostics = new();
    internal IReadOnlyCollection<RuntimeConfigDiagnostic> StorageDiagnostics => _storageDiagnostics.Keys.ToArray();

    internal void RecordStorageDiagnostic(string file, string code, string? member = null)
    {
        if (_storageDiagnostics.TryAdd(new(file, 1, code, member), 0))
            new RuntimeDiagnosticLog(_instance, maintenance: false).Append($"{code}: {file} {member}", newLine: true);
    }

    internal bool ExtensionRecoveryBlocked(string id) => _storageDiagnostics.Keys.Any(item =>
        item.Code == "extension_registry_recovery_unverified" ||
        item.Code == "extension_asset_recovery_unverified" && item.Member == id);

    private readonly object _recoveryConfirmation = new();
    private readonly DatabaseWriteGate _writer = new(64, TimeSpan.FromSeconds(2));
    private readonly bool _readOnly;
    private readonly long[] _domainSequences = new long[8];
    private long _committedReadSequence;
    private ControlStatisticsVersion _controlStatisticsVersion;
    public string DatabasePath { get; }
    public string RuntimeRoot => _instance.RuntimeRoot;
    public Guid InstanceId => _instance.InstanceId;
    public static string SchemaDigest => DatabaseSchema.Digest;
    private long _commitSequence;
    public long CommitSequence => Interlocked.Read(ref _commitSequence);
    internal ChangeSignal Changes { get; } = new();
    internal ChangeSignal OperationsChanged { get; } = new();
    internal ChangeSignal ScheduleChanged { get; } = new();
    internal ChangeSignal RetentionChanged { get; } = new();
    internal long SchedulePlanRevision => Interlocked.Read(ref _schedulePlanRevision);
    private long _schedulePlanRevision;
    internal event Action? Committed;
    internal event Action? AdmissionChanged;

    internal void NotifyAdmissionChanged()
    {
        ScheduleChanged.Pulse();
        OperationsChanged.Pulse();
        AdmissionChanged?.Invoke();
    }
    internal Execution.AttemptReadRegistry? AttemptReads { get; set; }
    internal InstanceLease? RuntimeLease { get; set; }
    internal Processes.ProcessIdentityLease? ExecutorIdentity => OperatingSystem.IsWindows() ? RuntimeLease?.ExecutorIdentity : null;
    internal ConfigurationCleanupInbox ConfigurationCleanup { get; } = new();
    internal AutomationConfigStore AutomationConfig { get; }
    internal ProfileSnapshots Profiles { get; }
    internal Extensions.ExtensionAssetFiles ExtensionAssets { get; }

    private NexusStateDatabase(RuntimeInstance instance, string? path = null, bool readOnly = false)
    {
        _instance = instance;
        _layout = new(instance);
        DatabasePath = path ?? _layout.Database;
        _readOnly = readOnly;
        Profiles = new(instance);
        ExtensionAssets = new(instance.RuntimeRoot);
        AutomationConfig = new(instance, new RuntimeConfigStore(instance, watch: false), Profiles);
    }

    internal static NexusStateDatabase OpenOrCreate(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        var state = new NexusStateDatabase(instance) { RuntimeLease = lease };
        state.Initialize();
        return state;
    }

    private static RuntimeInstance RequireInstance(RuntimeInstance expected)
    {
        var actual = new InstanceRoot(new ContractReader()).OpenExisting(expected.RuntimeRoot);
        return actual == expected ? actual : throw new IOException("runtime_identity_mismatch");
    }

    internal static NexusStateDatabase ObserveMaintenancePeer(RuntimeInstance instance)
    {
        instance = RequireInstance(instance);
        using var connection = OpenCurrent(instance, readOnly: true);
        return new(instance, readOnly: true);
    }

    internal static NexusStateDatabase Inspected(DatabaseInspection inspection, RuntimeInstance instance)
    {
        if (inspection.InstanceId != instance.InstanceId || inspection.SchemaDigest != SchemaDigest)
            throw new IOException("database_inspection_instance_unbound");
        return new(instance, Path.Combine(inspection.DiagnosticCopyRoot, DatabaseLayout.FileName), readOnly: true);
    }

    public static NexusStateDatabase OpenExisting(RuntimeInstance instance, string diagnosticRoot,
        IDatabaseStartupAdmission? admission = null, InstanceLease? startupLease = null)
    {
        instance = RequireInstance(instance);
        startupLease?.VerifyHeld(instance);
        if (admission is not null)
        {
            using var source = OpenCurrent(instance, readOnly: true);
            var revision = Scalar(source, "PRAGMA data_version;");
            var inspected = DatabaseInspector.Inspect(DatabaseLayout.RuntimePath(instance), instance.InstanceId, diagnosticRoot);
            admission.Verify(inspected);
            if (!Equals(revision, Scalar(source, "PRAGMA data_version;")))
                throw new IOException("database_changed_after_inspection");
            inspected.OwnedCopy?.Discard();
        }
        else
        {
            using var connection = OpenCurrent(instance, readOnly: true);
            DatabaseSchema.VerifyCatalog(connection);
        }
        return startupLease is null ? new(instance) : OpenCurrent(instance, startupLease);
    }

    public static NexusStateDatabase OpenCurrent(RuntimeInstance instance, InstanceLease startupLease)
    {
        startupLease.VerifyHeld(RequireInstance(instance));
        return startupLease.OpenState();
    }

    public static NexusStateDatabase CreateFresh(RuntimeInstance instance, InstanceLease? startupLease = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows runtime required");
        instance = RequireInstance(instance);
        RequireEmpty();
        using var initializationLease = startupLease is null ? InstanceLease.Acquire(instance, new()) : null;
        var lease = startupLease ?? initializationLease!;
        lease.VerifyHeld(instance);
        RequireEmpty();
        var state = RuntimeStorage.Initialize(instance, lease);
        return startupLease is null ? new(instance) : state;

        void RequireEmpty()
        {
            if (Directory.EnumerateFileSystemEntries(instance.RuntimeRoot).Any(entry =>
                Path.GetFileName(entry) is not ("instance.json" or "instance.lock") && !IsDesktopProfile(entry)))
                throw new IOException("runtime_not_uninitialized");
        }
    }

    private void Initialize()
    {
        Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(_layout.State));
        Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(_layout.Data));
        foreach (var suffix in Sidecars) PhysicalPathPolicy.NormalizeWithoutLinks(DatabasePath + suffix);
        var receipt = ReadReceipt();
        var finalizeReceipt = receipt is null || receipt.PendingReason is not null;
        if (receipt?.PendingReason is not null)
        {
            if (InspectRecovery() is { } recovered && recovered.PreservedDatabase == receipt.ArchiveName && recovered.Reason == receipt.PendingReason)
                _recovery = recovered;
            else
            {
                Preserve(receipt);
                _recovery = Create(receipt.PendingReason, receipt.ArchiveName);
            }
        }
        else if (InspectRecovery() is { } current) _recovery = current;
        else if (receipt is null && !Sidecars.Any(suffix => File.Exists(DatabasePath + suffix)) && !_layout.HasUserState())
            _recovery = Create(null, null);
        else
        {
            var reason = File.Exists(DatabasePath) ? "database_corrupt" : "database_missing";
            var archive = Sidecars.Any(suffix => File.Exists(DatabasePath + suffix))
                ? $"nexus.db.corrupt.{DateTime.UtcNow:yyyyMMddTHHmmssfffffffZ}.{Guid.NewGuid():N}" : null;
            var pending = new Receipt(_instance.InstanceId, reason, archive);
            if (archive is not null)
            {
                WriteReceipt(pending);
                Preserve(pending);
                finalizeReceipt = true;
            }
            _recovery = Create(reason, archive);
        }
        if (finalizeReceipt) WriteReceipt(new(_instance.InstanceId, null, null));
        using var connection = Connect(DatabasePath, SqliteOpenMode.ReadWrite);
        if (_recovery.Reason is not null)
            _historyRebuildPending = Equals(Scalar(connection, "SELECT history_rebuild_pending FROM state_identity WHERE singleton=1;"), 1L) ? 1 : 0;
    }

    private NexusStateRecovery? InspectRecovery()
    {
        try
        {
            using (var file = new FileStream(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Span<byte> header = stackalloc byte[16];
                if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
                    !header.SequenceEqual("SQLite format 3\0"u8)) return null;
            }
            using var connection = Connect(DatabasePath, SqliteOpenMode.ReadOnly);
            if (!Equals(Scalar(connection, "PRAGMA quick_check(1);"), "ok")) return null;
            DatabaseInspector.VerifyIdentity(connection, InstanceId);
            DatabaseSchema.VerifyCatalog(connection);
            return ReadRecovery(connection);
        }
        catch (FileNotFoundException) { return null; }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 14 or 26) { return null; }
    }

    private NexusStateRecovery Create(string? reason, string? archive)
    {
        // An interrupted initialization leaves the owned stage outside the live database name.
        Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(_layout.Temp));
        var stage = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(_layout.Temp, "state-" + Guid.NewGuid().ToString("N") + ".db"));
        using (var connection = Connect(stage, SqliteOpenMode.ReadWriteCreate))
        {
            DatabaseConnections.SetDurability(connection, true);
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = DatabaseSchema.Sql + $"""
                PRAGMA application_id={ApplicationId};
                PRAGMA user_version={Version};
                INSERT INTO state_identity VALUES (1,$instance,{Version},$reason,$archive,NULL,$rebuild);
                """;
            command.Parameters.AddWithValue("$instance", _instance.InstanceId.ToString("D"));
            command.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
            command.Parameters.AddWithValue("$archive", (object?)archive ?? DBNull.Value);
            command.Parameters.AddWithValue("$rebuild", reason is null ? 0 : 1);
            command.ExecuteNonQuery();
            if (OperatingSystem.IsWindows()) Secrets.CredentialIdentity.Initialize(_instance, connection, transaction);
            HostSettingsRows.Insert(connection, transaction, new(0, NexusPipeline.Core.Settings.HostSettings.Default));
            HostSettingsRows.Execute(connection, transaction, "INSERT INTO settings_current(singleton,revision) VALUES(1,0);");
            HostSettingsRows.Execute(connection, transaction, "INSERT INTO startup_registration_current VALUES(1,NULL);");
            transaction.Commit();
        }
        File.Move(stage, DatabasePath);
        return new(reason, archive, null);
    }

    internal async Task RebuildHistoryAsync(CancellationToken stopping)
    {
        if (!HistoryRebuildPending) return;
        foreach (var (summary, path) in Execution.RunSummaryArchive.ReadForRebuild(_instance, stopping))
        {
            Write((connection, transaction) =>
            {
                Execution.RunSummaryArchive.Index(connection, transaction, summary, path);
                return 0;
            });
            await Task.Yield();
        }
        stopping.ThrowIfCancellationRequested();
        Write((connection, transaction) =>
        {
            using var command = DatabaseConnections.Command(connection, transaction,
                "UPDATE state_identity SET history_rebuild_pending=0 WHERE singleton=1;");
            command.ExecuteNonQuery();
            return 0;
        });
        Volatile.Write(ref _historyRebuildPending, 0);
        NotifyAdmissionChanged();
    }

    private void Preserve(Receipt pending)
    {
        if (pending.ArchiveName is null) return;
        foreach (var suffix in Sidecars)
        {
            var original = PhysicalPathPolicy.NormalizeWithoutLinks(DatabasePath + suffix);
            var archived = PhysicalPathPolicy.NormalizeWithoutLinks(System.IO.Path.Combine(_layout.State, pending.ArchiveName + suffix));
            if (File.Exists(original)) File.Move(original, archived);
        }
    }

    private Receipt? ReadReceipt()
    {
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(_layout.StateReceipt);
        if (!File.Exists(path)) return null;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > 4096) throw new IOException("state_receipt_unrecognized");
        var receipt = JsonSerializer.Deserialize<Receipt>(input, RuntimeConfigStore.Json);
        if (receipt is null || receipt.InstanceId != _instance.InstanceId ||
            receipt.PendingReason is not (null or "database_corrupt" or "database_missing") ||
            receipt.ArchiveName is { } archive && (System.IO.Path.GetFileName(archive) != archive || !archive.StartsWith("nexus.db.corrupt.", StringComparison.Ordinal)))
            throw new IOException("state_receipt_unrecognized");
        return receipt;
    }

    private void WriteReceipt(Receipt receipt) => RuntimeConfigStore.Replace(_layout.StateReceipt, RuntimeConfigStore.Encode(receipt));

    private NexusStateRecovery ReadRecovery(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT instance_id,format_version,recovery_reason,preserved_database,recovery_acknowledged_at FROM state_identity WHERE singleton=1;";
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetString(0) != _instance.InstanceId.ToString("D") || row.GetInt32(1) != Version)
            throw new IOException("state_database_instance_mismatch");
        return new(row.IsDBNull(2) ? null : row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3),
            row.IsDBNull(4) ? null : DateTimeOffset.ParseExact(row.GetString(4), "O", CultureInfo.InvariantCulture));
    }

    internal SqliteConnection Open()
    {
        RuntimeLease?.VerifyHeld(_instance);
        return DatabaseConnections.Open(DatabasePath, readOnly: _readOnly);
    }

    internal static SqliteConnection OpenCurrent(RuntimeInstance instance, bool readOnly)
    {
        var path = DatabaseLayout.RuntimePath(instance);
        if (!File.Exists(PhysicalPathPolicy.NormalizeWithoutLinks(path))) throw new IOException("state_database_missing");
        SqliteConnection? connection = null;
        try
        {
            connection = DatabaseConnections.Open(path, readOnly);
            DatabaseInspector.VerifyIdentity(connection, instance.InstanceId);
            return connection;
        }
        catch (SqliteException error)
        {
            connection?.Dispose();
            throw new IOException("unrecognized_or_corrupt_database", error);
        }
        catch { connection?.Dispose(); throw; }
    }

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            if (mode != SqliteOpenMode.ReadOnly && !Equals(Scalar(connection, "PRAGMA journal_mode=WAL;"), "wal"))
                throw new IOException("state_database_wal_required");
            DatabaseConnections.Configure(connection, mode == SqliteOpenMode.ReadOnly);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    internal T Write<T>(Func<SqliteConnection, SqliteTransaction, T> operation, bool durable = false)
    {
        if (_readOnly) throw new IOException("maintenance_observation_is_read_only");
        RuntimeLease?.VerifyHeld(_instance);
        using var lease = _writer.Enter();
        var borrowed = DatabaseWriteScope.Borrow(DatabasePath);
        using var opened = borrowed is null ? DatabaseConnections.Open(DatabasePath) : null;
        var connection = borrowed ?? opened!;
        if (durable) DatabaseConnections.SetDurability(connection, true);
        try { return WriteInside(connection, operation, durable); }
        finally { if (durable) DatabaseConnections.SetDurability(connection, false); }
    }

    private T WriteInside<T>(SqliteConnection connection, Func<SqliteConnection, SqliteTransaction, T> operation, bool durable)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        using var changes = new DatabaseChanges(connection);
        var committed = false;
        try
        {
            T result;
            using (new DatabaseTransactionContext(DatabasePath, connection, transaction, durable))
                result = operation(connection, transaction);
            var versioned = (changes.Domains & (DatabaseDomain.Runtime | DatabaseDomain.Extensions | DatabaseDomain.System)) != 0 ||
                changes.ControlStatistics != 0;
            // An odd sequence keeps readers from reusing cached facts during COMMIT and version publication.
            if (versioned) Interlocked.Increment(ref _committedReadSequence);
            try
            {
                Profiles.Commit(connection, transaction, () => RuntimeConfigStore.Commit(transaction, () => CommitPublication(() =>
                {
                    CommitChanges(transaction, changes);
                    committed = true;
                })));
            }
            finally { if (versioned) Interlocked.Increment(ref _committedReadSequence); }
            ExtensionAssets.PublishCommitted(connection, transaction);
            if (changes.Domains != 0)
            {
                Changes.Pulse();
                if ((changes.ControlStatistics & ControlStatisticsFields.Pending) != 0) OperationsChanged.Pulse();
                if (changes.SchedulePlansChanged) Interlocked.Increment(ref _schedulePlanRevision);
                if (changes.SchedulePlansChanged || (changes.ControlStatistics & (ControlStatisticsFields.Catalog | ControlStatisticsFields.Settings)) != 0)
                    ScheduleChanged.Pulse();
                if (changes.RetentionChanged) RetentionChanged.Pulse();
                Committed?.Invoke();
            }
            return result;

            void CommitPublication(Action commit)
            {
                if (OperatingSystem.IsWindows() && Secrets.SecretBindingManifest.HasChanges(transaction))
                {
                    if (!durable) throw new IOException("secret_binding_publication_requires_durable_transaction");
                    new Secrets.SecretBindingManifest(_instance).Commit(connection, transaction, commit);
                }
                else commit();
            }
        }
        finally
        {
            if (!committed)
            {
                try { Profiles.DiscardUncommitted(transaction); }
                finally { ExtensionAssets.DiscardUncommitted(transaction); }
            }
        }
    }

    internal ControlStatisticsVersion? ReadControlVersion() =>
        ReadCommittedVersion(static database => database._controlStatisticsVersion);

    internal DatabaseVersion? ReadInstallationVersion(DatabaseDomain domains) =>
        ReadCommittedVersion(database => DatabaseVersion.Read(database, null, domains));

    private T? ReadCommittedVersion<T>(Func<NexusStateDatabase, T> read) where T : struct
    {
        var sequence = Interlocked.Read(ref _committedReadSequence);
        if ((sequence & 1) != 0) return null;
        var result = read(this);
        return Interlocked.Read(ref _committedReadSequence) == sequence ? result : null;
    }

    private void CommitChanges(SqliteTransaction transaction, DatabaseChanges changes)
    {
        // A busy COMMIT leaves the transaction active; retry it without repeating the operation.
        for (var attempt = 0; ; attempt++)
        {
            try { transaction.Commit(); break; }
            catch (SqliteException error) when (error.SqliteErrorCode == 5 && attempt < 2)
            { Thread.Sleep(50); }
        }
        if (changes.Domains != 0)
        {
            ConfigurationCleanup.Record(changes.Rows);
            if (changes.ControlStatistics != 0)
                _controlStatisticsVersion = _controlStatisticsVersion.Advance(changes.ControlStatistics);
            for (var index = 0; index < DatabaseLayout.Domains.Length; index++)
                if ((changes.Domains & DatabaseLayout.Domains[index]) != 0) Interlocked.Increment(ref _domainSequences[index]);
            Interlocked.Increment(ref _commitSequence);
        }
    }

    internal long DomainSequence(DatabaseDomain domain) => Interlocked.Read(ref _domainSequences[Array.IndexOf(DatabaseLayout.Domains, domain)]);

    internal NexusStateRecovery ConfirmRecovery()
    {
        lock (_recoveryConfirmation)
        {
            var current = Recovery;
            if (!current.RequiresConfirmation) return current;
            var now = DateTimeOffset.UtcNow;
            Write((connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE state_identity SET recovery_acknowledged_at=$at WHERE singleton=1 AND recovery_acknowledged_at IS NULL;";
                command.Parameters.AddWithValue("$at", now.ToString("O", CultureInfo.InvariantCulture));
                if (command.ExecuteNonQuery() != 1) throw new IOException("state_recovery_confirmation_unknown");
                return 0;
            }, durable: true);
            Volatile.Write(ref _recovery, current with { AcknowledgedAt = now });
            NotifyAdmissionChanged();
            return Recovery;
        }
    }

    internal (bool Busy, int LogFrames, int CheckpointedFrames) CheckpointPassive()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new IOException("state_checkpoint_unavailable");
        return (row.GetInt32(0) != 0, row.GetInt32(1), row.GetInt32(2));
    }

    private static bool IsDesktopProfile(string entry) =>
        StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(entry), RuntimeInstance.DesktopProfileDirectory) &&
        (File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    public DatabaseSettings ReadSettings()
    {
        using var connection = DatabaseConnections.Open(DatabasePath);
        return new(Convert.ToString(DatabaseConnections.Scalar(connection, "PRAGMA main.journal_mode;"), CultureInfo.InvariantCulture)!,
            Convert.ToInt64(DatabaseConnections.Scalar(connection, "PRAGMA main.synchronous;"), CultureInfo.InvariantCulture),
            Convert.ToInt64(DatabaseConnections.Scalar(connection, "PRAGMA foreign_keys;"), CultureInfo.InvariantCulture),
            Convert.ToString(DatabaseConnections.Scalar(connection, "SELECT sqlite_version();"), CultureInfo.InvariantCulture)!);
    }

    public OperationAcceptance Accept(OperationIdentity identity, DateTimeOffset acceptedAt)
        => Write((connection, transaction) => OperationRows.Accept(connection, transaction, identity, acceptedAt));

    public DatabaseBackup BackupTo(string destinationPath) =>
        DatabaseBackupStore.Create(this, destinationPath);

    internal static void CopySnapshot(string sourcePath, string destination)
    {
        using var source = DatabaseConnections.Open(sourcePath, readOnly: true, allowPooling: false);
        CopySnapshot(source, destination);
    }

    private static void CopySnapshot(SqliteConnection source, string destination)
    {
        destination = PhysicalPathPolicy.NormalizeWithoutLinks(destination);
        using (new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = destination, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        target.Open();
        source.BackupDatabase(target);
        _ = Scalar(target, "PRAGMA journal_mode=DELETE;");
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
