using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Platform.Configuration;

internal sealed class ConfigurationReadFiles(ConfigurationRevision revision)
{
    private readonly IReadOnlyDictionary<string, FileTreeEntry> _files = revision.Tree.Entries
        .Where(entry => entry.Kind == FileObjectKind.File).ToDictionary(entry => entry.RelativePath, StringComparer.Ordinal);

    internal FileTreeEntry Require(ConfigurationReadStamp item)
    {
        if (revision.Address != item.Address || revision.Revision != item.ExpectedRevision || revision.Contract != item.Contract ||
            !_files.TryGetValue(item.RelativePath, out var entry) || entry.Sha256 != item.SourceSha256)
            throw new ConfigurationException("configuration_read_set_changed");
        return entry;
    }
}
