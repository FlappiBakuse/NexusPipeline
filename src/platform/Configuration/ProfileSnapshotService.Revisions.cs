using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace NexusPipeline.Platform.Configuration;

public sealed partial class ProfileSnapshotService
{
    internal sealed partial class Revisions
    {
        private readonly RuntimeInstance _instance;
        private readonly NexusStateDatabase _database;
        private readonly RuntimePayloadStore _blobs;
        private readonly ConfigurationSnapshotCodec _codec;

        internal Revisions(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
        {
            if (instance.InstanceId != database.InstanceId || instance.RuntimeRoot != database.RuntimeRoot)
                throw new IOException("configuration_store_instance_unbound");
            _instance = instance; _database = database; _blobs = new(instance, contracts); _codec = new(_blobs);
        }

        public static OperationIdentity Identity(Guid operationId, string subject, ConfigurationRevisionChange change) =>
            new(operationId, subject, Digest(ConfigurationRevisionPolicy.Freeze(change)), "configuration.save");

        public PreparedConfigurationRevision Prepare(ConfigurationRevisionChange change)
        {
            change = ConfigurationRevisionPolicy.Freeze(change);
            RuntimeTreeTransfer.ValidateArchive(new(change.Tree, [], change.Tree.Entries.Where(entry => entry.Kind == FileObjectKind.File)
                .Select(entry => new BlobReference($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!)).Distinct().ToArray()));
            var held = new List<IDisposable>();
            try
            {
                var manifest = _codec.Write(change.Tree);
                foreach (var entry in change.Tree.Entries.Where(entry => entry.Kind == FileObjectKind.File).DistinctBy(entry => (entry.Sha256, entry.SizeBytes)))
                    held.Add(_blobs.OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!)));
                held.Add(_blobs.OpenVerified(manifest));
                return new(_instance, change, manifest, held);
            }
            catch { for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose(); throw; }
        }

        public ConfigurationSaveResult Commit(OperationIdentity operation, ConfigurationRevisionChange change, DateTimeOffset acceptedAt)
        {
            var replay = Lookup(operation, change);
            if (replay is not null) return replay;
            using var prepared = Prepare(change);
            return Commit(operation, prepared, acceptedAt);
        }

        public ConfigurationSaveResult Commit(OperationIdentity operation, PreparedConfigurationRevision prepared, DateTimeOffset acceptedAt) =>
            prepared.Use((change, manifest) =>
            {
                if (prepared.InstanceId != _instance.InstanceId || prepared.RuntimeRoot != _instance.RuntimeRoot)
                    throw new IOException("configuration_preparation_instance_unbound");
                RequireIdentity(operation, change);
                return _database.Write((connection, transaction) => CommitInside(connection, transaction, operation, change, manifest, acceptedAt),
                    durable: true);
            });

        internal ConfigurationSaveResult CommitPatch(DocumentPatch patch, DateTimeOffset acceptedAt,
            CancellationToken cancellation, Action? requireCurrent = null)
        {
            var replay = Lookup(patch.Operation, patch.Change);
            if (replay is not null) return replay;
            _blobs.PersistContent(patch.Bytes, cancellation);
            requireCurrent?.Invoke();
            return Commit(patch.Operation, patch.Change, acceptedAt);
        }

        internal ConfigurationSaveResult CommitInside(SqliteConnection connection, SqliteTransaction transaction, OperationIdentity operation,
            ConfigurationRevisionChange change, BlobReference manifest, DateTimeOffset acceptedAt)
        {
            RequireIdentity(operation, change);
            var accepted = OperationRows.Accept(connection, transaction, operation, acceptedAt);
            if (!accepted.IsNew) return ReadSaveResult(connection, transaction, operation.OperationId);
            var (next, changed, delta) = Publish(connection, transaction, change, manifest, null);
            ConfigurationBatchReceipt.Write(connection, transaction, operation.OperationId,
                new(change.SourceRequestDigest, [new(change.Address, next.Revision, changed)]));
            DatabaseConnections.Execute(connection, transaction,
                "UPDATE main.operations SET status='completed' WHERE operation_id=$0;", operation.OperationId);
            return new(operation.OperationId, next, delta, IsNew: true) { HasChanges = changed };
        }

        internal (ConfigurationRevision Saved, bool Changed, FileTreeDelta Delta) Publish(SqliteConnection connection, SqliteTransaction transaction,
            ConfigurationRevisionChange change, BlobReference manifest, NexusPipeline.Core.Automation.AutomationPath? upstream)
        {
            var binding = ConfigurationRevisionRows.Binding(_database, transaction, change.Address.BindingId);
            if (binding.Revision != change.ExpectedBindingRevision) throw new ConfigurationException("configuration_binding_revision_conflict");
            var before = ConfigurationRevisionRows.Current(connection, transaction, change.Address, _codec, _database.Profiles)?.Revision;
            var next = ConfigurationRevisionPolicy.Next(before, change, binding.UserId, binding.ScriptId);
            var delta = FileTreeDelta.Compare(before?.Tree ?? new(FileObjectKind.Missing, []), next.Tree);
            var changed = before is null || change.Kind != ConfigurationUpdateKind.Repair || !delta.Changes.IsEmpty;
            if (changed)
            {
                if (change.Address.ResourceId == BindingConfigurationSource.ResourceId)
                {
                    var definitions = _database.AutomationConfig.ReadPublication(connection, transaction);
                    var owner = definitions.Bindings.Single(item => item.Id == change.Address.BindingId);
                    var script = definitions.Scripts.Single(item => item.Id == owner.ScriptId);
                    ConfigurationRevisionPolicy.RequireCurrentContract(next, BindingConfigurationSource.Contract(script));
                    var selected = BindingConfigurationSource.Apply(_blobs, owner, script, next.Tree).Source!;
                    _database.AutomationConfig.SetBindingSource(connection, transaction, owner.Id, selected);
                }
                ConfigurationRevisionRows.Insert(connection, transaction, next, manifest);
                _database.Profiles.Stage(connection, transaction, _database.AutomationConfig.ReadPublication(connection, transaction), next, _blobs, upstream);
            }
            return (changed ? next : before!, changed, delta);
        }

        public ConfigurationSaveResult? Lookup(OperationIdentity operation, ConfigurationRevisionChange change)
        {
            RequireIdentity(operation, ConfigurationRevisionPolicy.Freeze(change));
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            return OperationRows.ReadExisting(connection, transaction, operation) is null ? null : ReadSaveResult(connection, transaction, operation.OperationId);
        }

        internal ConfigurationSaveResult? LookupSource(Guid operationId, string subject, ConfigurationAddress address, string sourceRequestDigest)
            => LookupSource(operationId, subject, new[] { address }, sourceRequestDigest);

        internal ConfigurationSaveResult? LookupSource(Guid operationId, string subject, IReadOnlyCollection<ConfigurationAddress> addresses, string sourceRequestDigest)
        {
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            using var command = DatabaseConnections.Command(connection, transaction,
                "SELECT subject_id,operation_kind,status FROM main.operations WHERE operation_id=$0;", operationId.ToString("D"));
            using (var row = command.ExecuteReader())
            {
                if (!row.Read()) return null;
                if (row.GetString(0) != subject || row.GetString(1) != "configuration.save" || row.GetString(2) != "completed")
                    throw new OperationConflictException();
            }
            var (item, source) = ConfigurationBatchReceipt.ReadSingle(connection, transaction, operationId);
            if (source != sourceRequestDigest || !addresses.Contains(item.Address)) throw new OperationConflictException();
            return ReadSavedResult(connection, transaction, operationId, item.Address, item.Revision, item.Changed);
        }

        public ConfigurationRevision? Read(ConfigurationAddress address)
            => ReadStored(address)?.Revision;

        internal StoredConfigurationRevision? ReadStored(ConfigurationAddress address)
        {
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            var binding = ConfigurationRevisionRows.Binding(_database, transaction, address.BindingId);
            var result = ConfigurationRevisionRows.Current(connection, transaction, address, _codec, _database.Profiles);
            if (result is not null && (result.Revision.UserId != binding.UserId || result.Revision.ScriptId != binding.ScriptId))
                throw new IOException("configuration_binding_owner_changed");
            return result;
        }

        internal Stream OpenCurrentFile(ConfigurationRevision revision, FileTreeEntry entry)
            => OpenProfileFile(revision, entry) ??
                _blobs.OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!));

        internal Stream OpenSavedFile(ConfigurationRevision revision, FileTreeEntry entry) =>
            OpenProfileFile(revision, entry) ?? throw new IOException("configuration_profile_missing");

        private Stream? OpenProfileFile(ConfigurationRevision revision, FileTreeEntry entry)
        {
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            RequireCurrentRevision(connection, transaction, revision);
            return _database.Profiles.OpenCurrentFile(connection, transaction, revision, entry);
        }

        internal void FreezeProfileContent(ConfigurationRevision revision, CancellationToken cancellation)
        {
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            RequireCurrentRevision(connection, transaction, revision);
            _database.Profiles.FreezeCurrentContent(connection, transaction, revision, _blobs, cancellation);
        }

        private static void RequireCurrentRevision(SqliteConnection connection, SqliteTransaction transaction, ConfigurationRevision revision)
        {
            using var command = ConfigurationRevisionRows.KeyCommand(connection, transaction, revision.Address);
            command.CommandText = ConfigurationRevisionRows.CurrentQuery;
            if (command.ExecuteScalar() as long? != revision.Revision)
                throw new ConfigurationException("configuration_revision_conflict");
        }

        internal long? ReadCurrentRevision(ConfigurationAddress address)
        {
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var command = connection.CreateCommand();
            command.CommandText = ConfigurationRevisionRows.CurrentQuery;
            command.Parameters.AddWithValue("$binding", address.BindingId.ToString("D"));
            command.Parameters.AddWithValue("$resource", address.ResourceId);
            return command.ExecuteScalar() as long?;
        }

        internal IReadOnlyDictionary<string, long> ReadCurrentRevisions(Guid bindingId)
        {
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT resource_id,revision FROM main.config_profiles WHERE binding_id=$binding AND is_current=1;";
            command.Parameters.AddWithValue("$binding", bindingId.ToString("D"));
            using var rows = command.ExecuteReader();
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            while (rows.Read()) result.Add(rows.GetString(0), rows.GetInt64(1));
            return result;
        }

        internal void RequireReadSet(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<ConfigurationReadStamp> readSet)
        {
            if (readSet.Count == 0) return;
            var bindings = new Dictionary<Guid, (long Revision, Guid UserId, Guid ScriptId)>();
            var resources = new Dictionary<ConfigurationAddress, ConfigurationReadFiles>();
            foreach (var item in readSet)
            {
                var bindingId = item.Address.BindingId;
                if (!bindings.TryGetValue(bindingId, out var binding))
                {
                    binding = ConfigurationRevisionRows.Binding(_database, transaction, bindingId);
                    bindings.Add(bindingId, binding);
                }
                if (!resources.TryGetValue(item.Address, out var files))
                {
                    var current = ConfigurationRevisionRows.Current(connection, transaction, item.Address, _codec, _database.Profiles)?.Revision;
                    if (current is null || current.UserId != binding.UserId || current.ScriptId != binding.ScriptId)
                        throw new ConfigurationException("configuration_read_set_changed");
                    files = new(current);
                    resources.Add(item.Address, files);
                }
                if (binding.Revision != item.ExpectedBindingRevision)
                    throw new ConfigurationException("configuration_read_set_changed");
                _ = files.Require(item);
            }
        }

        private ConfigurationSaveResult ReadSaveResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
        {
            var (item, _) = ConfigurationBatchReceipt.ReadSingle(connection, transaction, operationId);
            return ReadSavedResult(connection, transaction, operationId, item.Address, item.Revision, item.Changed);
        }

        internal ConfigurationSaveResult ReadSavedResult(SqliteConnection connection, SqliteTransaction transaction,
            Guid operationId, ConfigurationAddress address, long revision, bool changed)
        {
            var saved = ConfigurationRevisionRows.Read(connection, transaction, address, revision, _codec, null).Revision;
            var previous = !changed ? saved.Tree : revision == 1 ? new FileTreeSnapshot(FileObjectKind.Missing, [])
                : ConfigurationRevisionRows.Read(connection, transaction, address, revision - 1, _codec, null).Revision.Tree;
            return new(operationId, saved, FileTreeDelta.Compare(previous, saved.Tree), false) { HasChanges = changed };
        }

        private static void RequireIdentity(OperationIdentity operation, ConfigurationRevisionChange change)
        { if (operation.Kind != "configuration.save" || operation.RequestDigest != Digest(change)) throw new OperationConflictException(); }
        private static string Digest(ConfigurationRevisionChange change) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(change, null)));
        internal static string ResourceKey(ConfigurationAddress address) => $"configuration:{address.BindingId:D}:{address.ResourceId}";

        internal static IReadOnlyList<ResourceClaim> Claims(ConfigurationAddress address) => [
            new("automation:definitions", ResourceClaimMode.Reference), new("runtime:payloads", ResourceClaimMode.Reference),
            new(ResourceKey(address), ResourceClaimMode.Mutation)];
    }
}

internal sealed record StoredConfigurationRevision(ConfigurationRevision Revision, BlobReference Manifest);

internal static class ConfigurationRevisionRows
{
    internal const string ReadQuery = "configuration.revision.select";
    internal const string CurrentQuery = "SELECT revision FROM main.config_profiles WHERE binding_id=$binding AND resource_id=$resource AND is_current=1;";

    internal static (long Revision, Guid UserId, Guid ScriptId) Binding(NexusStateDatabase database, SqliteTransaction transaction, Guid id)
    {
        using var timing = StartupProfile.Measure(ReadQuery);
        var binding = database.AutomationConfig.FindBinding(id, transaction) ?? throw new ConfigurationException("configuration_binding_missing");
        return (binding.Revision, binding.UserId, binding.ScriptId);
    }

    internal static StoredConfigurationRevision? Current(SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationAddress address, ConfigurationSnapshotCodec codec, ProfileSnapshotService? profiles)
    {
        using var command = KeyCommand(connection, transaction, address);
        command.CommandText = CurrentQuery;
        long? revision;
        using (StartupProfile.Measure(ReadQuery)) revision = command.ExecuteScalar() as long?;
        if (revision is { } saved) return Read(connection, transaction, address, saved, codec, profiles);
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.config_profiles WHERE binding_id=$binding AND resource_id=$resource);";
        using (StartupProfile.Measure(ReadQuery))
            if ((long)command.ExecuteScalar()! != 0) throw new IOException("configuration_current_missing");
        return null;
    }

    internal static StoredConfigurationRevision Read(SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationAddress address, long revision, ConfigurationSnapshotCodec codec, ProfileSnapshotService? profiles)
    {
        ConfigurationContractStamp contract;
        BlobReference manifest;
        Guid user, script;
        using (var command = KeyCommand(connection, transaction, address))
        {
            command.CommandText = "SELECT user_id,automation_id,contract_revision,contract_digest,instance_key,requires_instance," +
                "manifest_path,manifest_size,manifest_digest FROM main.config_profiles WHERE binding_id=$binding AND resource_id=$resource AND revision=$revision;";
            command.Parameters.AddWithValue("$revision", revision);
            using var timing = StartupProfile.Measure(ReadQuery);
            using var row = command.ExecuteReader();
            if (!row.Read()) throw new IOException("configuration_revision_missing");
            user = Guid.Parse(row.GetString(0)); script = Guid.Parse(row.GetString(1));
            contract = new(row.GetInt64(2), row.GetString(3), row.IsDBNull(4) ? null : row.GetString(4), row.GetBoolean(5));
            manifest = new(row.GetString(6), row.GetInt64(7), row.GetString(8));
        }
        try { ConfigurationRevisionPolicy.ValidateContract(contract); }
        catch (ConfigurationException error) { throw new IOException("configuration_contract_invalid", error); }
        if (user == Guid.Empty || script == Guid.Empty) throw new IOException("configuration_profile_owner_changed");
        var profile = profiles?.ReadCurrent(connection, transaction, address, user, script);
        var source = new ConfigurationRevision(address, revision, user, script, contract, profile ?? codec.Read(manifest, null));
        return new(source, manifest);
    }

    internal static void RequireCurrentFrozen(NexusStateDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationRevision source, long bindingRevision, BlobReference manifest) =>
        RequireFrozen(database, connection, transaction, source, bindingRevision, manifest, requireCurrent: true);

    internal static void RequireHistoricalFrozen(NexusStateDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationRevision source, long bindingRevision, BlobReference sourceManifest, StoredConfigurationRevision publication)
    {
        if (publication.Revision.Address != source.Address || publication.Revision.Revision < source.Revision ||
            publication.Revision.UserId != source.UserId || publication.Revision.ScriptId != source.ScriptId ||
            publication.Revision.Contract != source.Contract) throw new IOException("configuration_retry_source_unbound");
        RequireFrozen(database, connection, transaction, source, bindingRevision, sourceManifest, requireCurrent: false);
        RequireFrozen(database, connection, transaction, publication.Revision, bindingRevision, publication.Manifest, requireCurrent: true);
    }

    private static void RequireFrozen(NexusStateDatabase database, SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationRevision source, long bindingRevision, BlobReference manifest, bool requireCurrent)
    {
        var binding = Binding(database, transaction, source.Address.BindingId);
        if (binding.Revision != bindingRevision) throw new ConfigurationException("configuration_binding_revision_conflict");
        if (binding.UserId != source.UserId || binding.ScriptId != source.ScriptId) throw new IOException("configuration_binding_owner_changed");
        using var command = KeyCommand(connection, transaction, source.Address);
        command.CommandText = "SELECT r.revision,r.user_id,r.automation_id,r.contract_revision,r.contract_digest,r.instance_key,r.requires_instance," +
            "r.manifest_path,r.manifest_size,r.manifest_digest FROM main.config_profiles r " +
            "WHERE r.binding_id=$binding AND r.resource_id=$resource AND r.revision=$revision " +
            "AND ($current=0 OR r.is_current=1);";
        command.Parameters.AddWithValue("$revision", source.Revision);
        command.Parameters.AddWithValue("$current", requireCurrent);
        using (var row = command.ExecuteReader())
        {
            if (!row.Read() || row.GetInt64(0) != source.Revision) throw new ConfigurationException("configuration_revision_conflict");
            if (row.GetString(1) != source.UserId.ToString("D") || row.GetString(2) != source.ScriptId.ToString("D") ||
                row.GetInt64(3) != source.Contract.Revision || row.GetString(4) != source.Contract.DefinitionSha256 ||
                (row.IsDBNull(5) ? null : row.GetString(5)) != source.Contract.InstanceKey || row.GetBoolean(6) != source.Contract.RequiresInstance ||
                row.GetString(7) != manifest.RelativePath || row.GetInt64(8) != manifest.SizeBytes || row.GetString(9) != manifest.Sha256)
                throw new IOException("configuration_run_source_changed");
        }
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, ConfigurationRevision value, BlobReference manifest)
    {
        using var command = KeyCommand(connection, transaction, value.Address);
        command.CommandText = "UPDATE main.config_profiles SET is_current=0 WHERE binding_id=$binding AND resource_id=$resource AND is_current=1;";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO main.config_profiles(binding_id,resource_id,revision,user_id,automation_id,contract_revision,contract_digest,instance_key,requires_instance,manifest_path,manifest_digest,manifest_size,is_current) VALUES($binding,$resource,$revision,$user,$script,$contractRevision," +
            "$contractDigest,$instance,$required,$path,$digest,$size,1);";
        command.Parameters.AddWithValue("$revision", value.Revision);
        command.Parameters.AddWithValue("$user", value.UserId.ToString("D"));
        command.Parameters.AddWithValue("$script", value.ScriptId.ToString("D"));
        command.Parameters.AddWithValue("$contractRevision", value.Contract.Revision);
        command.Parameters.AddWithValue("$contractDigest", value.Contract.DefinitionSha256);
        command.Parameters.AddWithValue("$instance", (object?)value.Contract.InstanceKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$required", value.Contract.RequiresInstance);
        command.Parameters.AddWithValue("$path", manifest.RelativePath);
        command.Parameters.AddWithValue("$digest", manifest.Sha256);
        command.Parameters.AddWithValue("$size", manifest.SizeBytes);
        command.ExecuteNonQuery();
    }

    internal static SqliteCommand KeyCommand(SqliteConnection connection, SqliteTransaction transaction, ConfigurationAddress address)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$binding", address.BindingId.ToString("D"));
        command.Parameters.AddWithValue("$resource", address.ResourceId);
        return command;
    }
}
