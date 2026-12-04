using System.Text.Json;

namespace NexusPipeline.Host.Control.Events;

internal sealed record ControlEventRevision(long Mutation, long Recovery, long Execution = 0, long Interface = 0, string Extensions = "",
    bool InitialExtensionsPending = false, string Configuration = "");
internal sealed record ControlEventMessage(long Sequence, string Kind, string Frame);

internal sealed class ControlEventFeed(Guid instanceId, Func<ControlEventRevision> readRevision, Func<object> readSnapshot)
{
    private readonly object _gate = new();
    private readonly Queue<ControlEventMessage> _retained = [];
    private readonly Guid _stream = Guid.NewGuid();
    private long _sequence;
    private ControlEventRevision? _revision;
    private EncodedControlJson? _snapshot;
    private bool _captureFailed;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _inputs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task ObserveChange() => Volatile.Read(ref _changed).Task;
    internal void NotifyChanged() =>
        Interlocked.Exchange(ref _inputs, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    internal async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var input = Volatile.Read(ref _inputs).Task;
                lock (_gate)
                {
                    if (_snapshot is not null)
                    {
                        try { _ = Capture(); }
                        catch (IOException error) when (error.Message == "control_event_snapshot_changed")
                        { _captureFailed = true; Publish(); }
                    }
                }
                await input.WaitAsync(stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    private void Publish() => Interlocked.Exchange(ref _changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    internal object Snapshot()
    {
        lock (_gate)
        {
            var value = Capture();
            return new { instanceId, streamId = _stream, sequence = _sequence, state = value };
        }
    }

    internal IReadOnlyList<ControlEventMessage> Read(Guid stream, long after, bool capture = true)
    {
        lock (_gate)
        {
            try { if (capture) _ = Capture(); }
            catch (IOException error) when (error.Message == "control_event_snapshot_changed")
            {
                return [Message(_sequence, "resync", new { requiresSnapshot = true })];
            }
            if (_captureFailed || stream != _stream || after > _sequence || after < 0 ||
                _retained.Count != 0 && after < _retained.Peek().Sequence - 1)
                return [Message(_sequence, "resync", new { requiresSnapshot = true })];
            return _retained.Where(item => item.Sequence > after).ToArray();
        }
    }

    private EncodedControlJson Capture()
    {
        var revision = readRevision();
        if (_revision == revision && _snapshot is not null) return _snapshot;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var value = readSnapshot();
            var current = readRevision();
            if (current != revision) { revision = current; continue; }
            var snapshot = new EncodedControlJson(JsonSerializer.SerializeToUtf8Bytes(value));
            if (snapshot.SizeBytes > 4096) throw new IOException("control_event_snapshot_limit");
            if (_sequence >= 9007199254740991) throw new IOException("control_event_sequence_exhausted");
            var message = Message(_sequence + 1, "state", snapshot);
            _sequence = message.Sequence; _revision = revision; _snapshot = snapshot;
            _captureFailed = false;
            _retained.Enqueue(message);
            while (_retained.Count > 256) _retained.Dequeue();
            Publish();
            return snapshot;
        }
        throw new IOException("control_event_snapshot_changed");
    }

    private ControlEventMessage Message(long sequence, string kind, object data)
    {
        var envelope = new
        {
            format = "nexus.event", version = 1, streamId = _stream, sequence,
            occurredAt = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), kind, topic = "host.state",
            subject = new { type = "instance", id = instanceId.ToString("D") }, data, instanceId
        };
        return new(sequence, kind, "id: " + _stream.ToString("D") + ":" +
            sequence.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\ndata: " + JsonSerializer.Serialize(envelope) + "\n\n");
    }
}
