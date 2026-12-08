using System.Text.Json;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Notifications;

internal sealed class NotificationConfigPublication(RuntimeInstance instance)
{
    private const int MaximumDocumentBytes = 2097152;
    private string Target => PathGuard.Resolve(instance.RuntimeRoot, $"data/config/{NotificationConfigDocument.FileName}");
    private string Pending => PathGuard.Resolve(instance.RuntimeRoot, "data/config/.notifications-publication.json");

    private sealed record Journal(Guid InstanceId, Guid OperationId, byte[] Before, byte[] After);

    internal void Prepare(Guid operation, byte[] before, byte[] after)
    {
        if (Path.Exists(Pending)) throw new IOException("notification_publication_recovery_pending");
        RuntimeDocumentFile.Replace(Pending, RuntimeDocumentFile.Encode(new Journal(instance.InstanceId, operation, before, after)), durable: true);
    }

    internal void Publish(byte[] bytes) => RuntimeDocumentFile.Replace(Target, bytes, durable: true);

    internal void Complete() => File.Delete(Pending);

    internal void Recover()
    {
        var pending = Pending;
        if (!File.Exists(pending)) return;
        var bytes = ReadBounded(pending, 2 * ((MaximumDocumentBytes + 2) / 3) * 4 + 512);
        var journal = JsonSerializer.Deserialize<Journal>(bytes, RuntimeDocumentFile.Json);
        if (journal is not { Before.Length: > 0 and <= MaximumDocumentBytes, After.Length: > 0 and <= MaximumDocumentBytes } ||
            journal.InstanceId != instance.InstanceId || journal.OperationId == Guid.Empty)
            throw new IOException("notification_publication_invalid");
        using var json = StrictJson.Parse(journal.After);
        var document = NotificationConfigDocument.Decode(json.RootElement);
        if (document.PublicationId != journal.OperationId) throw new IOException("notification_publication_invalid");
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        var receipt = NotificationConfigVersion.ReadReceipt(connection, null, journal.OperationId);
        if (receipt is not null)
        {
            var version = NotificationConfigVersion.Describe(document);
            if (receipt.Revision != version.Revision || receipt.Fingerprint != version.Fingerprint)
                throw new IOException("notification_publication_receipt_mismatch");
        }
        var target = Target;
        var current = File.Exists(target) ? ReadBounded(target, MaximumDocumentBytes) : [];
        if (current.Length != 0 && !current.AsSpan().SequenceEqual(journal.Before) && !current.AsSpan().SequenceEqual(journal.After))
            throw new IOException("notification_publication_target_changed");
        var expected = receipt is null ? journal.Before : journal.After;
        if (!current.AsSpan().SequenceEqual(expected)) Publish(expected);
        Complete();
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 || input.Length > maximum) throw new IOException("notification_publication_size_invalid");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }
}
