#if NEXUS_FAST_BUILD
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Extensibility;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

internal static class FastExtensionPayloads
{
    private sealed record Index(string Format, int Version, string SdkVersion, string ContractFingerprint, Extension[] Extensions);
    private sealed record Extension(string ExtensionId, Member[] Members);
    private sealed record Member(string Path, long SizeBytes, string Sha256);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly ConcurrentDictionary<string, Lazy<IReadOnlyDictionary<string, FastExtensionPayload>>> Loaded =
        new(StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyDictionary<string, FastExtensionPayload> ForApplication(string application, ContractReader contracts,
        bool required = false)
    {
        var root = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(application, "resources", "fast-plugins"));
        if (Loaded.TryGetValue(root, out var loaded)) return loaded.Value;
        var index = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, "index.json"));
        if (!required && !File.Exists(index)) return new Dictionary<string, FastExtensionPayload>(StringComparer.Ordinal);
        return Loaded.GetOrAdd(root, path => new(() => Read(path, contracts))).Value;
    }

    internal static IReadOnlyDictionary<string, FastExtensionPayload> Read(string root, ContractReader contracts)
    {
        root = PhysicalPathPolicy.NormalizeWithoutLinks(root);
        using var directory = StableDirectoryLease.Acquire(root);
        var indexPath = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, "index.json"));
        using var input = PhysicalObjectIdentity.OpenContentRead(indexPath);
        if (PhysicalObjectIdentity.ReadSingleLinkLength(input.SafeFileHandle) is < 1 or > StrictJson.MaximumBytes)
            throw Invalid();
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        using var json = StrictJson.Parse(bytes);
        var index = json.RootElement.Deserialize<Index>(Json);
        if (index is not { Format: "nexus.fast.plugins", Version: 1, Extensions.Length: > 0 and <= 256 } ||
            index.SdkVersion != SdkIdentity.Version || index.ContractFingerprint != SdkIdentity.ContractFingerprint)
            throw Invalid();
        var proof = new VerifiedPackageFile("index.json", bytes.LongLength, Digest(bytes),
            PhysicalObjectIdentity.Read(input.SafeFileHandle), PhysicalObjectIdentity.Read(root));
        var result = new Dictionary<string, FastExtensionPayload>(StringComparer.Ordinal);
        foreach (var extension in index.Extensions)
        {
            if (extension is null || extension.Members is not { Length: > 0 and <= 4096 }) throw Invalid();
            ExtensionIdentifiers.Require(extension.ExtensionId);
            if (!result.TryAdd(extension.ExtensionId, ReadExtension(root, indexPath, proof, extension, contracts)))
                throw Invalid();
        }
        return result;
    }

    private static FastExtensionPayload ReadExtension(string parent, string indexPath, VerifiedPackageFile proof,
        Extension extension, ContractReader contracts)
    {
        var root = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(parent, extension.ExtensionId));
        var members = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in extension.Members)
        {
            if (member is null || member.SizeBytes < 0 || !FileTreePolicy.Digest(member.Sha256)) throw Invalid();
            PhysicalPathPolicy.ValidateRelativePath(member.Path);
            if (!members.TryAdd(member.Path, member)) throw Invalid();
        }
        var parentIdentity = PhysicalObjectIdentity.Read(parent);
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        using var held = TreeReadLease.Capture(root, parentIdentity, scanner, default, "fast.extension.hash", out var captured, null);
        var files = captured.Snapshot.Entries.Where(item => item.Kind == FileObjectKind.File).ToArray();
        if (files.Length != members.Count || files.Any(file => !members.TryGetValue(file.RelativePath, out var member) ||
            member.Path != file.RelativePath || member.SizeBytes != file.SizeBytes || member.Sha256 != file.Sha256) ||
            !members.TryGetValue("manifest.json", out var declaration) || declaration.Path != "manifest.json" ||
            declaration.SizeBytes is < 1 or > 262144) throw Invalid();
        var manifestBytes = File.ReadAllBytes(Path.Combine(root, "manifest.json"));
        var manifest = new ExtensionManifestAdmission(contracts).ReadCurrent(manifestBytes, extension.ExtensionId);
        var contents = files.Select(file => new BlobReference($"blobs/content/{file.Sha256}.bin", file.SizeBytes, file.Sha256!))
            .Distinct().ToArray();
        var tree = new ArchivedFileTree(captured.Snapshot, captured.Objects, contents);
        var evidence = JsonSerializer.SerializeToUtf8Bytes(extension);
        var hash = SHA256.HashData(evidence);
        var revision = (long)(BinaryPrimitives.ReadUInt64LittleEndian(hash) & ((1UL << 52) - 1)) + 1;
        // Provider plans retain the physical index as proof for their worker and native file inventory.
        var identity = new ExtensionPackageIdentity(manifest.ExtensionId, manifest.PackageVersion,
            manifest.Kind == "managed-code" ? ExtensionPackageKind.ManagedCode : ExtensionPackageKind.DataSpecialized,
            manifest.Execution is not null ? proof.Sha256 : Convert.ToHexStringLower(hash), declaration.Sha256);
        var fingerprint = Convert.ToHexStringLower(hash);
        var metadata = new ExtensionInstalledMetadata(manifest.ExtensionId, revision, true, identity, new Guid(hash.AsSpan(0, 16)),
            new($"blobs/plans/{fingerprint}.json", evidence.LongLength, fingerprint));
        var payload = new FastExtensionPayload(new(metadata, root, parentIdentity, tree), manifest, manifestBytes, evidence, indexPath, proof);
        payload.RequireEntrypoints();
        return payload;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static IOException Invalid() => new("fast_extension_index_invalid");
}

internal sealed class FastExtensionPayload(RuntimeExtensionEvidence evidence, ExtensionManifest manifest,
    byte[] manifestBytes, byte[] footprint, string indexPath, VerifiedPackageFile index)
{
    internal RuntimeExtensionEvidence Evidence { get; } = evidence;
    internal ExtensionManifest Manifest { get; } = manifest;
    internal byte[] ReadManifest() => manifestBytes.ToArray();
    internal BlobReference IndexProof => new(index.RelativePath, index.SizeBytes, index.Sha256);
    internal bool Contains(string path) => Evidence.Tree.Snapshot.Entries.Any(file =>
        file.Kind == FileObjectKind.File && file.RelativePath == path);

    internal TreeReadLease Hold() => TreeReadLease.Acquire(Evidence.TargetPath, Evidence.ParentIdentity, Evidence.Tree);

    internal void PersistFootprint(RuntimePayloadStore blobs)
    {
        if (blobs.PersistPlan(footprint) != Evidence.Metadata.Footprint) throw new IOException("fast_extension_footprint_changed");
    }

    internal bool Enabled(NexusStateDatabase database) => new HostSettingsStore(database).Read().Values.Extensions
        .SingleOrDefault(item => item.ExtensionId == Manifest.ExtensionId)?.Enabled ?? true;

    internal ReadProviderPackage ReadProviderInputs(List<IDisposable> held)
    {
        var proof = ProviderPackageReader.OpenRead(PhysicalPathPolicy.NormalizeWithoutLinks(indexPath), held);
        if (proof.Length != index.SizeBytes || PhysicalObjectIdentity.Read(proof.SafeFileHandle) != index.Identity ||
            Convert.ToHexStringLower(SHA256.HashData(proof)) != index.Sha256)
            throw new IOException("fast_extension_index_changed");
        proof.Position = 0;
        var files = Evidence.Tree.Snapshot.Entries.Zip(Evidence.Tree.OriginalObjects)
            .Where(item => item.First.Kind == FileObjectKind.File)
            .Select(item => new VerifiedPackageFile(item.First.RelativePath, item.First.SizeBytes, item.First.Sha256!,
                item.Second.Identity, PhysicalObjectIdentity.Read(Path.GetDirectoryName(Path.Combine(Evidence.TargetPath, item.First.RelativePath))!)))
            .ToImmutableArray();
        return new(Evidence.TargetPath, indexPath, Manifest, ReadManifest(), files, index);
    }

    internal void RequireEntrypoints()
    {
        if (Manifest.Specialized is { } adapter) Require(adapter.AdapterEntry);
        if (Manifest.Managed is { } managed)
        {
            Require(managed.EntryAssembly);
            foreach (var native in managed.NativeLibraries ?? []) Require(native);
        }
        if (Manifest.Frontend is { } frontend)
        {
            Require(frontend.Entry);
            foreach (var style in frontend.Styles ?? []) Require(style);
        }
        if (Manifest.Execution is { } execution)
        {
            Require(execution.WorkerEntry);
            if (execution.Launcher is { } launcher) Require(launcher.Entry);
        }

        void Require(string path)
        {
            PhysicalPathPolicy.ValidateRelativePath(path);
            if (!Contains(path)) throw new IOException("fast_extension_entrypoint_missing");
        }
    }
}
#endif
