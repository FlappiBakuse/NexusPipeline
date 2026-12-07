using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Platform.Extensions;

internal static class VerifiedExtensionPackage
{
    internal static void RequireManifest(ExtensionCatalogEntry entry, ExtensionManifest manifest, byte[] original,
        ImmutableArray<ExtensionPackageFile> files)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(original)) != entry.ManifestSha256 ||
            manifest.ExtensionId != entry.ExtensionId || manifest.ArtifactName != entry.ArtifactName ||
            manifest.PackageVersion != entry.PackageVersion || manifest.Kind != entry.Kind ||
            manifest.SdkVersion != entry.SdkVersion || manifest.MinHostVersion != entry.MinHostVersion ||
            ExtensionMetadataReader.Read(manifest.Metadata) != entry.Metadata) throw Invalid();
        if (manifest.Kind == "data-specialized")
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "manifest.json", "README.md", "CHANGELOG.md", "CHANGELOG.en.md", manifest.Specialized?.AdapterEntry ?? "" };
            if (manifest.Icon is { } icon) allowed.Add(icon);
            if (manifest.Localization is { } localization)
                foreach (var path in localization.Locales.Values) allowed.Add(path.GetString() ?? throw Invalid());
            if (manifest.Managed is not null || manifest.Execution is not null || manifest.Frontend is not null ||
                manifest.Specialized?.AdapterEntry != "adapter/main.js" || files.Any(file => !allowed.Contains(file.RelativePath))) throw Invalid();
        }
        var activation = manifest.Kind switch
        {
            "managed-code" => manifest.Managed?.EntryAssembly,
            "data-specialized" => manifest.Specialized?.AdapterEntry,
            _ => null
        };
        if (activation is null) throw Invalid();
        PhysicalPathPolicy.ValidateRelativePath(activation);
        RequireFile(activation);
        if (manifest.Specialized is { } adapter) RequireFile(adapter.AdapterEntry);
        if (manifest.Icon is { } iconPath) RequireFile(iconPath);
        if (manifest.Frontend is { } frontend)
        {
            RequireFile(frontend.Entry);
            foreach (var style in frontend.Styles) RequireFile(style);
        }
        if (manifest.Execution is { } execution)
        {
            RequireFile(execution.WorkerEntry);
            if (execution.Launcher is { } launcher) RequireFile(launcher.Entry);
        }
        void RequireFile(string relative)
        {
            PhysicalPathPolicy.ValidateRelativePath(relative);
            if (!files.Any(file => file.RelativePath == relative)) throw Invalid();
        }
    }

    internal static void RequireContents(ExtensionManifest manifest, ExtensionPackageArchive archive, CancellationToken cancellation)
    {
        if (manifest.Localization is { } localization)
        {
            var metadata = ExtensionMetadataReader.Read(manifest.Metadata) ?? throw Invalid();
            foreach (var (locale, path) in localization.Locales)
            {
                var name = path.GetString() ?? throw Invalid();
                if (!name.StartsWith("i18n/", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal)) throw Invalid();
                PhysicalPathPolicy.ValidateRelativePath(name);
                var bytes = archive.ReadDocument(name, cancellation) ?? throw Invalid();
                if (bytes.Length > 262144) throw Invalid();
                using var dictionary = StrictJson.Parse(bytes);
                var text = dictionary.RootElement.GetProperty("manifest");
                if (!metadata.Locales.TryGetValue(locale, out var expected) || text.GetProperty("displayName").GetString() != expected.DisplayName ||
                    text.GetProperty("gameName").GetString() != expected.GameName || text.GetProperty("summary").GetString() != expected.Summary) throw Invalid();
            }
        }
        if (manifest.Kind != "data-specialized" && manifest.Specialized is null) return;
        foreach (var file in archive.Files.Where(file => manifest.Kind == "data-specialized"
            ? file.RelativePath.EndsWith(".js", StringComparison.Ordinal) || file.RelativePath.EndsWith(".json", StringComparison.Ordinal)
            : file.RelativePath == manifest.Specialized!.AdapterEntry))
        {
            if (file.SizeBytes > 262144) throw Invalid();
            var content = archive.ReadDocument(file.RelativePath, cancellation) ?? throw Invalid();
            var text = new System.Text.UTF8Encoding(false, true).GetString(content);
            if (file.RelativePath.EndsWith(".json", StringComparison.Ordinal)) { using var json = StrictJson.Parse(content); }
            else _ = Jint.Engine.PrepareScript(text);
        }
    }

    private static IOException Invalid() => new("extension_package_catalog_unbound");
}

internal sealed record ExtensionPackageFile(string RelativePath, long SizeBytes, string Sha256, uint Crc32);

internal sealed class ExtensionPackageArchive : IDisposable
{
    internal const int MaximumFiles = 1024;
    internal const long MaximumPackageBytes = PayloadArchive.MaximumPackageBytes;
    private readonly PayloadArchive _archive;
    internal ImmutableArray<ExtensionPackageFile> Files { get; }
    internal ImmutableArray<string> Directories => _archive.Directories;

    private ExtensionPackageArchive(PayloadArchive archive)
    {
        _archive = archive;
        Files = archive.Files.Select(file => new ExtensionPackageFile(file.RelativePath, file.SizeBytes, file.Sha256, file.Crc32)).ToImmutableArray();
    }

    internal static ExtensionPackageArchive Open(Stream input, CancellationToken cancellation) =>
        new(PayloadArchive.Open(input, new(MaximumFiles, MaximumPackageBytes), Invalid, PayloadArchiveKind.Extension, cancellation, null));
    internal static ExtensionPackageArchive OpenFrozen(Stream input, FileTreeSnapshot snapshot, CancellationToken cancellation) =>
        new(PayloadArchive.Open(input, new(MaximumFiles, MaximumPackageBytes), Invalid, PayloadArchiveKind.Extension, cancellation, snapshot.Entries));
    internal byte[] ReadManifest(CancellationToken cancellation) => _archive.ReadManifest(cancellation);
    internal byte[]? ReadDocument(string name, CancellationToken cancellation) =>
        _archive.ReadDocument(name, 512 * 1024, cancellation);
    internal ArchivedFileTree CaptureCandidate(CancellationToken cancellation) => _archive.CaptureCandidate(null, cancellation);
    internal void CopyFile(string name, Stream destination, CancellationToken cancellation) => _archive.CopyFile(name, destination, cancellation);
    public void Dispose() => _archive.Dispose();
    private static IOException Invalid() => new("extension_package_content_invalid");
}
