using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class InstalledActivation(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ExtensionActivator.ApplyReservation reservation, ResourceOperationLease root, RuntimeExtensionEvidence evidence,
    ExtensionManifest manifest, byte[] bytes, BlobReference archive,
    CancellationToken cancellation, Func<bool>? developmentEnabled = null,
    Func<List<IDisposable>, ReadProviderPackage>? developmentInputs = null)
{
    internal string ExtensionId => evidence.Metadata.ExtensionId;
    internal string TargetPath => evidence.TargetPath;
    internal ResourceOperationLease Root => root;
    internal CancellationToken AcceptedCancellation => cancellation;

    internal void RequireReservation(ExtensionActivator.ApplyReservation expected)
    {
        if (!ReferenceEquals(reservation, expected)) throw new IOException("extension_activation_source_unbound");
    }

    internal void RequireBeforeCallback()
    {
        lease.VerifyHeld(instance);
        cancellation.ThrowIfCancellationRequested();
        if (!root.IsActive) throw new IOException("extension_activation_source_unbound");
    }

    internal void RequirePortOwner(RuntimeInstance owner, NexusStateDatabase store, InstanceLease held, ExtensionScope scope)
    {
        RequireBeforeCallback();
        if (instance != owner || !ReferenceEquals(database, store) || !ReferenceEquals(lease, held))
            throw new IOException("extension_activation_source_unbound");
        reservation.RequireCandidate(scope);
    }

    internal Action Eligibility => () =>
    {
        lease.VerifyHeld(instance);
        if (developmentEnabled is not null)
        {
            if (developmentEnabled()) return;
        }
        else
        {
            using var connection = database.Open();
            using var transaction = DatabaseConnections.BeginRead(connection);
            if (ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, ExtensionId) == evidence.Metadata &&
                HostSettingsRows.ReadCurrent(connection, transaction).Values.Extensions.Any(item => item.ExtensionId == ExtensionId && item.Enabled))
                return;
        }
        throw new IOException("extension_consumption_installation_changed");
    };

    internal ExtensionManifest ReadManifest() => manifest;
    internal byte[] ReadManifestBytes() => bytes.ToArray();
    internal string ResolveFile(string relative)
    {
        if (!evidence.Tree.Snapshot.Entries.Any(item => item.Kind == FileObjectKind.File && item.RelativePath == relative))
            throw new IOException("extension_activation_file_missing");
        return PathGuard.Resolve(TargetPath, relative);
    }

    internal ImmutableArray<string> AssemblyFiles() => evidence.Tree.Snapshot.Entries
        .Where(item => item.Kind == FileObjectKind.File && item.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        .Select(item => ResolveFile(item.RelativePath)).ToImmutableArray();

    internal InstalledNativeSource CaptureNativeSource()
    {
        var tree = Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(evidence.Tree.Snapshot, null)));
        return new(ExtensionId, evidence.Metadata.InstallOperationId, archive.Sha256, evidence.Metadata.Package.ManifestSha256,
            tree, TargetPath, evidence.Tree.OriginalIdentity!);
    }

    internal InstalledPackageAssets CaptureAssets(ExtensionScope scope, InstalledExtensionConsumption consumption) =>
        new(this, scope, consumption, TargetPath, evidence.Tree);

    internal ReadProviderPackage ReadPackageInputs(List<IDisposable> held)
    {
        if (developmentInputs is not null) return developmentInputs(held);
        var path = ExtensionReceiptFiles.PackagePath(instance, archive);
        var stream = ExtensionReceiptFiles.OpenPackage(instance, archive) ?? throw new IOException("extension_package_missing");
        held.Add(stream);
        var proof = new VerifiedPackageFile(Path.GetFileName(path), stream.Length, archive.Sha256,
            PhysicalObjectIdentity.Read(stream.SafeFileHandle), PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!));
        var members = evidence.Tree.Snapshot.Entries.Zip(evidence.Tree.OriginalObjects)
            .Where(item => item.First.Kind == FileObjectKind.File)
            .Select(item => new VerifiedPackageFile(item.First.RelativePath, item.First.SizeBytes, item.First.Sha256!,
                item.Second.Identity, PhysicalObjectIdentity.Read(Path.GetDirectoryName(ResolveFile(item.First.RelativePath))!)))
            .ToImmutableArray();
        return new(TargetPath, path, manifest, bytes.ToArray(), members, proof);
    }

    internal FileStream OpenFile(string path)
    {
        var relative = Path.GetRelativePath(TargetPath, path).Replace('\\', '/');
        var entry = evidence.Tree.Snapshot.Entries.SingleOrDefault(item => item.Kind == FileObjectKind.File && item.RelativePath == relative)
            ?? throw new IOException("extension_activation_file_missing");
        var input = File.OpenRead(PathGuard.Resolve(TargetPath, path));
        try
        {
            if (input.Length != entry.SizeBytes || Convert.ToHexStringLower(SHA256.HashData(input)) != entry.Sha256)
                throw new IOException("extension_activation_file_changed");
            input.Position = 0;
            return input;
        }
        catch { input.Dispose(); throw; }
    }
}
