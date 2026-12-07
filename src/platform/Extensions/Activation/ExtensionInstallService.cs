using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

internal sealed record ExtensionApplyReceipt(ExtensionApplyRequest Request, ExtensionApplyOutcome Outcome,
    long? Revision = null, Guid? ActivationId = null);

[SupportedOSPlatform("windows")]
internal sealed class ExtensionInstallService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, ExtensionRuntimeLifecycle runtime,
    StoreHttpTransport? transport = null)
{
    private readonly string _directory = PhysicalPathPolicy.NormalizeWithoutLinks(roots.ExtensionPayloadRoot);
    private readonly HostSettingsStore _settings = new(database);

    internal ExtensionApplyAccepted? Replay(OperationIdentity identity)
    {
        using var connection = database.Open();
        return OperationRows.ReadExisting(connection, null, identity) is { } found
            ? new(found.OperationId, found.OperationId, found.Status) : null;
    }

    internal async Task<ExtensionApplyReceipt> RunAsync(Guid operationId, string subject, ExtensionApplyRequest request,
        CancellationToken cancellation, LocalExtensionInput? input = null, string? bundleArchive = null, bool deferActivation = false, bool missingOnly = false)
    {
        lease.RequireReal();
        lease.VerifyHeld(instance);
        var identity = request.Identity(operationId, subject);
        if (Replay(identity) is not null) return ReadReceipt(database, operationId);
#if NEXUS_FAST_BUILD
        if (runtime.OwnsDevelopment(request.ExtensionId)) throw new ExtensionApplyException("fast_extension_payload_managed");
#endif
        var id = request.ExtensionId;
        var claims = new List<ResourceClaim> { new("extension:" + id, ResourceClaimMode.Mutation),
            new("settings:host", ResourceClaimMode.Mutation), new("runtime:payloads", ResourceClaimMode.Reference) };
        if (request.Catalog is not null) claims.Add(new("extensions:catalog", ResourceClaimMode.Reference));
        using var root = (await resources.AcquireAsync(operationId, claims, cancellation, lease.PublishExecution)
            .ConfigureAwait(false)).Lease ?? throw new IOException("extension_apply_host_unavailable");
        if (Replay(identity) is not null) return ReadReceipt(database, operationId);
        var original = ExtensionInstalledRows.Read(database, id);
        var intent = _settings.ReadExtensionIntent(id, original is null);
        if (intent.SettingsRevision != request.ExpectedSettingsRevision)
            throw new ExtensionApplyException("extension_settings_revision_conflict");
        var catalog = ReadCatalog(request);
        var package = request.Candidate is { } entry ? Package(entry) : null;
        if (original is not null && (original.Catalog is null) != (catalog is null) && package is not null)
            throw new ExtensionApplyException("extension_package_source_changed");
        if (request.Action == PayloadAction.Upgrade && package is not null &&
            original is { Metadata.IsInstalled: true } && package.PackageVersion != original.Metadata.Package.PackageVersion &&
            !ExtensionUpgradeSource.IsNewer(package.PackageVersion, original.Metadata.Package.PackageVersion))
            throw new ExtensionApplyException("extension_package_downgrade_rejected");
        var originalRevision = original?.Metadata;
        var policy = ExtensionApplyPolicy.Freeze(new(request.Action switch
            {
                PayloadAction.Install => ExtensionApplyAction.Install,
                PayloadAction.Upgrade => ExtensionApplyAction.Upgrade,
                PayloadAction.Remove => ExtensionApplyAction.Remove,
                _ => throw new ArgumentException("extension_apply_selection_invalid")
            }, id, request.ExpectedInstalledRevision, package),
            originalRevision is null ? null : new(originalRevision.Revision, originalRevision.IsInstalled, originalRevision.Package),
            intent.DesiredEnabled, runtime.Activator.ReadPublishedScopes().Any(item => item.ExtensionId == id)
                ? ExtensionObservedActivity.Active : ExtensionObservedActivity.None,
            ExtensionUpgradeSource.AllowsSameVersion(catalog?.Identity.Channel, original?.Catalog?.Channel));
        Directory.CreateDirectory(_directory);
        var target = PathGuard.Resolve(_directory, id);
        if (missingOnly && Path.Exists(target)) throw new IOException("extension_files_changed");
        var staging = AtomicDirectorySwap.StagingPath(_directory, id);
        if (Directory.Exists(AtomicDirectorySwap.BackupPath(_directory, id)))
            throw new IOException("extension_installation_recovery_pending");
        if (Directory.Exists(target) && original is { Metadata.IsInstalled: true } &&
            PhysicalObjectIdentity.Read(target) != original.RootIdentity)
            throw new IOException("extension_files_changed");
        if (Path.Exists(target) && originalRevision?.IsInstalled != true && !request.ImportTarget)
            throw new IOException("extension_installation_target_occupied");
        if (Directory.Exists(staging)) OwnedDirectoryTree.DeleteDirectory(staging);

        ExtensionInstallation? candidate = null;
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (package is not null)
                candidate = await StageAsync(identity.OperationId, request, package, original, catalog, input, bundleArchive,
                    staging, now, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            using var reservation = await runtime.Activator.ReserveForApplyAsync(root, id, cancellation, false).ConfigureAwait(false);
            reservation.RequireNativeUnmapped();
            Accept(identity, request, now);
            var replacementStarted = false;
            try
            {
                AtomicDirectorySwap.Swap(_directory, id, remove: candidate is null);
                replacementStarted = true;
                var next = candidate ?? original! with { Metadata = originalRevision! with
                {
                    Revision = checked(originalRevision!.Revision + 1), IsInstalled = false, InstallOperationId = identity.OperationId
                }, UpdatedAt = now };
                await using var activation = candidate is not null && policy.MustActivateCandidate && !deferActivation
                    ? await runtime.PrepareAsync(candidate, root, reservation, cancellation).ConfigureAwait(false) : null;
                var receipt = new ExtensionApplyReceipt(request,
                    candidate is null ? ExtensionApplyOutcome.Removed : ExtensionApplyOutcome.Installed, next.Metadata.Revision,
                    activation?.ActivationId);
                void Commit() => database.Write((connection, transaction) =>
                {
                    HostSettingsStore.CommitExtensionPreferenceInside(connection, transaction, id, intent);
                    ExtensionInstalledRows.WriteInside(connection, transaction, next, request.ExpectedInstalledRevision);
                    Complete(connection, transaction, identity.OperationId, receipt);
                    return true;
                }, durable: true);
                lease.PublishExecution(() =>
                {
                    if (activation is null) Commit();
                    else activation.Publish(Commit);
                });
                AtomicDirectorySwap.Recover(_directory, id, published: true);
                return receipt;
            }
            catch
            {
                var committed = ReadReceipt(database, identity.OperationId);
                if (committed.Outcome != ExtensionApplyOutcome.Pending) throw;
                AtomicDirectorySwap.Recover(_directory, id, published: false);
                Finish(identity.OperationId, committed with
                {
                    Outcome = replacementStarted ? ExtensionApplyOutcome.OriginalRestored : ExtensionApplyOutcome.NotExecuted,
                    Revision = originalRevision?.Revision
                });
                if (policy.MustDeactivateExistingScope && original is { Metadata.IsInstalled: true } && !cancellation.IsCancellationRequested)
                {
                    reservation.Dispose();
                    await RestoreScopeAsync(original, root, cancellation).ConfigureAwait(false);
                }
                throw;
            }
        }
        finally
        {
            if (Directory.Exists(staging)) OwnedDirectoryTree.DeleteDirectory(staging);
        }
    }

    private async Task RestoreScopeAsync(ExtensionInstallation original, ResourceOperationLease root, CancellationToken cancellation)
    {
        using var reservation = await runtime.Activator.ReserveForApplyAsync(root, original.Metadata.ExtensionId, cancellation, false)
            .ConfigureAwait(false);
        await using var activation = await runtime.PrepareAsync(original, root, reservation, cancellation).ConfigureAwait(false);
        activation.Publish();
    }

    private VerifiedExtensionCatalog? ReadCatalog(ExtensionApplyRequest request)
    {
        if (request.Action == PayloadAction.Remove) return null;
        if (request.Catalog is null) throw new IOException("extension_local_source_unverified");
        var catalog = runtime.Catalog?.ReadCached(request.Catalog.Channel)
            ?? throw new IOException("extension_release_trust_unprovisioned");
        if (catalog.Identity != request.Catalog ||
            catalog.Entries.SingleOrDefault(item => item.ExtensionId == request.ExtensionId) != request.Candidate)
            throw new IOException("extension_apply_selection_changed");
        return catalog;
    }

    private async Task<ExtensionInstallation> StageAsync(Guid operationId, ExtensionApplyRequest request,
        ExtensionPackageIdentity package, ExtensionInstallation? original, VerifiedExtensionCatalog? catalog, LocalExtensionInput? input,
        string? bundleArchive, string staging, DateTimeOffset now, CancellationToken cancellation)
    {
        var entry = request.Candidate!;
        var reference = BlobReference.Content(entry.ArtifactSha256, entry.ArtifactBytes);
        using var draft = input?.PrepareArchive(entry, cancellation);
        var source = draft?.Path ?? bundleArchive;
        using var cached = source is null ? ExtensionReceiptFiles.OpenPackage(instance, reference) : null;
        using var download = source is null && cached is null
            ? await OwnedExtensionDownload.Receive(instance, lease, resources, operationId, entry,
                (destination, token) => (transport ?? throw new IOException("extension_bundle_package_missing"))
                    .Artifact(catalog!, request.ExtensionId, destination, token), cancellation).ConfigureAwait(false) : null;
        using var archiveInput = source is not null ? RuntimeFilePayloads.OpenSource(source) : download?.OpenRead();
        var stream = cached ?? archiveInput ?? throw new IOException("extension_package_missing");
        if (stream.Length != entry.ArtifactBytes ||
            (cached is null && Convert.ToHexStringLower(SHA256.HashData(stream)) != entry.ArtifactSha256))
            throw new IOException("extension_package_catalog_unbound");
        stream.Position = 0;
        using var archive = ExtensionPackageArchive.Open(stream, cancellation);
        var bytes = archive.ReadManifest(cancellation);
        var manifest = new ExtensionManifestAdmission(contracts).ReadCurrent(bytes, request.ExtensionId);
        VerifiedExtensionPackage.RequireManifest(entry, manifest, bytes, archive.Files);
        VerifiedExtensionPackage.RequireContents(manifest, archive, cancellation);
        var snapshot = archive.CaptureCandidate(cancellation).Snapshot;
        if (input?.Tree is { } local && !snapshot.Entries.SequenceEqual(local.Snapshot.Entries))
            throw new IOException("extension_local_official_verification_required");
        if (request.ImportTarget && (input?.Tree is null || new FileTreeScanner(SnapshotBudget.Default)
                .Capture(input.Path, cancellation).Entries.SequenceEqual(snapshot.Entries) == false))
            throw new IOException("extension_local_candidate_changed");
        WriteStage(archive, snapshot, staging, cancellation);
        if (cached is null && manifest.Execution is not null)
        {
            stream.Position = 0;
            ExtensionReceiptFiles.SavePackage(instance, stream, reference, cancellation);
        }
        var metadata = new ExtensionInstalledMetadata(request.ExtensionId, checked(request.ExpectedInstalledRevision + 1), true,
            package, operationId, BlobReference.Content(entry.ManifestSha256, bytes.Length));
        return new(metadata, entry, catalog?.Identity, catalog?.KeyId, catalog is null ? null : runtime.ReleaseTrust!.Policy.KeyFingerprint(catalog.KeyId), reference, snapshot,
            PhysicalObjectIdentity.Read(staging), bytes, original?.CreatedAt ?? now, now);
    }

    private static void WriteStage(ExtensionPackageArchive archive, FileTreeSnapshot snapshot, string staging, CancellationToken cancellation)
    {
        ExclusiveDirectory.Create(staging);
        foreach (var item in snapshot.Entries.Where(item => item.RelativePath.Length != 0)
            .OrderBy(item => item.RelativePath.Length))
        {
            cancellation.ThrowIfCancellationRequested();
            var path = PathGuard.Resolve(staging, item.RelativePath);
            if (item.Kind == FileObjectKind.Directory) ExclusiveDirectory.Create(path);
            else
            {
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan);
                archive.CopyFile(item.RelativePath, output, cancellation);
            }
        }
    }

    private static ExtensionPackageIdentity Package(ExtensionCatalogEntry entry) => new(entry.ExtensionId, entry.PackageVersion,
        entry.Kind == "managed-code" ? ExtensionPackageKind.ManagedCode : ExtensionPackageKind.DataSpecialized,
        entry.ArtifactSha256, entry.ManifestSha256);

    private void Accept(OperationIdentity identity, ExtensionApplyRequest request, DateTimeOffset now) =>
        lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            var accepted = OperationRows.Accept(connection, transaction, identity, now);
            if (!accepted.IsNew) throw new OperationConflictException();
            DatabaseConnections.Execute(connection, transaction, "INSERT INTO main.operation_deduplication VALUES($0,$1,$2,$3);",
                identity.SubjectId, identity.OperationId, identity.RequestDigest,
                JsonSerializer.Serialize(new ExtensionApplyReceipt(request, ExtensionApplyOutcome.Pending), RuntimeDocumentFile.Json));
            return true;
        }, durable: true));

    private void Finish(Guid operation, ExtensionApplyReceipt receipt) => database.Write((connection, transaction) =>
    {
        Complete(connection, transaction, operation, receipt);
        return true;
    }, durable: true);

    private static void Complete(SqliteConnection connection, SqliteTransaction transaction, Guid operation, ExtensionApplyReceipt receipt)
    {
        DatabaseConnections.Execute(connection, transaction, "UPDATE main.operation_deduplication SET receipt_json=$0 WHERE operation_id=$1;",
            JsonSerializer.Serialize(receipt, RuntimeDocumentFile.Json), operation);
        DatabaseConnections.Execute(connection, transaction, "UPDATE main.operations SET status='completed' WHERE operation_id=$0;", operation);
    }

    internal static ExtensionApplyReceipt ReadReceipt(NexusStateDatabase database, Guid operation)
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT receipt_json FROM main.operation_deduplication WHERE operation_id=$0;", operation.ToString("D"));
        return command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<ExtensionApplyReceipt>(json, RuntimeDocumentFile.Json)
                ?? throw new IOException("extension_operation_receipt_invalid")
            : throw new IOException("extension_operation_receipt_missing");
    }

    internal static void Recover(NexusStateDatabase database, string directory)
    {
        if (!Directory.Exists(directory)) return;
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT operation_id FROM main.operations WHERE operation_kind='extension.apply' AND status='accepted';");
        var operations = new List<Guid>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) operations.Add(Guid.ParseExact(rows.GetString(0), "D"));
        var pending = operations.ToDictionary(operation => operation, operation => ReadReceipt(database, operation));
        var requested = pending.Values.Select(receipt => receipt.Request.ExtensionId).ToHashSet(StringComparer.Ordinal);
        var restored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var backup in Directory.EnumerateDirectories(directory, "*.bak"))
        {
            var id = Path.GetFileNameWithoutExtension(backup);
            var installed = ExtensionInstalledRows.Read(database, id);
            if (installed is null && !requested.Contains(id)) continue;
            var target = PathGuard.Resolve(directory, id);
            var published = installed is { Metadata.IsInstalled: false } && !Directory.Exists(target) ||
                installed is { Metadata.IsInstalled: true } && Directory.Exists(target) &&
                PhysicalObjectIdentity.Read(target) == installed.RootIdentity;
            AtomicDirectorySwap.Recover(directory, id, published);
            if (!published) restored.Add(id);
        }
        foreach (var staging in Directory.EnumerateDirectories(directory, "*.staging"))
        {
            var id = Path.GetFileNameWithoutExtension(staging);
            if (requested.Contains(id) || ExtensionInstalledRows.Read(database, id) is not null)
                OwnedDirectoryTree.DeleteDirectory(PathGuard.Resolve(directory, staging));
        }
        foreach (var (operation, receipt) in pending)
        {
            var id = receipt.Request.ExtensionId;
            var original = ExtensionInstalledRows.Read(database, id);
            database.Write((writer, transaction) =>
            {
                Complete(writer, transaction, operation, receipt with
                {
                    Outcome = restored.Contains(id) ? ExtensionApplyOutcome.OriginalRestored : ExtensionApplyOutcome.NotExecuted,
                    Revision = original?.Metadata.Revision
                });
                return true;
            }, durable: true);
        }
    }
}

internal sealed record ExtensionApplyRequest(PayloadAction Action, string ExtensionId,
    long ExpectedInstalledRevision, long ExpectedSettingsRevision,
    ExtensionCatalogIdentity? Catalog, ExtensionCatalogEntry? Candidate)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LocalUpdateConfirmation { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ImportTarget { get; init; }

    internal OperationIdentity Identity(Guid operationId, string subject)
    {
        if (!Enum.IsDefined(Action) || ExtensionId is not { Length: >= 1 and <= 80 } ||
            ExtensionId[0] is not (>= 'a' and <= 'z') || ExtensionId[^1] == '-' ||
            ExtensionId.Contains("--", StringComparison.Ordinal) ||
            ExtensionId.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')) ||
            ExpectedInstalledRevision is < 0 or > 9007199254740991 ||
            ExpectedSettingsRevision is < 0 or > 9007199254740991 ||
            (Action == PayloadAction.Remove) != (Candidate is null) ||
            (Action == PayloadAction.Remove) != (Catalog is null) ||
            LocalUpdateConfirmation is not null && (Action != PayloadAction.Upgrade || Catalog is null ||
                !LocalExtensionEvidence.IsDigest(LocalUpdateConfirmation)) ||
            Action != PayloadAction.Remove && Candidate!.ExtensionId != ExtensionId ||
            ImportTarget && Action != PayloadAction.Install ||
            Action is PayloadAction.Upgrade or PayloadAction.Remove && ExpectedInstalledRevision == 0)
            throw new IOException("extension_apply_request_invalid");
        if (Catalog is not null) CatalogSequencePolicy.Require(Catalog, 1, null);
        return new(operationId, subject, Convert.ToHexStringLower(SHA256.HashData(CanonicalBytes())), "extension.apply");
    }
    private byte[] CanonicalBytes()
    {
        using var document = StrictJson.Parse(BoundedJson.Serialize(this, null));
        return StrictJson.CanonicalBytes(document.RootElement);
    }
}
