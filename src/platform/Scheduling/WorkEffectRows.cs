using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Scheduling;

internal sealed record WorkEffectKey(string ExtensionId, string Field, string ActivityId, string LocalDate, string Family);
internal sealed record WorkEffectOwner(Guid OperationId, string ProviderId, Guid TaskId, Guid RunId, Guid AttemptId, Guid SecretId, long SecretRevision);
internal sealed record WorkEffectClaim(Guid Id, WorkEffectKey Key, Guid? ParentId, string RoleId, string ServerId, WorkEffectOwner Owner);
internal sealed record WorkEffectCloser(Guid OperationId, Guid RunId, Guid AttemptId);
internal sealed record WorkClaimOwnership(Guid ClaimId, long Ordinal, WorkEffectOwner Owner, WorkEffectCloser? Closed);

internal static class WorkEffectRows
{
    internal static void Pin(SqliteConnection connection, SqliteTransaction transaction, string extensionId, string field, string version)
    {
        var key = $"identity/{extensionId}/{field}";
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO plugin_work_runs(run_key,kind,extension_id,payload_json) VALUES($0,'identity',$1,$2)
            ON CONFLICT(run_key) DO NOTHING;
            """, key, extensionId, version);
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT payload_json FROM plugin_work_runs WHERE run_key=$0;", key);
        if (!Equals(command.ExecuteScalar(), version)) throw new IOException("work_identity_migration_required");
    }

    internal static WorkEffectClaim? Find(SqliteConnection connection, SqliteTransaction? transaction, WorkEffectKey key, string roleId, string serverId)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT payload_json FROM plugin_work_runs WHERE effect_key=$0;", EffectKey(key, roleId, serverId));
        return command.ExecuteScalar() is string json ? Decode<WorkEffectClaim>(json) : null;
    }

    internal static WorkEffectClaim Require(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT payload_json FROM plugin_work_runs WHERE run_key=$0 AND kind='effect';", RunKey(id));
        return command.ExecuteScalar() is string json ? Decode<WorkEffectClaim>(json) : throw Invalid();
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, WorkEffectClaim claim)
    {
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO plugin_work_runs(run_key,kind,extension_id,payload_json,effect_key,parent_key,effect_status)
            VALUES($0,'effect',$1,$2,$3,$4,'acquired');
            """, RunKey(claim.Id), claim.Key.ExtensionId, Encode(claim), EffectKey(claim.Key, claim.RoleId, claim.ServerId),
            claim.ParentId is { } parent ? RunKey(parent) : null);
    }

    internal static string State(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT effect_status FROM plugin_work_runs WHERE run_key=$0;", RunKey(id));
        return command.ExecuteScalar() as string ?? throw Invalid();
    }

    internal static void SetState(SqliteConnection connection, SqliteTransaction transaction, Guid id, string state, string? evidence) =>
        DatabaseConnections.Execute(connection, transaction,
            "UPDATE plugin_work_runs SET effect_status=$0,evidence_code=$1 WHERE run_key=$2 AND kind='effect';", state, evidence, RunKey(id));

    internal static IReadOnlyList<Guid> Children(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT run_key FROM plugin_work_runs WHERE parent_key=$0 ORDER BY run_key LIMIT 1025;", RunKey(id));
        using var rows = command.ExecuteReader();
        var children = new List<Guid>();
        while (rows.Read())
        {
            if (children.Count == 1024) throw Invalid();
            children.Add(Guid.Parse(rows.GetString(0).AsSpan("effect/".Length)));
        }
        return children;
    }

    internal static WorkClaimOwnership ReadOwner(SqliteConnection connection, SqliteTransaction? transaction, Guid claim)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT owner_json FROM plugin_work_runs WHERE run_key=$0 AND kind='effect';", RunKey(claim));
        return command.ExecuteScalar() is string json ? Decode<WorkClaimOwnership>(json) : throw Invalid();
    }

    internal static WorkClaimOwnership SetOwner(SqliteConnection connection, SqliteTransaction transaction, Guid claim,
        long ordinal, WorkEffectOwner owner)
    {
        if (ordinal is < 1 or > 4096) throw new IOException("work_effect_owner_limit");
        var saved = new WorkClaimOwnership(claim, ordinal, owner, null);
        WriteOwner(connection, transaction, saved);
        return saved;
    }

    internal static WorkClaimOwnership RequireOwner(SqliteConnection connection, SqliteTransaction? transaction, Guid root, long ordinal)
    {
        var actual = ReadOwner(connection, transaction, root);
        if (actual.Ordinal != ordinal) throw new UnauthorizedAccessException("work_effect_owner_changed");
        return actual;
    }

    internal static void CloseOwner(SqliteConnection connection, SqliteTransaction transaction, WorkClaimOwnership owner, WorkEffectCloser closer)
    {
        if (owner.Closed is null) WriteOwner(connection, transaction, owner with { Closed = closer });
    }

    private static void WriteOwner(SqliteConnection connection, SqliteTransaction transaction, WorkClaimOwnership owner)
    {
        if (DatabaseConnections.Execute(connection, transaction,
            "UPDATE plugin_work_runs SET owner_json=$0 WHERE run_key=$1 AND kind='effect';", Encode(owner), RunKey(owner.ClaimId)) != 1)
            throw Invalid();
    }

    private static string RunKey(Guid id) => $"effect/{id:D}";
    private static string EffectKey(WorkEffectKey key, string roleId, string serverId) => Encode(new { key, roleId, serverId });
    private static string Encode<T>(T value) => JsonSerializer.Serialize(value, RuntimeDocumentFile.Json);
    private static T Decode<T>(string json) where T : class => JsonSerializer.Deserialize<T>(json, RuntimeDocumentFile.Json) ?? throw Invalid();
    internal static IOException Invalid() => new("work_effect_facts_unverified");
}
