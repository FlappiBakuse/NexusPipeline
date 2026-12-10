using System.Runtime.Versioning;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Media;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.Host.Control.Media;

[SupportedOSPlatform("windows")]
internal sealed class MediaUseCases(Guid instanceId, ExecutionLiveMedia media) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _handles = [];
    private bool _stopping;

    internal async Task<object> OpenAsync(AuthenticatedControlRequest request, Guid runId, Guid attemptId)
    {
        request.Require(ControlCapability.MediaGrant);
        lock (_gate) RequireCapacity();
        ExecutionLivePreview preview;
        try { preview = media.OpenPreview(request.SubjectId, new(instanceId, runId, attemptId)); }
        catch (UnauthorizedAccessException error) when (error.Message == "run_media_grant_required")
        { throw new ControlRequestException(409, "media_waiting_run"); }
        try
        {
            request.Require(ControlCapability.MediaGrant);
            lock (_gate)
            {
                RequireCapacity();
                _handles.Add(preview.PreviewId, new(request.SubjectId, preview));
            }
            _ = ForgetClosedAsync(preview);
            return new { preview.PreviewId, runId, attemptId, preview.Source };
        }
        catch { await preview.DisposeAsync(); throw; }
    }

    private async Task ForgetClosedAsync(ExecutionLivePreview preview)
    {
        await preview.Closed;
        lock (_gate) _handles.Remove(preview.PreviewId);
    }

    private void RequireCapacity()
    {
        if (_handles.Count >= 128)
            foreach (var id in _handles.Where(item => item.Value.Preview.IsClosed).Select(item => item.Key).ToArray())
                _handles.Remove(id);
        if (_stopping || _handles.Count >= 128) throw new ControlRequestException(409, "media_grant_limit");
    }

    internal async ValueTask<PreviewImage> CaptureAsync(AuthenticatedControlRequest request, Guid id, CancellationToken cancellation)
    {
        request.Require(ControlCapability.MediaGrant);
        Entry entry;
        lock (_gate)
        {
            entry = Require(request.SubjectId, id);
            if (_stopping || entry.Closing) throw new ControlRequestException(409, "media_grant_closed");
        }
        PreviewImage image;
        try { image = await entry.Preview.CaptureAsync(cancellation); }
        catch (PreviewUnavailableException)
        {
            request.Require(ControlCapability.MediaGrant);
            lock (_gate)
                if (_stopping || entry.Closing || !_handles.TryGetValue(id, out var pending) || !ReferenceEquals(entry, pending))
                    throw new ControlRequestException(409, "media_grant_closed");
            throw;
        }
        request.Require(ControlCapability.MediaGrant);
        lock (_gate)
            if (_stopping || entry.Closing || !_handles.TryGetValue(id, out var current) || !ReferenceEquals(entry, current))
                throw new ControlRequestException(409, "media_grant_closed");
        return image;
    }

    internal async Task CloseAsync(AuthenticatedControlRequest request, Guid id)
    {
        request.Require(ControlCapability.MediaGrant);
        Entry entry;
        lock (_gate) { entry = Require(request.SubjectId, id); entry.Closing = true; }
        await entry.Preview.DisposeAsync();
        lock (_gate) _handles.Remove(id);
    }

    public async ValueTask DisposeAsync()
    {
        Entry[] handles;
        lock (_gate)
        {
            _stopping = true;
            handles = _handles.Values.ToArray();
            foreach (var item in handles) item.Closing = true;
        }
        foreach (var entry in handles)
        {
            await entry.Preview.DisposeAsync();
            lock (_gate) _handles.Remove(entry.Preview.PreviewId);
        }
    }
    private Entry Require(string subject, Guid id) => _handles.TryGetValue(id, out var entry) && entry.Subject == subject
        ? entry : throw new ControlRequestException(404, "media_grant_not_found");
    private sealed class Entry(string subject, ExecutionLivePreview preview)
    {
        internal string Subject { get; } = subject;
        internal ExecutionLivePreview Preview { get; } = preview;
        internal bool Closing { get; set; }
    }
}
