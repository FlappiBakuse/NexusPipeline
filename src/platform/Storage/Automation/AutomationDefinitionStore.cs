using System.Globalization;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Automation;

public sealed class AutomationDefinitionStore(StateDatabase database) : IAutomationDefinitionStore
{
    public static OperationIdentity Identity(Guid operationId, string subjectId, AutomationChanges changes) =>
        new(operationId, subjectId, Digest(changes), "automation.change");
    internal static OperationIdentity DraftIdentity(Guid operationId, string subject, AutomationChanges changes, IReadOnlyList<Guid> drafts) =>
        new(operationId, subject, Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new { changes, drafts }))), "automation.change");
    internal static OperationIdentity ReorderIdentity(Guid operationId, string subject, AutomationReorder reorder) =>
        new(operationId, subject, Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(reorder))), "automation.reorder");

    public AutomationCatalog Read()
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: DatabaseDomain.Runtime | DatabaseDomain.Automation | DatabaseDomain.Configuration | DatabaseDomain.Content);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var result = VerifySnapshot(connection, transaction, AutomationRows.Read(connection, transaction));
        transaction.Commit();
        return result;
    }

    internal AutomationCatalog VerifySnapshot(SqliteConnection connection, SqliteTransaction transaction, AutomationCatalog catalog)
    {
        VerifyRoots(catalog.Roots);
        return Configuration.BindingConfigurationSource.Read(database, connection, transaction, catalog);
    }

    // The source lease re-checks its definitions on every read, so it needs the revision without materializing the catalog.
    public long ReadRevision()
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: DatabaseDomain.Runtime | DatabaseDomain.Automation);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision FROM automation.automation_catalog_state WHERE singleton=1;";
        return Convert.ToInt64(command.ExecuteScalar() ?? throw new IOException("automation_catalog_revision_missing"), CultureInfo.InvariantCulture);
    }

    public AutomationChangeResult Commit(OperationIdentity operation, AutomationChanges changes, DateTimeOffset acceptedAt)
    {
        if (operation.Kind != "automation.change" || operation.RequestDigest != Digest(changes)) throw new OperationConflictException();
        return CommitChanges(operation, changes, acceptedAt);
    }

    internal AutomationChangeResult CommitDrafts(OperationIdentity operation, AutomationChanges changes, DateTimeOffset acceptedAt,
        IReadOnlyList<Guid> ids, Configuration.BindingDrafts drafts)
    {
        if (operation != DraftIdentity(operation.OperationId, operation.SubjectId, changes, ids)) throw new OperationConflictException();
        return drafts.Commit(operation, changes, ids, acceptedAt, publish => CommitChanges(operation, changes, acceptedAt, publish));
    }

    internal AutomationChangeResult? Lookup(OperationIdentity operation, AutomationChanges changes, IReadOnlyList<Guid>? drafts = null)
    {
        var expected = drafts is null ? Identity(operation.OperationId, operation.SubjectId, changes)
            : DraftIdentity(operation.OperationId, operation.SubjectId, changes, drafts);
        if (operation != expected) throw new OperationConflictException();
        return Lookup(operation);
    }

    internal AutomationChangeResult? Lookup(OperationIdentity operation)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: DatabaseDomain.Runtime | DatabaseDomain.Automation);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return Lookup(connection, transaction, operation);
    }

    private static AutomationChangeResult? Lookup(SqliteConnection connection, SqliteTransaction transaction, OperationIdentity operation) =>
        OperationRows.ReadExisting(connection, transaction, operation) is null ? null : ReadResult(connection, transaction, operation.OperationId);

    internal (AutomationChangeResult? Accepted, string[] Extensions) ReadReorderInputs(OperationIdentity operation, AutomationDefinitionKind kind)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: DatabaseDomain.Runtime | DatabaseDomain.Automation);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var accepted = Lookup(connection, transaction, operation);
        if (accepted is not null || kind != AutomationDefinitionKind.Script) return (accepted, []);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT DISTINCT extension_id FROM automation.automations WHERE extension_id IS NOT NULL LIMIT 4097;";
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
        {
            if (ids.Count == 4096) throw new IOException("automation_persisted_limit");
            ids.Add(reader.GetString(0));
        }
        return (null, [.. ids]);
    }

    internal AutomationChangeResult CommitReorder(OperationIdentity operation, AutomationReorder reorder, DateTimeOffset acceptedAt,
        SpecializedScriptPolicy.Listings? listings, Action requireWrite)
    {
        if (operation != ReorderIdentity(operation.OperationId, operation.SubjectId, reorder)) throw new OperationConflictException();
        using var notifications = Notifications.PreparedNotificationSelections.Capture(database);
        return database.Write((connection, transaction) =>
        {
            var accepted = OperationRows.Accept(connection, transaction, operation, acceptedAt);
            if (!accepted.IsNew) return ReadResult(connection, transaction, operation.OperationId);
            var before = AutomationRows.Read(connection, transaction);
            var next = reorder.Apply(before);
            _ = VerifySnapshot(connection, transaction, before);
            if (reorder.Kind == AutomationDefinitionKind.Script)
                SpecializedScriptPolicy.RequireReorderInside(connection, transaction, before.Scripts, listings);
            notifications.RequireCurrentInside(connection, transaction);
            BoundedJson.RequireSize(next);
            requireWrite();
            AutomationRowWriter.Reorder(connection, transaction, reorder, before, next.Revision);
            return Complete(connection, transaction, operation.OperationId, next.Revision);
        });
    }

    internal AutomationChangeResult CommitImport(OperationIdentity operation, AutomationChanges changes, DateTimeOffset acceptedAt)
    {
        if (operation.Kind != "automation.import" || !changes.Removed.IsEmpty) throw new OperationConflictException();
        return CommitChanges(operation, changes, acceptedAt);
    }

    private AutomationChangeResult CommitChanges(OperationIdentity operation, AutomationChanges changes, DateTimeOffset acceptedAt,
        Action<SqliteConnection, SqliteTransaction, AutomationCatalog>? publish = null)
    {
        VerifySavedRoots(changes);
        var usersOnly = operation.Kind == "automation.change" && publish is null && ChangesOnlyUsers(changes);
        var domains = DatabaseDomain.Runtime | DatabaseDomain.Automation | DatabaseDomain.Configuration;
        if (!usersOnly) domains |= DatabaseDomain.Notifications | DatabaseDomain.Content;
        bool skipPreflight;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: domains))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            if (OperationRows.ReadExisting(connection, transaction, operation) is not null) return ReadResult(connection, transaction, operation.OperationId);
            skipPreflight = usersOnly && !Configuration.BindingConfigurationSource.HasCurrent(connection, transaction);
        }
        var current = skipPreflight ? null : Read();
        if (current is not null) ValidatePreflight(current, changes);
        using var notificationSelections = Notifications.PreparedNotificationSelections.Capture(database);
        if (current is not null) notificationSelections.RequireChanges(current, changes);
        using var retirement = AutomationAssetRetirement.Prepare(database, operation, changes);
        var result = database.Write((connection, transaction) =>
        {
            var accepted = OperationRows.Accept(connection, transaction, operation, acceptedAt);
            if (!accepted.IsNew) return ReadResult(connection, transaction, operation.OperationId);
            var before = AutomationRows.Read(connection, transaction);
            // A configuration publication can create a binding source without advancing the catalog revision.
            if (skipPreflight) _ = VerifySnapshot(connection, transaction, before);
            else VerifyRoots(before.Roots);
            var next = AutomationEdits.Apply(before, changes);
            notificationSelections.RequireChangesInside(connection, transaction, before, changes);
            _ = BoundedJson.Serialize(next);
            retirement?.RetireOwners(connection, transaction);
            AutomationRowWriter.Write(connection, transaction, before, next);
            publish?.Invoke(connection, transaction, before);
            return Complete(connection, transaction, operation.OperationId, next.Revision);
        });
        if (result.IsNew) retirement?.MaterializeInitials();
        return result;
    }

    private static bool ChangesOnlyUsers(AutomationChanges changes)
    {
        static bool Empty<T>(ImmutableArray<T> items) => !items.IsDefault && items.IsEmpty;
        return !changes.Users.IsDefaultOrEmpty && Empty(changes.Roots) && Empty(changes.Scripts) && Empty(changes.Bindings) &&
            Empty(changes.Queues) && Empty(changes.Schedules) && Empty(changes.Removed);
    }

    private static void ValidatePreflight(AutomationCatalog current, AutomationChanges changes)
    {
        foreach (var updated in changes.Scripts)
        {
            if (!current.Bindings.Any(binding => binding.ScriptId == updated.Id && binding.Source is not null)) continue;
            var existing = current.Scripts.Single(item => item.Id == updated.Id);
            if (Configuration.BindingConfigurationSource.Contract(existing) != Configuration.BindingConfigurationSource.Contract(updated))
                throw new Core.Configuration.ConfigurationException("configuration_binding_source_declaration_changed");
        }
        _ = AutomationEdits.Apply(current, changes);
        foreach (var schedule in changes.Schedules)
        {
            try { _ = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId); }
            catch (TimeZoneNotFoundException) { throw new AutomationDefinitionException("automation_time_zone_unavailable"); }
            catch (InvalidTimeZoneException) { throw new AutomationDefinitionException("automation_time_zone_unavailable"); }
        }
    }

    private static AutomationChangeResult Complete(SqliteConnection connection, SqliteTransaction transaction, Guid operationId, long revision)
    {
        AutomationRowWriter.Row(connection, transaction, "INSERT INTO automation.automation_mutations VALUES($0,$1);", operationId, revision);
        AutomationRowWriter.Row(connection, transaction, "UPDATE main.operations SET status='completed' WHERE operation_id=$0;", operationId);
        return ReadResult(connection, transaction, operationId) with { IsNew = true };
    }

    internal static AutomationChangeResult ReadResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT catalog_revision FROM automation.automation_mutations WHERE operation_id=$id;";
        command.Parameters.AddWithValue("$id", operationId.ToString("D"));
        var revision = command.ExecuteScalar();
        if (revision is null) throw new IOException("automation_operation_requires_reconciliation");
        command.CommandText = "SELECT journal_id FROM main.operation_journals WHERE operation_id=$id AND operation_kind='fileCleanup' ORDER BY journal_id LIMIT 257;";
        using var reader = command.ExecuteReader();
        var journals = ImmutableArray.CreateBuilder<Guid>();
        while (reader.Read())
        {
            if (journals.Count == 256) throw new IOException("automation_cleanup_journal_limit");
            journals.Add(Guid.Parse(reader.GetString(0)));
        }
        return new(operationId, Convert.ToInt64(revision, CultureInfo.InvariantCulture), false) { CleanupJournalIds = journals.ToImmutable() };
    }

    private void VerifySavedRoots(AutomationChanges changes)
    {
        if (changes.Roots.IsDefault) throw new AutomationDefinitionException("automation_changes_limit");
        VerifyRoots(changes.Roots);
    }

    private void VerifyRoots(IEnumerable<AutomationRoot> roots)
    {
        foreach (var root in roots)
        {
            if (root is null || PhysicalPathPolicy.NormalizeSyntax(root.Path) != root.Path ||
                Within(root.Path, database.RuntimeRoot) || Within(database.RuntimeRoot, root.Path))
                throw new AutomationDefinitionException("automation_root_overlaps_runtime");
        }
    }

    private static bool Within(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static string Digest(AutomationChanges changes) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(changes)));
}

