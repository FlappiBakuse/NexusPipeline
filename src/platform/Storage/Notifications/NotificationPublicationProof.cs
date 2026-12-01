using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

internal sealed class NotificationPublicationProof : IDisposable
{
    private const DatabaseDomain Domains = NotificationPublicationInventory.Domains;
    private readonly object _gate = new();
    private readonly NotificationHistoryPlans _plans = new();
    private readonly NotificationPlanCache _packed = new();
    private DirectoryAttributeProtection? _paths;
    private VerifiedHistory? _current;
    private bool _disposed;

    internal static bool CanAppend(NotificationPublicationDocument document) =>
        document.Request.Change is NotificationCatalogChange.Limit or NotificationCatalogChange.Reorder ||
        document.Request.Change == NotificationCatalogChange.Save && document.Secrets.All(field => field.Disposition == SecretDisposition.Keep);

    internal DirectoryAttributeScope HoldPaths(RuntimeInstance instance)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return DirectoryAttributeScope.Enter(_paths ??= DirectoryAttributeProtection.Acquire(instance));
        }
    }

    [SupportedOSPlatform("windows")]
    internal AppendObservation Inspect(RuntimeInstance instance, StateDatabase database, ContractReader contracts, bool mayAppend)
    {
        var writer = DatabaseWriteScope.Borrow(database.DatabasePath)!;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var files = new PublicationFileProtection(instance);
            try
            {
                using var snapshot = DatabaseConnections.BeginRead(writer, Domains);
                var mark = ReadMark(database, writer, snapshot);
                var access = NotificationPlanAccess.Current(instance)!;
                access.ProtectActive(writer, snapshot, _packed);
                var appendAllowed = mayAppend && !HasPublicationTriggers(writer, snapshot);
                if (_current is { } verified && verified.Mark == mark)
                {
                    verified.Files.Protect(files);
                }
                else
                {
                    ReleaseHistory();
                    var retained = new PublicationFiles(instance);
                    try
                    {
                        var audit = Audit(instance, database, contracts, writer, snapshot, files, retained, _plans);
                        if (retained.Complete)
                            _current = new(mark, retained, audit.Cursor, audit.HasPending);
                        else retained.Dispose();
                    }
                    catch { retained.Dispose(); throw; }
                }

                snapshot.Commit();
                access.RetainActive(_packed);
                var proof = appendAllowed && _current is { HasPending: false } trusted ? trusted : null;
                return new(proof, mark, files);
            }
            catch
            {
                ReleaseHistory();
                _packed.Dispose();
                files.Dispose();
                throw;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    internal static void RequireAcceptance(RuntimeInstance instance, StateDatabase database, ContractReader contracts,
        AppendObservation observed, SqliteConnection writer, SqliteTransaction transaction)
    {
        // BEGIN IMMEDIATE excludes other writers while the accepted history version and the operation are checked.
        if (ReadMark(database, writer, transaction) != observed.Mark)
        {
            NotificationPlanAccess.Current(instance)!.ProtectActive(writer, transaction);
            Audit(instance, database, contracts, writer, transaction, observed.Files);
        }
    }

    [SupportedOSPlatform("windows")]
    internal static void RequirePublication(RuntimeInstance instance, StateDatabase database, ContractReader contracts,
        AppendObservation observed, SqliteConnection writer, SqliteTransaction transaction)
    {
        // Acceptance and secret preparation can commit on the scoped writer before this final transaction.
        if (!ReferenceEquals(writer.Handle, observed.Mark.Handle) ||
            DatabaseVersion.Read(database, writer, Domains, transaction) != observed.Mark.Version)
        {
            NotificationPlanAccess.Current(instance)!.ProtectActive(writer, transaction);
            Audit(instance, database, contracts, writer, transaction, observed.Files);
        }
    }

    internal static void VerifyCompletedAppend(RuntimeInstance instance, StateDatabase database, ContractReader contracts,
        AppendObservation observed, NotificationPublicationSnapshot publication, SqliteConnection writer, SqliteTransaction transaction)
    {
        if (observed.Proof is VerifiedHistory history)
            _ = new NotificationPublicationInventory(instance, database, contracts)
                .VerifyAppend(writer, transaction, publication, history.Cursor);
    }

    [SupportedOSPlatform("windows")]
    internal NotificationTaskCatalog PublishAppend(StateDatabase database,
        AppendObservation observed, NotificationPublicationSnapshot publication, int planWrites, Func<NotificationTaskCatalog> publish)
    {
        var result = publish();
        if (observed.Proof is not VerifiedHistory history) return result;
        var writer = DatabaseWriteScope.Borrow(database.DatabasePath)!;
        lock (_gate)
        {
            if (!ReferenceEquals(history, _current)) return result;
            try
            {
                var mark = ReadMark(database, writer, transaction: null);
                var newTask = publication.Document.Request is { Change: NotificationCatalogChange.Save, ExpectedTaskRevision: 0 } ? 1 : 0;
                var changes = 5 + newTask + publication.Before.Document.Tasks.Length + publication.After.Document.Tasks.Length +
                    5 * publication.Document.Secrets.Length + planWrites;
                var expected = observed.Mark with { Sequence = observed.Mark.Sequence + 1, Changes = observed.Mark.Changes + changes };
                if (mark != expected)
                {
                    ReleaseHistory();
                    return result;
                }

                // The append verifies the exact completed rows on this writer inside the transaction which commits them.
                // The unchanged writer, domain versions, commit sequence and row count bind that result to the cache.
                var cursor = new NotificationCatalogCursor(publication.After.Catalog.Revision, publication.After.Reference);
                if (history.Files.Complete)
                    _current = new(mark, history.Files, cursor, false);
                else ReleaseHistory();
                return result;
            }
            catch
            {
                ReleaseHistory();
                throw;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static (NotificationCatalogCursor? Cursor, bool HasPending) Audit(RuntimeInstance instance, StateDatabase database,
        ContractReader contracts, SqliteConnection writer, SqliteTransaction transaction, PublicationFileProtection files,
        PublicationFiles? retained = null, NotificationHistoryPlans? plans = null)
    {
        using var capture = BlobReadScope.Capture(instance, path =>
        {
            files.Retain(path);
            retained?.Retain(path);
        });
        return new NotificationPublicationInventory(instance, database, contracts).VerifyInside(writer, transaction, capture, plans);
    }

    private static HistoryMark ReadMark(StateDatabase database, SqliteConnection connection, SqliteTransaction? transaction)
    {
        var version = DatabaseVersion.Read(database, connection, Domains, transaction);
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT total_changes();");
        return new(connection.Handle!, version, database.CommitSequence, (long)command.ExecuteScalar()!);
    }

    private static bool HasPublicationTriggers(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE type='trigger' AND tbl_name IN ('operations','recovery_index_state'))
            OR EXISTS(SELECT 1 FROM notifications.sqlite_schema WHERE type='trigger' AND tbl_name IN
                ('notification_publications','notification_publication_outcomes','notification_catalog_current','notification_catalog_tasks',
                 'notification_publication_fields'))
            OR EXISTS(SELECT 1 FROM system.sqlite_schema WHERE type='trigger' AND tbl_name IN ('secret_fields','secret_mutations'));
            """);
        return (long)command.ExecuteScalar()! != 0;
    }

    internal void Invalidate()
    {
        lock (_gate)
        {
            ReleaseHistory();
            _packed.Dispose();
        }
    }

    private void ReleaseHistory()
    {
        _current?.Files.Dispose();
        _current = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            ReleaseHistory();
            _plans.Clear();
            _packed.Dispose();
            _paths?.Dispose();
        }
    }

    internal sealed record AppendObservation(object? Proof, HistoryMark Mark, PublicationFileProtection Files) : IDisposable
    {
        public void Dispose() => Files.Dispose();
    }

    internal readonly record struct HistoryMark(SQLitePCL.sqlite3 Handle, DatabaseVersion Version, long Sequence, long Changes);

    private sealed record VerifiedHistory(HistoryMark Mark, PublicationFiles Files, NotificationCatalogCursor? Cursor, bool HasPending);

    internal sealed class PublicationFileProtection(RuntimeInstance instance) : IDisposable
    {
        private readonly string _directory = Path.Combine(instance.RuntimeRoot, "blobs", "plans");
        private readonly Dictionary<string, IDisposable> _leases = new(StringComparer.OrdinalIgnoreCase);
        private StableDirectoryLease? _namespace;

        internal void Retain(string path)
        {
            if (_leases.ContainsKey(path)) return;
            PinNamespace(path);
            _leases.Add(path, BlobReadStream.Retain(path));
        }

        internal void Verify(string path, BlobReference reference)
        {
            PinNamespace(path);
            _leases.Add(path, BlobReadStream.HoldVerifiedHistoryFile(path, reference));
        }

        private void PinNamespace(string path)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(path), _directory))
                throw new IOException("notification_history_file_unbound");
            _namespace ??= StableDirectoryLease.Acquire(_directory);
        }

        public void Dispose()
        {
            foreach (var lease in _leases.Values) lease.Dispose();
            _leases.Clear();
            _namespace?.Dispose();
            _namespace = null;
        }
    }

    private sealed class PublicationFiles(RuntimeInstance instance) : IDisposable
    {
        private readonly Dictionary<string, (IDisposable Lease, BlobReference Reference)> _retained = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _oldest = new();
        private readonly string _directory = Path.Combine(instance.RuntimeRoot, "blobs", "plans");
        private StableDirectoryLease? _namespace;
        private readonly Dictionary<string, BlobReference> _released = new(StringComparer.OrdinalIgnoreCase);
        internal bool Complete { get; private set; } = true;

        internal void Retain(string path)
        {
            if (!Complete || _retained.ContainsKey(path) || _released.ContainsKey(path)) return;
            if (_released.Count + _retained.Count >= 4096)
            {
                Complete = false;
                Dispose();
                return;
            }
            if (_retained.Count == BlobReadScope.MaximumReferences)
            {
                var name = _oldest.Dequeue();
                _retained.Remove(name, out var member);
                _released.Add(name, member.Reference);
                member.Lease.Dispose();
            }
            _namespace ??= StableDirectoryLease.Acquire(_directory);
            var lease = BlobReadStream.Retain(path, out var reference);
            _retained.Add(path, (lease, reference));
            _oldest.Enqueue(path);
        }

        internal void Protect(PublicationFileProtection files)
        {
            foreach (var path in _retained.Keys) files.Retain(path);
            foreach (var (path, reference) in _released) files.Verify(path, reference);
        }

        public void Dispose()
        {
            foreach (var member in _retained.Values) member.Lease.Dispose();
            _retained.Clear();
            _oldest.Clear();
            _released.Clear();
            _namespace?.Dispose();
            _namespace = null;
        }
    }
}
