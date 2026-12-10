using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Records;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Notifications;

internal enum NotificationDeliveryState { Pending, Sending, Succeeded, Failed, Unknown }
internal sealed record NotificationDeliveryPayload(NotificationTaskDefinition Task, string Title, string Body,
    Dictionary<NotificationSecretField, Guid> Secrets, RecordAsset? Attachment);
internal sealed record NotificationDelivery(Guid Id, int Attempts, NotificationDeliveryPayload Payload);

internal sealed class NotificationDeliveryService(NexusStateDatabase database)
{
    private const int MaxAttempts = 4;
    private const string SimulationFailureWebhook = "https://notify-1.example.invalid/webhook";

    internal void Enqueue(SqliteConnection connection, SqliteTransaction transaction, Guid id, Guid source,
        Guid? run, NotificationConfigDocument config, NotificationTaskDefinition task, string title, string body,
        RecordAsset? attachment, DateTimeOffset now)
    {
        var references = SecretFieldRows.ReadNotificationFields(connection, transaction, database.InstanceId, task.Id);
        var secrets = new Dictionary<NotificationSecretField, Guid>();
        foreach (var (field, reference) in references)
        {
            config.RequireSecret(task.Id, field, reference.SecretId);
            if (reference.SecretId is { } secret) secrets.Add(field, secret);
        }
        var payload = new NotificationDeliveryPayload(task, title, body, secrets, task.Configuration.ScreenshotEnabled ? attachment : null);
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO notification_deliveries(operation_id,source_operation_id,run_id,task_id,status,payload_json,next_attempt_at,updated_at)
            VALUES($0,$1,$2,$3,'Pending',$4,$5,$6);
            """, id, source, run, task.Id, JsonSerializer.Serialize(payload, RuntimeDocumentFile.Json), now.UtcTicks, Timestamp(now));
    }

    internal void RecordSimulationDelivery(SqliteConnection connection, SqliteTransaction transaction, Guid id, Guid source,
        Guid? run, NotificationTaskDefinition task, DateTimeOffset now)
    {
        var failed = task.Kind == NotificationTaskKind.Webhook && task.Configuration.WebhookTemplate == SimulationFailureWebhook;
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO notification_deliveries(operation_id,source_operation_id,run_id,task_id,status,payload_json,updated_at,attempts,last_error)
            VALUES($0,$1,$2,$3,$4,'{}',$5,1,$6)
            ON CONFLICT(operation_id) DO NOTHING;
            """, id, source, run, task.Id, failed ? "Failed" : "Succeeded", Timestamp(now), failed ? "notification_debug_delivery_rejected" : null);
    }

    internal void RecoverInterrupted(DateTimeOffset now)
    {
        using (var connection = database.Open())
        using (var pending = DatabaseConnections.Command(connection, null, "SELECT 1 FROM notification_deliveries WHERE status='Sending' LIMIT 1;"))
            if (pending.ExecuteScalar() is null) return;
        database.Write((connection, transaction) => DatabaseConnections.Execute(connection, transaction, """
            UPDATE notification_deliveries SET status='Unknown',next_attempt_at=NULL,updated_at=$0,last_error='notification_send_interrupted'
            WHERE status='Sending';
            """, Timestamp(now)), durable: true);
    }

    internal (Guid Id, DateTimeOffset Due)? Next()
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT operation_id,next_attempt_at FROM notification_deliveries
            WHERE status='Pending' ORDER BY next_attempt_at,operation_id LIMIT 1;
            """);
        using var row = command.ExecuteReader();
        return row.Read() ? (Guid.Parse(row.GetString(0)), new(row.GetInt64(1), TimeSpan.Zero)) : null;
    }

    internal NotificationDelivery? Claim(Guid id, DateTimeOffset now) =>
        database.Write((connection, transaction) =>
        {
            using var command = DatabaseConnections.Command(connection, transaction, """
                UPDATE notification_deliveries SET status='Sending',updated_at=$0,attempts=attempts+1
                WHERE operation_id=$1 AND status='Pending' AND next_attempt_at<=$2
                RETURNING attempts,payload_json;
                """, Timestamp(now), id.ToString("D"), now.UtcTicks);
            using var row = command.ExecuteReader();
            return row.Read() ? new NotificationDelivery(id, row.GetInt32(0),
                JsonSerializer.Deserialize<NotificationDeliveryPayload>(row.GetString(1), RuntimeDocumentFile.Json) ??
                    throw new IOException("notification_payload_missing")) : null;
        }, durable: true);

    internal void Finish(NotificationDelivery delivery, NotificationTransportResult outcome, DateTimeOffset now)
    {
        var retry = outcome.Retryable && delivery.Attempts < MaxAttempts;
        var status = retry ? NotificationDeliveryState.Pending : outcome.Outcome switch
        {
            NotificationTransportOutcome.Delivered => NotificationDeliveryState.Succeeded,
            NotificationTransportOutcome.Rejected => NotificationDeliveryState.Failed,
            _ => NotificationDeliveryState.Unknown
        };
        var due = retry ? now.AddSeconds(15 * (1 << (delivery.Attempts - 1))).UtcTicks : (long?)null;
        var error = status switch
        {
            NotificationDeliveryState.Succeeded => null,
            NotificationDeliveryState.Unknown => "notification_send_unknown",
            _ => "notification_send_rejected"
        };
        database.Write((connection, transaction) => DatabaseConnections.Execute(connection, transaction, """
            UPDATE notification_deliveries SET status=$0,updated_at=$1,next_attempt_at=$2,last_error=$3,protocol_status=$4
            WHERE operation_id=$5 AND status='Sending';
            """, status.ToString(), Timestamp(now), due, error, outcome.StatusCode, delivery.Id), durable: true);
    }

    internal NotificationTestResult? ReadTest(Guid id, string subject)
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT d.task_id,d.status,d.protocol_status
            FROM notification_test_results t JOIN notification_deliveries d ON d.operation_id=t.delivery_id
            WHERE t.operation_id=$0 AND t.subject_id=$1;
            """, id.ToString("D"), subject);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var status = row.GetString(1);
        return new(id, Guid.Parse(row.GetString(0)), status == "Pending" ? "queued" : status.ToLowerInvariant(),
            row.IsDBNull(2) ? null : row.GetInt32(2));
    }

    private static string Timestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
