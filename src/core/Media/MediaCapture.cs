namespace NexusPipeline.Core.Media;

public sealed record RunMediaContext
{
    public Guid InstanceId { get; }
    public Guid RunId { get; }
    public Guid AttemptId { get; }

    public RunMediaContext(Guid instanceId, Guid runId, Guid attemptId)
    {
        if (instanceId == Guid.Empty || runId == Guid.Empty || attemptId == Guid.Empty)
            throw new ArgumentException("media_context_invalid");
        InstanceId = instanceId;
        RunId = runId;
        AttemptId = attemptId;
    }
}

public sealed class PreviewImage
{
    public int Width { get; }
    public int Height { get; }
    public DateTimeOffset CapturedAt { get; }
    public int SizeBytes => Png.Length;
    public ReadOnlyMemory<byte> Png { get; }

    public PreviewImage(int width, int height, ReadOnlySpan<byte> png, DateTimeOffset? capturedAt)
        : this(width, height, png.Length, capturedAt) => Png = png.ToArray();

    // Only the single-write capture spool transfers ownership. Its buffer is never pooled or written again.
    internal PreviewImage(ReadOnlyMemory<byte> ownedPng, int width, int height)
        : this(width, height, ownedPng.Length, null) => Png = ownedPng;

    private PreviewImage(int width, int height, int length, DateTimeOffset? capturedAt)
    {
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 33554432 ||
            length is < 33 or > 8388608)
            throw new ArgumentException("media_frame_bounds_invalid");
        CapturedAt = capturedAt ?? DateTimeOffset.UtcNow;
        Width = width;
        Height = height;
    }
}

public enum PreviewAvailability { WaitingForGame, WindowNotReady, EmulatorNotReady, Unavailable }

public sealed class PreviewUnavailableException(PreviewAvailability state) : Exception("media_preview_not_ready")
{
    public PreviewAvailability State { get; } = state;
}
