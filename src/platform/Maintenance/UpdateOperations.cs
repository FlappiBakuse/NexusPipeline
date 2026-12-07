using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Maintenance;

internal sealed record PendingHostUpdate(Guid OperationId, string Subject, HostUpdateTiming Timing);

internal sealed record StagedHostUpdate(Guid StageId, UpdateFeedIdentity Feed, string Version, HostUpdateTiming Timing,
    UpdateWindowIntent Window, string PreviousManifest, string Manifest, PhysicalObjectIdentity RootIdentity,
    byte[]? Installation, Guid? HandoffId = null, HostUpdateState State = HostUpdateState.Pending, HostUpdateOutcome? Outcome = null)
{
    internal HostUpdateOperation Snapshot(Guid operation) => new(operation, Version, Timing, State, null, Outcome);
}

internal sealed class UpdateOperations(NexusStateDatabase database)
{
    private const string Kind = "maintenance.update";
    private const string Query = "SELECT maintenance_json FROM operations WHERE operation_kind='maintenance.update'";
    private static IOException Invalid() => new("maintenance_operation_unbound");

    internal static OperationIdentity Identity(HostUpdateRequest request)
    {
        if (request.OperationId == Guid.Empty || request.Subject is not { Length: >= 1 and <= 256 } ||
            request.Subject.Any(char.IsControl) || request.HostVersion is not { Length: >= 1 and <= 80 } ||
            !Enum.IsDefined(request.Timing) || !Enum.IsDefined(request.Window.Mode) ||
            request.Window.Route is not { Length: >= 1 and <= 256 } ||
            request.Window.Route[0] != '/' || request.Window.Route.StartsWith("//", StringComparison.Ordinal) ||
            request.Window.Route.Any(character => char.IsControl(character) || character is '\\' or '?' or '#' or '%' or ':') ||
            request.Window.Mode == UpdateWindowMode.Headless && (request.Window.Visible || request.Window.Route != "/"))
            throw Invalid();
        UpdateFeedPolicy.Require(request.Feed, 1, null);
        return new(request.OperationId, request.Subject,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(RuntimeDocumentFile.Encode(request))), Kind);
    }

    internal HostUpdateOperation? Existing(OperationIdentity identity)
    {
        using var connection = database.Open();
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (OperationRows.ReadExisting(connection, transaction, identity) is null) return null;
        using var command = DatabaseConnections.Command(connection, transaction, Query + " AND operation_id=$0;", identity.OperationId.ToString("D"));
        return (Decode(command.ExecuteScalar()) ?? throw Invalid()).Snapshot(identity.OperationId);
    }

    internal HostUpdateOperation Accept(OperationIdentity identity, StagedHostUpdate source) =>
        database.Write((connection, transaction) =>
        {
            OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow);
            if (DatabaseConnections.Execute(connection, transaction,
                    "UPDATE operations SET maintenance_json=$0 WHERE operation_id=$1 AND maintenance_json IS NULL;",
                    Encode(source), identity.OperationId) != 1) throw Invalid();
            return source.Snapshot(identity.OperationId);
        }, durable: true);

    internal StagedHostUpdate? Read(Guid id, string? subject)
    {
        using var connection = database.Open();
        using var command = subject is null
            ? DatabaseConnections.Command(connection, null, Query + " AND operation_id=$0;", id.ToString("D"))
            : DatabaseConnections.Command(connection, null, Query + " AND operation_id=$0 AND subject_id=$1;", id.ToString("D"), subject);
        return Decode(command.ExecuteScalar());
    }

    internal IReadOnlyList<PendingHostUpdate> Pending()
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT operation_id,subject_id,maintenance_json FROM operations
            WHERE operation_kind='maintenance.update' AND status='accepted'
                AND json_extract(maintenance_json,'$.handoffId') IS NULL ORDER BY created_at,operation_id LIMIT 64;
            """);
        using var rows = command.ExecuteReader();
        var result = new List<PendingHostUpdate>();
        while (rows.Read()) result.Add(new(rows.GetGuid(0), rows.GetString(1), (Decode(rows.GetString(2)) ?? throw Invalid()).Timing));
        return result;
    }

    internal (Guid Id, StagedHostUpdate Update)? Interrupted()
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT operation_id,maintenance_json FROM operations WHERE operation_kind='maintenance.update'
              AND status='accepted' AND json_extract(maintenance_json,'$.handoffId') IS NOT NULL LIMIT 2;
            """);
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var result = (rows.GetGuid(0), Decode(rows.GetString(1)) ?? throw Invalid());
        if (rows.Read() || result.Item2.State != HostUpdateState.Starting) throw Invalid();
        return result;
    }

    internal StagedHostUpdate? CompletedStage(Guid stage)
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null, Query +
            " AND status='completed' AND json_extract(maintenance_json,'$.stageId')=$0;", stage.ToString("D"));
        return Decode(command.ExecuteScalar());
    }

    internal void Change(Guid id, StagedHostUpdate previous, StagedHostUpdate current)
    {
        database.Write((connection, transaction) =>
        {
            if (DatabaseConnections.Execute(connection, transaction, """
                UPDATE operations SET maintenance_json=$0,status=$1
                WHERE operation_id=$2 AND operation_kind='maintenance.update' AND maintenance_json=$3;
                """, Encode(current), current.State is HostUpdateState.Completed or HostUpdateState.Cancelled ? "completed" : "accepted",
                id, Encode(previous)) != 1) throw Invalid();
            return true;
        }, durable: true);
    }

    private static string Encode(StagedHostUpdate value) => JsonSerializer.Serialize(value, RuntimeDocumentFile.Json);

    private static StagedHostUpdate? Decode(object? value)
    {
        if (value is null) return null;
        if (value is not string json || json.Length > 131072) throw Invalid();
        var update = JsonSerializer.Deserialize<StagedHostUpdate>(json, RuntimeDocumentFile.Json) ?? throw Invalid();
        if (update.StageId == Guid.Empty || update.HandoffId == Guid.Empty || !Enum.IsDefined(update.State) ||
            update.State == HostUpdateState.Starting && update.HandoffId is null ||
            update.State == HostUpdateState.Completed && update.Outcome is null)
            throw Invalid();
        return update;
    }
}
