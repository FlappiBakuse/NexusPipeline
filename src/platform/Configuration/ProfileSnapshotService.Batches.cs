using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed partial class ProfileSnapshotService
{
    internal sealed partial class Revisions
    {
        internal FileTreeSnapshot[] CaptureImportTrees(IReadOnlyList<ConfigurationTarget> targets,
            IReadOnlyDictionary<string, string> required, CancellationToken cancellation)
        {
            var budget = SnapshotBudget.Default;
            long bytes = 0;
            var count = 0;
            var result = new FileTreeSnapshot[targets.Count];
            for (var index = 0; index < targets.Count; index++)
            {
                var target = targets[index];
                var root = PathGuard.Resolve(target.TargetPath, target.TargetPath);
                var entries = new List<FileTreeEntry>();
                if (OwnedDirectoryTree.Attributes(root) is null)
                    throw new ConfigurationException("configuration_import_source_missing");
                Capture(root, "", entries);
                if (required.TryGetValue(target.Address.ResourceId, out var file) &&
                    !entries.Any(item => item.Kind == FileObjectKind.File && item.RelativePath == file))
                    throw new ConfigurationException("configuration_import_source_missing");
                result[index] = FileTreePolicy.Freeze(new(entries[0].Kind, entries.ToArray()));

                void Capture(string path, string relative, List<FileTreeEntry> files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++count > budget.MaximumEntries) throw new ConfigurationException("configuration_import_limit");
                    if (relative.Length != 0) PhysicalPathPolicy.ValidateRelativePath(relative);
                    path = PathGuard.Resolve(root, path);
                    if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                    {
                        files.Add(new(relative, FileObjectKind.Directory, 0, null));
                        foreach (var child in Directory.EnumerateFileSystemEntries(path))
                            Capture(child, Path.GetRelativePath(root, child).Replace(Path.DirectorySeparatorChar, '/'), files);
                        return;
                    }
                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                    var length = source.Length;
                    bytes = checked(bytes + length);
                    if (bytes > budget.MaximumTotalBytes)
                        throw new ConfigurationException("configuration_import_limit");
                    var content = _blobs.CaptureFile(source, length, cancellation);
                    files.Add(new(relative, FileObjectKind.File, length, content.Sha256));
                }
            }
            return result;
        }

        public static OperationIdentity Identity(Guid operationId, string subject, ConfigurationRevisionBatch batch)
        {
            batch = RevisionBatchPolicy.Freeze(batch);
            var kind = SourceDigest(batch) is null ? "configuration.save-batch" :
                batch.Changes.All(change => change.Kind == ConfigurationUpdateKind.Manual) ? "configuration.import-batch" :
                throw new ConfigurationException("configuration_batch_source_invalid");
            return new(operationId, subject, Digest(batch), kind);
        }

        public PreparedConfigurationBatch Prepare(ConfigurationRevisionBatch batch)
        {
            batch = RevisionBatchPolicy.Freeze(batch);
            var items = new List<PreparedConfigurationRevision>();
            try
            {
                foreach (var change in batch.Changes) items.Add(Prepare(change));
                return new(_instance, batch, items);
            }
            catch { for (var index = items.Count - 1; index >= 0; index--) items[index].Dispose(); throw; }
        }

        internal ConfigurationBatchResult? LookupImported(Guid operationId, string subject,
            IReadOnlyList<(ConfigurationAddress Address, string Digest)> sources)
        {
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "SELECT subject_id,operation_kind,status FROM main.operations WHERE operation_id=$operation;";
            command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
            using (var row = command.ExecuteReader())
            {
                if (!row.Read()) return null;
                if (row.GetString(0) != subject || row.GetString(1) != "configuration.import-batch" || row.GetString(2) != "completed")
                    throw new OperationConflictException();
            }
            var stored = ConfigurationBatchReceipt.Read(connection, transaction, operationId);
            if (stored.SourceRequestDigest != SourceDigest(sources) ||
                !stored.Items.Select(item => item.Address).SequenceEqual(sources.Select(item => item.Address)))
                throw new OperationConflictException();
            return ReadResult(connection, transaction, operationId, stored);
        }

        public ConfigurationBatchResult Commit(OperationIdentity operation, PreparedConfigurationBatch prepared, DateTimeOffset acceptedAt) =>
            CommitChecked(operation, prepared, acceptedAt, null, null);

        internal ConfigurationBatchResult CommitChecked(OperationIdentity operation, PreparedConfigurationBatch prepared,
            DateTimeOffset acceptedAt, Action? requireCurrent,
            IReadOnlyDictionary<ConfigurationAddress, AutomationPath>? upstream) =>
            prepared.Use((batch, manifests) =>
            {
                if (prepared.InstanceId != _instance.InstanceId || prepared.RuntimeRoot != _instance.RuntimeRoot)
                    throw new IOException("configuration_preparation_instance_unbound");
                RequireIdentity(operation, batch);
                requireCurrent?.Invoke();
                return _database.Write((connection, transaction) =>
                {
                    var accepted = OperationRows.Accept(connection, transaction, operation, acceptedAt);
                    if (!accepted.IsNew) return ReadResult(connection, transaction, operation.OperationId, batch);
                    requireCurrent?.Invoke();
                    var published = PublishInside(connection, transaction, operation.OperationId, batch, manifests, upstream);
                    requireCurrent?.Invoke();
                    DatabaseConnections.Execute(connection, transaction,
                        "UPDATE main.operations SET status='completed' WHERE operation_id=$0;", operation.OperationId);
                    return published;
                }, durable: true);
            });

        internal ConfigurationBatchResult PublishInside(SqliteConnection connection, SqliteTransaction transaction, Guid operationId,
            ConfigurationRevisionBatch batch, IReadOnlyList<BlobReference> manifests,
            IReadOnlyDictionary<ConfigurationAddress, AutomationPath>? upstream)
        {
            var items = ImmutableArray.CreateBuilder<ConfigurationSaveResult>(batch.Changes.Length);
            for (var index = 0; index < batch.Changes.Length; index++)
            {
                var change = batch.Changes[index];
                var (saved, changed, delta) = Publish(connection, transaction, change, manifests[index], upstream?.GetValueOrDefault(change.Address));
                items.Add(new(operationId, saved, delta, IsNew: true) { HasChanges = changed });
            }
            var result = new ConfigurationBatchResult(operationId, items.MoveToImmutable(), true);
            ConfigurationBatchReceipt.Write(connection, transaction, operationId, new(SourceDigest(batch),
                result.Items.Select(item => new BatchResultItem(item.Saved.Address, item.Saved.Revision, item.HasChanges)).ToArray()));
            return result;
        }

        internal ConfigurationBatchResult ReadResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId, ConfigurationRevisionBatch batch)
        {
            var stored = ConfigurationBatchReceipt.Read(connection, transaction, operationId);
            if (stored.SourceRequestDigest != SourceDigest(batch) || !stored.Items.Select(row => row.Address).SequenceEqual(batch.Changes.Select(change => change.Address)))
                throw new IOException("configuration_batch_result_unrecognized");
            var result = ReadResult(connection, transaction, operationId, stored);
            RequireResult(result, batch);
            return result;
        }

        internal ConfigurationBatchResult ReadResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId) =>
            ReadResult(connection, transaction, operationId, ConfigurationBatchReceipt.Read(connection, transaction, operationId));

        private ConfigurationBatchResult ReadResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId,
            BatchResultMetadata stored) => new(operationId, stored.Items.Select(row => ReadSavedResult(connection, transaction,
                operationId, row.Address, row.Revision, row.Changed)).ToImmutableArray(), false);

        private static void RequireIdentity(OperationIdentity operation, ConfigurationRevisionBatch batch)
        { if (operation != Identity(operation.OperationId, operation.SubjectId, batch)) throw new OperationConflictException(); }

        private static void RequireResult(ConfigurationBatchResult result, ConfigurationRevisionBatch batch)
        {
            for (var index = 0; index < batch.Changes.Length; index++)
            {
                var change = batch.Changes[index]; var item = result.Items[index];
                if (item.Saved.Address != change.Address || item.Saved.Revision != change.ExpectedRevision + (item.HasChanges ? 1 : 0) ||
                    !item.HasChanges && change.Kind != ConfigurationUpdateKind.Repair || item.Saved.Contract != change.Contract ||
                    item.Saved.Tree.Shape != change.Tree.Shape || !item.Saved.Tree.Entries.SequenceEqual(change.Tree.Entries))
                    throw new IOException("configuration_batch_result_unrecognized");
            }
        }
        private static string Digest(ConfigurationRevisionBatch batch) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(batch, null)));

        private static string? SourceDigest(ConfigurationRevisionBatch batch)
        {
            if (batch.Changes.All(change => change.SourceRequestDigest is null)) return null;
            if (batch.Changes.Any(change => change.SourceRequestDigest is null)) throw new ConfigurationException("configuration_batch_source_invalid");
            return SourceDigest(batch.Changes.Select(change => (change.Address, change.SourceRequestDigest!)).ToArray());
        }

        private static string SourceDigest(IReadOnlyList<(ConfigurationAddress Address, string Digest)> sources) =>
            Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(sources.Select(source => new { source.Address, source.Digest }).ToArray(), null)));
    }
}

internal sealed record BatchResultItem(ConfigurationAddress Address, long Revision, bool Changed);
internal sealed record BatchResultMetadata(string? SourceRequestDigest, IReadOnlyList<BatchResultItem> Items);

internal static class ConfigurationBatchReceipt
{
    internal static void Write(SqliteConnection connection, SqliteTransaction transaction, Guid operationId, BatchResultMetadata result)
    {
        var json = JsonSerializer.Serialize(result, RuntimeDocumentFile.Json);
        var written = DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO operation_deduplication(subject,operation_id,request_digest,receipt_json)
            SELECT subject_id,operation_id,request_digest,$1 FROM operations WHERE operation_id=$0;
            """, operationId.ToString("D"), json);
        if (written != 1) throw new IOException("configuration_batch_operation_unbound");
    }

    internal static BatchResultMetadata Read(SqliteConnection connection, SqliteTransaction transaction, Guid operationId) =>
        Find(connection, transaction, operationId) ?? throw new IOException("configuration_batch_result_missing");

    internal static (BatchResultItem Item, string? SourceDigest) ReadSingle(SqliteConnection connection,
        SqliteTransaction transaction, Guid operationId)
    {
        var result = Read(connection, transaction, operationId);
        if (result.Items.Count != 1) throw new IOException("configuration_operation_result_unrecognized");
        return (result.Items[0], result.SourceRequestDigest);
    }

    internal static BatchResultMetadata? Find(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT receipt_json FROM operation_deduplication WHERE operation_id=$0;", operationId.ToString("D"));
        if (command.ExecuteScalar() is not string json) return null;
        BatchResultMetadata? result;
        try { result = JsonSerializer.Deserialize<BatchResultMetadata>(json, RuntimeDocumentFile.Json); }
        catch (JsonException error) { throw new IOException("configuration_batch_result_unrecognized", error); }
        if (result?.Items is not { Count: >= 1 and <= 32 } items ||
            result.SourceRequestDigest is { } digest && !FileTreePolicy.Digest(digest) ||
            items.Any(item => item?.Address is null || item.Revision is < 1 or > 9007199254740991) ||
            items.Select(item => item.Address.BindingId).Distinct().Count() != 1 ||
            !items.Select(item => item.Address.ResourceId).SequenceEqual(items.Select(item => item.Address.ResourceId).Distinct()
                .Order(StringComparer.Ordinal)))
            throw new IOException("configuration_batch_result_unrecognized");
        return result;
    }
}
