namespace NexusPipeline.Platform.Storage.Notifications;

internal sealed class NotificationHistoryPlans
{
    private const int MaximumParsedEntries = 1024;
    private const long MaximumParsedBytes = 8 * 1024 * 1024;
    private readonly Dictionary<(BlobReference Reference, Type Type), (object Value, long Size)> _parsed = [];
    private readonly Queue<(BlobReference Reference, Type Type)> _oldest = [];
    private long _size;

    internal T Read<T>(BlobReference reference, ReadOnlyMemory<byte> bytes) where T : class
    {
        if (typeof(T) != typeof(NotificationPublicationDocument) && typeof(T) != typeof(NotificationCatalogDocument) &&
            typeof(T) != typeof(NotificationTaskDocument))
            throw new ArgumentException("notification_history_document_not_immutable");
        var key = (reference, typeof(T));
        if (_parsed.TryGetValue(key, out var prior)) return (T)prior.Value;
        var value = NotificationCatalogCodec.Decode<T>(bytes);
        var size = 256 + reference.SizeBytes * 8;
        if (size > MaximumParsedBytes) return value;
        while (_parsed.Count == MaximumParsedEntries || _size + size > MaximumParsedBytes)
        {
            var removed = _oldest.Dequeue();
            _size -= _parsed[removed].Size;
            _parsed.Remove(removed);
        }
        _parsed.Add(key, (value, size));
        _oldest.Enqueue(key);
        _size += size;
        return value;
    }

    internal void Clear()
    {
        _parsed.Clear();
        _oldest.Clear();
        _size = 0;
    }
}
