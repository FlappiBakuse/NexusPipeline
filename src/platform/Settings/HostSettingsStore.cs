using NexusPipeline.Platform.Storage;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Extensions;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Settings;

public sealed class HostSettingsStore(NexusStateDatabase database) : IHostSettingsStore
{
    public static OperationIdentity Identity(Guid operationId, string subjectId, HostSettingsChange change) =>
        new(operationId, subjectId, Digest(change), "settings.save");

    public HostSettingsSnapshot Read()
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return HostSettingsRows.ReadCurrent(connection, transaction);
    }

    internal HostSettingsSnapshot ReadRevision(long revision)
    {
        if (revision is < 0 or > 9007199254740991) throw new HostSettingsException("settings_revision_invalid");
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var current = HostSettingsRows.ReadCurrent(connection, transaction);
        if (current.Revision == revision) return current;
        return HostSettingsRows.Read(connection, transaction, revision);
    }

    public SettingsSaveResult Commit(OperationIdentity operation, HostSettingsChange change, DateTimeOffset acceptedAt)
        => Commit(operation, change, acceptedAt, null);

    internal SettingsSaveResult Commit(OperationIdentity operation, HostSettingsChange change, DateTimeOffset acceptedAt, StartupRegistrationChange? startup)
    {
        VerifyIdentity(operation, change);
        var replay = Lookup(operation, change);
        if (replay is not null) return replay;
        return database.Write((connection, transaction) =>
        {
            var accepted = OperationRows.Accept(connection, transaction, operation, acceptedAt);
            if (!accepted.IsNew) return ReadResult(connection, transaction, operation.OperationId);
            var head = HostSettingsRows.ReadHead(connection, transaction, null);
            var before = head.Settings;
            var next = HostSettingsPolicy.Next(before, change.ExpectedRevision, change.Values);
            if (before.Values.AutoStart != next.Values.AutoStart && startup is null)
                throw new HostSettingsException("settings_startup_effect_required");
            if (StartupRegistrationCoordinator.HasPending(connection, transaction))
                throw new HostSettingsException("settings_startup_recovery_required");
            HostSettingsRows.Stage(connection, transaction, head.Configuration, before, next);
            var effect = startup is null ? null : new StartupEffectStatus(operation.OperationId, next.Revision,
                startup.Enable, StartupEffectState.Quarantined);
            HostSettingsRows.Execute(connection, transaction, "INSERT INTO main.operation_deduplication VALUES($0,$1,$2,$3);",
                operation.SubjectId, operation.OperationId, operation.RequestDigest,
                JsonSerializer.Serialize(new SaveReceipt(next.Revision, effect), RuntimeDocumentFile.Json));
            if (startup is not null) StartupRegistrationCoordinator.Stage(connection, transaction, startup, effect!);
            else HostSettingsRows.Execute(connection, transaction, "UPDATE main.operations SET status='completed' WHERE operation_id=$0;", operation.OperationId);
            var result = ReadResult(connection, transaction, operation.OperationId) with { IsNew = true };
            var previousExtensions = before.Values.Extensions;
            var nextExtensions = next.Values.Extensions;
#if NEXUS_FAST_BUILD
            if (!previousExtensions.SequenceEqual(nextExtensions))
            {
                var development = FastExtensionPayloads.ForApplication(PhysicalPathPolicy.RuntimeApplicationDirectory(), new ContractReader());
                previousExtensions = previousExtensions.Where(item => !development.ContainsKey(item.ExtensionId)).ToImmutableArray();
                nextExtensions = nextExtensions.Where(item => !development.ContainsKey(item.ExtensionId)).ToImmutableArray();
            }
#endif
            if (OperatingSystem.IsWindows() && !previousExtensions.SequenceEqual(nextExtensions))
                new ExtensionInstallRegistry(new(database.InstanceId, database.RuntimeRoot, default))
                    .RecordPreferences(previousExtensions, nextExtensions);
            return result;
        }, durable: true);
    }

    internal SettingsExtensionIntent ReadExtensionIntent(string extensionId, bool firstInstallation)
    {
        var before = Read();
        return ExtensionIntent(before, extensionId, firstInstallation);
    }

    internal static void RequireExtensionIntentInside(SqliteConnection connection, SqliteTransaction transaction,
        string extensionId, SettingsExtensionIntent expected)
    {
        var before = HostSettingsRows.ReadCurrent(connection, transaction);
        var actual = ExtensionIntent(before, extensionId, expected.InitializeEnabledPreference);
        if (actual != expected) throw new HostSettingsException("settings_revision_conflict");
    }

    internal static long CommitExtensionPreferenceInside(SqliteConnection connection, SqliteTransaction transaction,
        Guid journalId, string extensionId, SettingsExtensionIntent expected)
    {
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operation_journals j JOIN main.operations o USING(operation_id) " +
                "WHERE j.journal_id=$journal AND j.operation_kind='extensionApply' AND j.phase='applied' " +
                "AND o.operation_kind='extension.apply' AND o.status='accepted' AND o.initial_journal_id=j.journal_id " +
                "AND EXISTS(SELECT 1 FROM main.journal_resource_claims c WHERE c.journal_id=j.journal_id " +
                "AND c.resource_key=$extension AND c.mode=$mutation) " +
                "AND EXISTS(SELECT 1 FROM main.journal_resource_claims c WHERE c.journal_id=j.journal_id " +
                "AND c.resource_key='settings:host' AND (c.mode=$settingsMode OR c.mode=$mutation)));";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            command.Parameters.AddWithValue("$extension", "extension:" + extensionId);
            command.Parameters.AddWithValue("$mutation", (int)NexusPipeline.Core.Maintenance.ResourceClaimMode.Mutation);
            command.Parameters.AddWithValue("$settingsMode", (int)(expected.InitializeEnabledPreference
                ? NexusPipeline.Core.Maintenance.ResourceClaimMode.Mutation
                : NexusPipeline.Core.Maintenance.ResourceClaimMode.Reference));
            if ((long)command.ExecuteScalar()! != 1) throw new IOException("extension_settings_publication_unbound");
        }
        JournalEffectGate.Require(connection, transaction, journalId, NexusPipeline.Core.Configuration.EffectGateState.Entered, false);
        var head = HostSettingsRows.ReadHead(connection, transaction, null);
        var before = head.Settings;
        if (ExtensionIntent(before, extensionId, expected.InitializeEnabledPreference) != expected)
            throw new HostSettingsException("settings_revision_conflict");
        if (!expected.InitializeEnabledPreference) return before.Revision;
        var values = before.Values with
        {
            Extensions = before.Values.Extensions.Add(new(extensionId, expected.DesiredEnabled))
                .OrderBy(item => item.ExtensionId, StringComparer.Ordinal).ToImmutableArray()
        };
        var next = HostSettingsPolicy.Next(before, expected.SettingsRevision, values);
        HostSettingsRows.Stage(connection, transaction, head.Configuration, before, next);
        return next.Revision;
    }

    private static SettingsExtensionIntent ExtensionIntent(HostSettingsSnapshot before, string extensionId,
        bool firstInstallation)
    {
        if (extensionId is not { Length: >= 1 and <= 80 } || extensionId[0] is not (>= 'a' and <= 'z') ||
            extensionId[^1] == '-' || extensionId.Contains("--", StringComparison.Ordinal) ||
            extensionId.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new HostSettingsException("settings_extension_preferences_invalid");
        var existing = before.Values.Extensions.SingleOrDefault(item => item.ExtensionId == extensionId);
        if (existing is not null) return new(before.Revision, existing.Enabled, false);
        if (!firstInstallation) throw new HostSettingsException("settings_extension_preference_required");
        if (before.Values.Extensions.Length >= 256) throw new HostSettingsException("settings_extension_preferences_invalid");
        return new(before.Revision, true, true);
    }

    internal SettingsSaveResult? Lookup(OperationIdentity operation, HostSettingsChange change)
    {
        VerifyIdentity(operation, change);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return OperationRows.ReadExisting(connection, transaction, operation) is null ? null : ReadResult(connection, transaction, operation.OperationId);
    }

    private sealed record SaveReceipt(long Revision, StartupEffectStatus? StartupEffect);

    private static SettingsSaveResult ReadResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT receipt_json FROM main.operation_deduplication WHERE operation_id=$0;", operationId.ToString("D"));
        var receipt = command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<SaveReceipt>(json, RuntimeDocumentFile.Json) : null;
        if (receipt is null) throw new IOException("settings_operation_requires_reconciliation");
        return new(operationId, HostSettingsRows.Read(connection, transaction, receipt.Revision), false)
            { StartupEffect = receipt.StartupEffect };
    }

    private static void VerifyIdentity(OperationIdentity operation, HostSettingsChange change)
    {
        if (operation.Kind != "settings.save" || operation.RequestDigest != Digest(change)) throw new OperationConflictException();
    }

    private static string Digest(HostSettingsChange change) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(change, null)));
}

internal sealed record SettingsExtensionIntent(long SettingsRevision, bool DesiredEnabled, bool InitializeEnabledPreference);

internal static class HostSettingsRows
{
    private const string Document = "settings.json";
    private static readonly ulong DefaultFingerprint = ConfigFingerprint.Hash(RuntimeDocumentFile.Encode(HostSettings.Default));
    private static readonly HostSettings RepairSettings = HostSettings.Default with
        { Updates = HostSettings.Default.Updates with { CheckEnabled = false } };
    private const string Columns = "revision,auto_start,desktop_mode,minimize_to_tray,open_desktop,web_port,remote_access," +
        "mcp_enabled,mcp_write,mcp_port,retention_days,log_level,locale,proxy_mode,proxy_url,proxy_user," +
        "update_check,update_auto,plugin_auto,update_channel,update_source,plugin_source,retry_enabled,retry_backoff_seconds";

    internal static HostSettingsSnapshot ReadCurrent(SqliteConnection connection, SqliteTransaction transaction) =>
        ReadHead(connection, transaction, null).Settings;

    internal static void VerifyFrozenCurrent(SqliteConnection connection)
    {
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var query = DatabaseConnections.Command(connection, transaction, "SELECT revision FROM main.settings_current WHERE singleton=1;");
        if (query.ExecuteScalar() is not long revision) throw new IOException("settings_current_missing");
        _ = Read(connection, transaction, revision);
    }

    internal static (RuntimeConfigSnapshot Configuration, HostSettingsSnapshot Settings) ReadHead(SqliteConnection connection,
        SqliteTransaction transaction, RuntimeConfigStore? owner)
    {
        var configuration = (owner ?? DatabaseConfiguration.Open(connection, transaction)).Read(true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT revision,config_fingerprint FROM main.settings_current WHERE singleton=1;";
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new IOException("settings_current_missing");
        var fingerprint = configuration.Hashes.GetValueOrDefault(Document);
        var version = row.IsDBNull(1) ? 0UL : ulong.Parse(row.GetString(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        var revision = row.GetInt64(0);
        if (configuration.SettingsInvalid || configuration.Settings is not { } settings)
            return (configuration, new(revision, RepairSettings));
        if (version != fingerprint && (revision != 0 || fingerprint != DefaultFingerprint))
            revision = (1L << 51) | (long)(fingerprint & ((1UL << 51) - 1));
        return (configuration, new(revision, settings));
    }

    internal static void Stage(SqliteConnection connection, SqliteTransaction transaction, RuntimeConfigSnapshot configuration,
        HostSettingsSnapshot before, HostSettingsSnapshot next)
    {
        if (configuration.SettingsInvalid) throw new HostSettingsException("settings_revision_conflict");
        EnsureFrozen(connection, transaction, before);
        EnsureFrozen(connection, transaction, next);
        var payload = HostSettingsDocument.Encode(next.Values, configuration.DebugEnabled);
        Execute(connection, transaction, "UPDATE main.settings_current SET revision=$0,config_fingerprint=$1 WHERE singleton=1;",
            next.Revision, ConfigFingerprint.Hash(payload).ToString("x16", CultureInfo.InvariantCulture));
        DatabaseConfiguration.Open(connection, transaction).PrepareInside(connection, transaction, configuration.Revision,
            new() { [Document] = payload }, static () => new HostSettingsException("settings_revision_conflict"), default);
    }

    internal static void EnsureFrozen(SqliteConnection connection, SqliteTransaction transaction, HostSettingsSnapshot snapshot)
    {
        using var existing = DatabaseConnections.Command(connection, transaction,
            "SELECT 1 FROM main.settings_snapshots WHERE revision=$0;", snapshot.Revision);
        if (existing.ExecuteScalar() is null) Insert(connection, transaction, snapshot);
    }

    internal static HostSettingsSnapshot Read(SqliteConnection connection, SqliteTransaction transaction, long revision)
    {
        HostSettings value;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"SELECT {Columns} FROM main.settings_snapshots WHERE revision=$revision;";
            command.Parameters.AddWithValue("$revision", revision);
            using var row = command.ExecuteReader();
            if (!row.Read()) throw new IOException("settings_snapshot_missing");
            value = new(row.GetBoolean(1), new((DesktopMode)row.GetInt32(2), row.GetBoolean(3), row.GetBoolean(4)),
                new(row.GetInt32(5), row.GetBoolean(6), row.GetBoolean(7), row.GetBoolean(8), row.GetInt32(9)),
                row.GetInt32(10), (HostLogLevel)row.GetInt32(11), (HostLocale)row.GetInt32(12),
                new((ProxyMode)row.GetInt32(13), Optional(row, 14), row.GetString(15)),
                new(row.GetBoolean(16), row.GetBoolean(17), row.GetBoolean(18), (UpdateChannel)row.GetInt32(19),
                    Optional(row, 20), (PluginSourceChannel)row.GetInt32(21)), [])
                { AutomaticRetry = new(row.GetBoolean(22), row.GetInt32(23)) };
        }
        var extensions = ImmutableArray.CreateBuilder<ExtensionPreference>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT extension_id,enabled FROM main.settings_extensions WHERE revision=$revision ORDER BY extension_id LIMIT 257;";
            command.Parameters.AddWithValue("$revision", revision);
            using var rows = command.ExecuteReader();
            while (rows.Read()) extensions.Add(new(rows.GetString(0), rows.GetBoolean(1)));
        }
        value = value with { Extensions = extensions.ToImmutable() };
        HostSettingsPolicy.Validate(value);
        return new(revision, value);
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, HostSettingsSnapshot snapshot)
    {
        HostSettingsPolicy.Validate(snapshot.Values);
        var v = snapshot.Values;
        object?[] values = [snapshot.Revision, v.AutoStart, v.Desktop.Mode, v.Desktop.MinimizeToTray, v.Desktop.OpenOnStartup,
            v.Service.WebPort, v.Service.AllowRemoteAccess, v.Service.McpEnabled, v.Service.McpWriteEnabled, v.Service.McpPort,
            v.HistoryRetentionDays, v.LogLevel, v.Locale, v.Proxy.Mode, v.Proxy.Url, v.Proxy.UserName,
            v.Updates.CheckEnabled, v.Updates.AutoApplyEnabled, v.Updates.PluginAutoUpdateEnabled, v.Updates.Channel,
            v.Updates.SourceUrl, v.Updates.PluginSource, v.AutomaticRetry.Enabled, v.AutomaticRetry.BackoffSeconds];
        // The existing catalog requires this column. Configuration repair is always available subject to capability checks.
        Execute(connection, transaction, $"INSERT INTO main.settings_snapshots({Columns},config_repair) VALUES(" +
            string.Join(',', Enumerable.Range(0, values.Length).Select(index => "$" + index)) + ",1);", values);
        foreach (var item in v.Extensions)
            Execute(connection, transaction, "INSERT INTO main.settings_extensions VALUES($0,$1,$2);", snapshot.Revision, item.ExtensionId, item.Enabled);
    }

    internal static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params object?[] values)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            if (value is Enum) value = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            if (value is Guid id) value = id.ToString("D");
            command.Parameters.AddWithValue("$" + i, value ?? DBNull.Value);
        }
        command.ExecuteNonQuery();
    }

    private static string? Optional(SqliteDataReader row, int index) => row.IsDBNull(index) ? null : row.GetString(index);
}
