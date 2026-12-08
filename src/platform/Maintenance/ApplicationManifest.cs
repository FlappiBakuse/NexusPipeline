using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Maintenance;

namespace NexusPipeline.Platform.Maintenance;

internal sealed record ApplicationManifest(string HostVersion, string? SourceSha, string? SourceTreeSha,
    string BuildId, string FrontendHash, ImmutableArray<UpdatePayloadFile> Files)
{
    internal static ApplicationManifest Read(ContractReader contracts, ReadOnlyMemory<byte> original, string? profile)
    {
        if (original.Length is < 1 or > StrictJson.MaximumBytes || original.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ||
            profile is not (null or "production" or "test")) throw Invalid();
        var wire = StrictJson.ReadFrozen<UpdatePayloadManifest>(original);
        var source = wire.SourceSha; var tree = wire.SourceTreeSha;
        if (wire.SchemaVersion != 1 || wire.Product != "NexusPipeline" || wire.Rid != "win-x64" ||
            wire.InstallationGeneration != "v1" || !AutomaticUpdatePolicy.IsValidVersion(wire.ProductVersion) ||
            !FileTreePolicy.Digest(wire.BuildId) || !FileTreePolicy.Digest(wire.FrontendHash) ||
            (source is null) != (tree is null) || profile == "production" && source is null ||
            source is not null && (!GitSha(source) || !GitSha(tree!)) ||
            wire.Files is not { Count: >= 1 and <= 4095 } ||
            wire.Files.Any(file => file is null || file.SizeBytes is < 0 or > 268435456 || !FileTreePolicy.Digest(file.Sha256)))
            throw Invalid();
        var files = wire.Files.Select(item => new UpdatePayloadFile(item.Path, item.SizeBytes, item.Sha256, item.Kind)).ToImmutableArray();
        if (files.Sum(file => file.SizeBytes) > 536870912 ||
            files.Select(file => file.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            throw Invalid();
        foreach (var file in files)
        {
            PhysicalPathPolicy.ValidateRelativePath(file.RelativePath);
            if (file.Kind != Kind(file.RelativePath)) throw Invalid();
        }
        foreach (var required in new[] { ApplicationTree.HostEntry, ApplicationTree.MaintenanceEntry, "README.md",
            ApplicationTree.DesktopEntry, ApplicationTree.DesktopArchive, ApplicationTree.LauncherEntry })
            if (!files.Any(file => file.RelativePath == required && file.SizeBytes > 0)) throw Invalid();
        if (files.Single(file => file.RelativePath == ApplicationTree.HostEntry).Sha256 ==
            files.Single(file => file.RelativePath == ApplicationTree.MaintenanceEntry).Sha256) throw Invalid();
        RequireRuntime(wire.Desktop, files);
        return new(wire.ProductVersion, source, tree, wire.BuildId, wire.FrontendHash, files);
    }

    internal static string Kind(string path) => path switch
    {
        ApplicationTree.HostEntry => "host",
        ApplicationTree.MaintenanceEntry => "update-entry",
        "README.md" => "readme",
        ApplicationTree.DesktopEntry => "desktop-entry",
        ApplicationTree.DesktopArchive => "desktop-app",
        "resources/desktop/LICENSE" or "resources/desktop/LICENSES.chromium.html" => "license",
        "resources/desktop/version" => "runtime-manifest",
        _ when path.StartsWith("resources/desktop/", StringComparison.Ordinal) => "desktop-runtime",
        _ => throw Invalid()
    };

    private static bool GitSha(string value) =>
        value.Length == 40 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void RequireRuntime(UpdatePayloadManifestDesktop desktop, ImmutableArray<UpdatePayloadFile> files)
    {
        if (desktop.EntryPoint != ApplicationTree.DesktopEntry || desktop.AppArchive != ApplicationTree.DesktopArchive ||
            desktop.BootstrapProtocolVersion != 1 || desktop.RuntimeProfileId != "win-x64-en-zh-v1" ||
            !AutomaticUpdatePolicy.IsValidVersion(desktop.ElectronVersion) || !FileTreePolicy.Digest(desktop.PackageLockSha256) ||
            !FileTreePolicy.Digest(desktop.ElectronArchiveSha256) || !FileTreePolicy.Digest(desktop.RuntimeProfileSha256))
            throw Invalid();
        var locales = files.Where(file => file.RelativePath.StartsWith("resources/desktop/locales/", StringComparison.Ordinal))
            .Select(file => file.RelativePath).Order(StringComparer.Ordinal).ToArray();
        if (!locales.SequenceEqual(new[] { "resources/desktop/locales/en-US.pak", "resources/desktop/locales/zh-CN.pak" })) throw Invalid();
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            writer.WriteString("electronArchiveSha256", desktop.ElectronArchiveSha256);
            writer.WriteString("electronVersion", desktop.ElectronVersion);
            writer.WritePropertyName("files"); writer.WriteStartArray();
            foreach (var file in files.Where(file => file.RelativePath.StartsWith("resources/desktop/", StringComparison.Ordinal) &&
                file.Kind != "desktop-app").OrderBy(file => file.RelativePath, StringComparer.Ordinal))
            {
                writer.WriteStartObject(); writer.WriteString("path", file.RelativePath[18..]);
                writer.WriteString("sha256", file.Sha256); writer.WriteNumber("sizeBytes", file.SizeBytes); writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteString("runtimeProfileId", desktop.RuntimeProfileId);
            writer.WriteString("runtimeProfileSha256", desktop.RuntimeProfileSha256);
            writer.WriteNumber("schemaVersion", 1); writer.WriteEndObject();
        }
        if (Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray())) != desktop.RuntimeInventorySha256)
            throw Invalid();
    }

    internal static void RequireSnapshot(FileTreeSnapshot snapshot, ApplicationManifest manifest, long manifestBytes,
        string manifestSha256, bool allowMissing)
    {
        ApplicationTree.Validate(snapshot, complete: !allowMissing);
        var expected = manifest.Files.ToDictionary(file => file.RelativePath, file => (file.SizeBytes, file.Sha256), StringComparer.Ordinal);
        expected.Add(ApplicationTree.ManifestPath, (manifestBytes, manifestSha256));
        var files = snapshot.Entries.Where(entry => entry.Kind == FileObjectKind.File).ToArray();
        foreach (var file in files)
            if (!expected.TryGetValue(file.RelativePath, out var content) || content != (file.SizeBytes, file.Sha256)) throw Invalid();
        foreach (var name in expected.Keys)
            if (!files.Any(file => file.RelativePath == name) &&
                !(allowMissing && name is "README.md" or ApplicationTree.MaintenanceEntry)) throw Invalid();
        var directories = files.SelectMany(file => Ancestors(file.RelativePath)).Append("").ToHashSet(StringComparer.Ordinal);
        if (snapshot.Entries.Count != files.Length + directories.Count ||
            snapshot.Entries.Where(entry => entry.Kind == FileObjectKind.Directory).Any(entry => !directories.Contains(entry.RelativePath)))
            throw Invalid();
    }

    internal static IEnumerable<string> Ancestors(string path)
    {
        for (var index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1)) yield return path[..index];
    }

    internal static IOException Invalid() => new("update_payload_manifest_unbound");
}

internal sealed record UpdatePayloadFile(string RelativePath, long SizeBytes, string Sha256, string Kind);
internal sealed class UpdateManifestCodec(ContractReader contracts)
{
    internal ApplicationManifest Read(ReadOnlyMemory<byte> original, HostUpdateRelease release, string? requiredProfile)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(original.Span)) != release.PayloadManifestSha256) throw ApplicationManifest.Invalid();
        var application = ApplicationManifest.Read(contracts, original, requiredProfile);
        if (application.HostVersion != release.HostVersion) throw ApplicationManifest.Invalid();
        return application;
    }
}
