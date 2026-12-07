using System.ComponentModel;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

internal sealed record ConfigurationFileFact(string RelativePath, FileObjectKind Kind, long Size, ulong XxHash64);

internal static class ConfigurationFileTree
{
    internal static ConfigurationFileFact[] Capture(string root, CancellationToken cancellation, string? copyTo,
        bool flushCopy)
    {
        root = PathGuard.Resolve(root, root);
        if (copyTo is not null) copyTo = PathGuard.Resolve(copyTo, copyTo);
        if (OwnedDirectoryTree.Attributes(root) is not { } attributes) return [];
        var files = new List<ConfigurationFileFact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var handles = new List<IDisposable>();
        long total = 0;
        try
        {
            if (OperatingSystem.IsWindows()) handles.Add(StableDirectoryLease.Acquire(Path.GetDirectoryName(root)!));
            Visit(root, "", attributes, copyTo);
            return files.OrderBy(file => file.RelativePath, StringComparer.Ordinal).ToArray();
        }
        finally
        {
            for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
        }

        void Visit(string path, string relative, FileAttributes flags, string? destination)
        {
            cancellation.ThrowIfCancellationRequested();
            if ((flags & FileAttributes.ReparsePoint) != 0) throw new IOException("filesystem_reparse_point_rejected");
            if (!seen.Add(relative) || seen.Count > SnapshotBudget.Default.MaximumEntries)
                throw new IOException("configuration_tree_entry_limit_or_collision");
            if ((flags & FileAttributes.Directory) == 0)
            {
                using var source = RetrySharing(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan));
                var size = source.Length;
                total = checked(total + size);
                if (total > SnapshotBudget.Default.MaximumTotalBytes) throw new IOException("snapshot_byte_limit");
                using var copy = destination is null ? null : new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, FileOptions.SequentialScan);
                var digest = ConfigFingerprint.HashFile(source, size, cancellation, copy);
                if (copy is not null)
                {
                    copy.Flush();
                    File.SetLastWriteTimeUtc(copy.SafeFileHandle, File.GetLastWriteTimeUtc(source.SafeFileHandle));
                    // lint-allow: PERF_NO_WRITETHROUGH_OR_FSYNC - Preserve the original script backup before committing backup_complete and mutating the source.
                    if (flushCopy) copy.Flush(flushToDisk: true);
                }
                files.Add(new(relative, FileObjectKind.File, size, digest));
                return;
            }

            if (OperatingSystem.IsWindows()) handles.Add(StableDirectoryLease.OpenEntry(path, out _));
            var lastWriteDirectory = Directory.GetLastWriteTimeUtc(path);
            if (destination is not null) Directory.CreateDirectory(destination);
            files.Add(new(relative, FileObjectKind.Directory, 0, 0));
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                var name = Path.GetFileName(child);
                var key = relative.Length == 0 ? name : relative + "/" + name;
                PhysicalPathPolicy.ValidateRelativePath(key);
                Visit(child, key, File.GetAttributes(child), destination is null ? null : Path.Combine(destination, name));
            }
            if (lastWriteDirectory != Directory.GetLastWriteTimeUtc(path)) throw new IOException("configuration_directory_changed");
            if (destination is not null) Directory.SetLastWriteTimeUtc(destination, lastWriteDirectory);
        }
    }

    internal static string? Fingerprint(string root)
        => Fingerprint(Capture(root, default, null, false));

    internal static string? Fingerprint(ConfigurationFileFact[] facts) =>
        facts.Length == 0 ? null : ConfigFingerprint.Hash(RuntimeDocumentFile.Encode(facts)).ToString("x16");

    internal static T RetrySharing<T>(Func<T> work)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return work(); }
            catch (IOException error) when (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) ||
                error.InnerException is Win32Exception { NativeErrorCode: 32 or 33 })
            {
                if (attempt == 2) throw new IOException("configuration_file_in_use", error);
                // lint-allow: PERF_NO_BUSY_POLLING - Retry transient Windows sharing violations twice, after 25 ms and 50 ms.
                Thread.Sleep(TimeSpan.FromMilliseconds(25 * (attempt + 1)));
            }
        }
    }
}
