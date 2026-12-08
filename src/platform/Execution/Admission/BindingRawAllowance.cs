using NexusPipeline.Platform.Processes;

namespace NexusPipeline.Platform.Execution;

internal sealed class BindingRawAllowance
{
    private readonly object _gate = new();
    private readonly long _maximum;
    private long _used;
    private int _parts;

    internal BindingRawAllowance(long maximum, long existingRecorded)
    {
        if (maximum is not (AndroidControlSession.MaximumBindingRawBytes or RawOutputCodec.MaximumRecordedBytes) ||
            existingRecorded < 0 || existingRecorded > maximum)
            throw new ArgumentException("execution_binding_raw_allowance_invalid");
        _maximum = maximum; _used = existingRecorded;
    }

    internal bool TryRecordPart()
    {
        lock (_gate)
        {
            if (_parts == RawOutputCodec.MaximumParts) return false;
            _parts++; return true;
        }
    }
    internal bool TryRecord(int bytes)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (_gate)
        {
            if (bytes > _maximum - _used) return false;
            _used += bytes; return true;
        }
    }
    internal void ReleaseUnrecorded(int bytes)
    {
        lock (_gate)
        {
            if (bytes < 0 || bytes > _used) throw new ArgumentOutOfRangeException(nameof(bytes));
            _used -= bytes;
        }
    }
}
