using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class ProjectCompilerInstallation : IDisposable
{
    private readonly ExtensionInstalledEvidence _evidence;
    private readonly IDisposable _held;
    private readonly ExtensionActivator _activator;
    private readonly object _runtime;
    private readonly RuntimeInstance _instance;
    private readonly byte[] _manifest;
#if NEXUS_FAST_BUILD
    private readonly FastExtensionPayload? _development;
#endif
    internal ExtensionInstalledMetadata Metadata { get; }
    internal ExtensionManifest Manifest { get; }
    internal BlobReference ManifestContent { get; }

    internal ProjectCompilerInstallation(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        PayloadApplyRoots roots, ExtensionActivator activator, string extensionId)
    {
        _instance = instance; _evidence = new(instance, database, contracts, roots); _activator = activator;
#if NEXUS_FAST_BUILD
        _development = FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts).GetValueOrDefault(extensionId);
#endif
        var installed = _evidence.ReadRuntime(extensionId) ?? throw Invalid();
        Metadata = installed.Metadata;
        if (!Metadata.IsInstalled) throw Invalid();
        _runtime = activator.RequirePublishedRuntime(extensionId);
        _held = TreeReadLease.AcquireMetadata(installed.TargetPath, installed.ParentIdentity, installed.Tree);
        try
        {
            var entry = installed.Tree.Snapshot.Entries.Single(item => item.RelativePath == "manifest.json");
            if (entry.Sha256 != Metadata.Package.ManifestSha256 || entry.SizeBytes is < 1 or > 262144) throw Invalid();
            ManifestContent = new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!);
            _manifest = File.ReadAllBytes(PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(installed.TargetPath, "manifest.json")));
            if (_manifest.LongLength != entry.SizeBytes || Convert.ToHexStringLower(SHA256.HashData(_manifest)) != entry.Sha256) throw Invalid();
            Manifest = new ExtensionManifestAdmission(contracts).ReadCurrent(_manifest, extensionId);
            RequireCurrent();
        }
        catch { _held.Dispose(); throw; }
    }

    internal BlobReference PersistManifest(RuntimePayloadStore blobs, CancellationToken cancellation)
    {
        RequireCurrent();
        if (blobs.Instance != _instance) throw Invalid();
#if NEXUS_FAST_BUILD
        _development?.PersistFootprint(blobs);
#endif
        var reference = blobs.PersistContent(_manifest, cancellation);
        if (reference != ManifestContent) throw Invalid();
        return reference;
    }

    internal void RequireCurrent()
    {
        RequireActive();
        if (_evidence.ReadRuntime(Metadata.ExtensionId)?.Metadata != Metadata) throw Invalid();
    }

    internal void RequireActive()
    { if (!ReferenceEquals(_runtime, _activator.RequirePublishedRuntime(Metadata.ExtensionId))) throw Invalid(); }

    public void Dispose() => _held.Dispose();
    private static IOException Invalid() => new("project_compiler_installation_changed");
}
