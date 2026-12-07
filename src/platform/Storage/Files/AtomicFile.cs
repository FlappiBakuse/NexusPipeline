namespace NexusPipeline.Platform.Storage;

internal static class AtomicFile
{
    internal static void Write(string root, string path, ReadOnlySpan<byte> bytes)
    {
        using var staged = Stage(root, path, bytes);
        staged.Publish();
    }

    internal static StagedFile Stage(string root, string path, ReadOnlySpan<byte> bytes)
    {
        var target = PathGuard.Resolve(root, path);
        var temporary = PathGuard.Resolve(root, target + $".{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream) stream.Write(bytes);
            return new(root, target, temporary);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    internal sealed class StagedFile(string root, string target, string temporary) : IDisposable
    {
        private bool _published;

        internal void Publish()
        {
            File.Move(PathGuard.Resolve(root, temporary), PathGuard.Resolve(root, target), overwrite: true);
            _published = true;
        }

        public void Dispose()
        {
            if (!_published) File.Delete(PathGuard.Resolve(root, temporary));
        }
    }
}
