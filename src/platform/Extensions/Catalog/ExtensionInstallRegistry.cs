using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record RegisteredExtension(string ExtensionId, bool Enabled, Guid OperationId, CatalogPackageSource Package);

[SupportedOSPlatform("windows")]
internal sealed class ExtensionInstallRegistry(RuntimeInstance instance)
{
    private const string Format = "nexus.extensions.installations";
    private readonly string _directory = Path.Combine(instance.RuntimeRoot, "extensions");
    private readonly byte[] _entropy = Encoding.UTF8.GetBytes($"nexus.extensions.registry/1/{instance.InstanceId:D}");
    private sealed record Registry(int Version, string Format, Guid InstanceId, RegisteredExtension[] Installed, byte[] Seal);

    internal IReadOnlyList<RegisteredExtension> Read()
    {
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(_directory, "registry.json"));
        if (!File.Exists(path)) return [];
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > StrictJson.MaximumBytes) throw Invalid();
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        using var document = StrictJson.Parse(bytes);
        var registry = document.Deserialize<Registry>(RuntimeDocumentFile.Json) ?? throw Invalid();
        if (registry.Version != 1 || registry.Format != Format || registry.InstanceId != instance.InstanceId ||
            registry.Installed is null || registry.Installed.Length > 256 ||
            registry.Seal is not { Length: > 0 and <= 4096 }) throw Invalid();
        var digest = Digest(registry.Installed);
        var seal = WindowsDataProtection.Transform(registry.Seal, _entropy, protect: false, maximumOutputBytes: 32);
        if (!CryptographicOperations.FixedTimeEquals(digest, seal)) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in registry.Installed)
        {
            if (entry is null) throw Invalid();
            ExtensionIdentifiers.Require(entry.ExtensionId);
            if (!seen.Add(entry.ExtensionId) || entry.OperationId == Guid.Empty || entry.Package?.Entry.ExtensionId != entry.ExtensionId)
                throw Invalid();
        }
        return Array.AsReadOnly(registry.Installed);
    }

    internal void Record(ExtensionPayloadSource source, bool installed)
    {
        var entries = Read().ToDictionary(entry => entry.ExtensionId, StringComparer.Ordinal);
        if (installed)
        {
            var candidate = new RegisteredExtension(source.ExtensionId, source.DesiredEnabled, source.OperationId,
                source.Package ?? throw Invalid());
            if (entries.GetValueOrDefault(source.ExtensionId) == candidate) return;
            using var package = ExtensionReceiptFiles.OpenPackage(instance, candidate.Package.Archive) ?? throw Invalid();
            if (candidate.Package.Catalog is { } catalog)
            {
                var payloads = new RuntimePayloadStore(instance, new());
                foreach (var reference in new[] { catalog.Pointer, catalog.Catalog, catalog.Signature })
                    ExtensionReceiptFiles.SaveProof(payloads, reference);
            }
            entries[source.ExtensionId] = candidate;
        }
        else if (!entries.Remove(source.ExtensionId)) return;
        Save(entries.Values);
    }

    internal void RecordPreferences(IReadOnlyList<ExtensionPreference> before, IReadOnlyList<ExtensionPreference> after)
    {
        var entries = Read().ToArray();
        var changed = false;
        for (var index = 0; index < entries.Length; index++)
        {
            var id = entries[index].ExtensionId;
            var previous = before.SingleOrDefault(item => item.ExtensionId == id)?.Enabled;
            var current = after.SingleOrDefault(item => item.ExtensionId == id)?.Enabled;
            var enabled = current ?? false;
            if (previous == current || entries[index].Enabled == enabled) continue;
            entries[index] = entries[index] with { Enabled = enabled };
            changed = true;
        }
        if (changed) Save(entries);
    }

    private void Save(IEnumerable<RegisteredExtension> entries)
    {
        var ordered = entries.OrderBy(entry => entry.ExtensionId, StringComparer.Ordinal).ToArray();
        if (ordered.Length > 256) throw Invalid();
        var seal = WindowsDataProtection.Transform(Digest(ordered), _entropy, protect: true, maximumOutputBytes: 1048576);
        Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(_directory));
        using var parent = StableDirectoryLease.Acquire(_directory);
        var path = Path.Combine(_directory, "registry.json");
        var bytes = RuntimeDocumentFile.Encode(new Registry(1, Format, instance.InstanceId, ordered, seal));
        if (bytes.Length > StrictJson.MaximumBytes) throw Invalid();
        RuntimeDocumentFile.Replace(path, bytes);
    }

    private static byte[] Digest(RegisteredExtension[] entries) =>
        SHA256.HashData(StrictJson.CanonicalBytes(JsonSerializer.SerializeToElement(entries, RuntimeDocumentFile.Json)));

    private static IOException Invalid() => new("extension_registry_unrecognized");
}
