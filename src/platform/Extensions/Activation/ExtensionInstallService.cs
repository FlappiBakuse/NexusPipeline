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
        if (request.Candidate is not null) claims.Add(new("extensions:catalog", ResourceClaimMode.Reference));
        using var root = (await resources.AcquireAsync(operationId, claims, cancellation, lease.PublishExecution)
            .ConfigureAwait(false)).Lease ?? throw new IOException("extension_apply_host_unavailable");
        if (Replay(identity) is not null) return ReadReceipt(database, operationId);
        var original = ExtensionInstalledRows.Read(database, id);
        var intent = _settings.ReadExtensionIntent(id, original is null);
        if (intent.SettingsRevision != request.ExpectedSettingsRevision)
            throw new ExtensionApplyException("extension_settings_revision_conflict");
        var catalog = ReadCatalog(request, input);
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
        var originalIdentity = ExtensionDirectoryExchange.Read(target);
        if (originalIdentity is not null && original is { Metadata.IsInstalled: true } && originalIdentity != original.RootIdentity)
            throw new IOException("extension_files_changed");
        if (Path.Exists(target) && originalRevision?.IsInstalled != true && !request.ImportTarget)
            throw new IOException("extension_installation_target_occupied");
        if (request.ImportTarget && (input?.Tree is null || input.ObjectIdentity != originalIdentity ||
            !StringComparer.OrdinalIgnoreCase.Equals(input.Path, target)))
            throw new IOException("extension_local_candidate_changed");

        var exchange = new ExtensionDirectoryExchange(instance, _directory, id, operationId);
        exchange.Register(originalIdentity);
        var accepted = false;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var candidate = package is null ? null : await StageAsync(identity.OperationId, request, package, original, catalog, input,
                bundleArchive, exchange.Staging, now, cancellation).ConfigureAwait(false);
            exchange.Prepare(candidate?.RootIdentity);
            cancellation.ThrowIfCancellationRequested();
            using var reservation = await runtime.Activator.ReserveForApplyAsync(root, id, cancellation, false).ConfigureAwait(false);
            reservation.RequireNativeUnmapped();
            Accept(identity, request, now);
            accepted = true;
            try
            {
                exchange.Swap();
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
                exchange.Cleanup(published: true);
                return receipt;
            }
            catch
            {
                var committed = ReadReceipt(database, identity.OperationId);
                if (committed.Outcome != ExtensionApplyOutcome.Pending) throw;
                var restored = exchange.Restore();
                Finish(identity.OperationId, committed with
                {
                    Outcome = restored ? ExtensionApplyOutcome.OriginalRestored : ExtensionApplyOutcome.NotExecuted,
                    Revision = originalRevision?.Revision
                });
                exchange.Cleanup();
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
            if (!accepted) exchange.Cleanup();
        }
    }

    private async Task RestoreScopeAsync(ExtensionInstallation original, ResourceOperationLease root, CancellationToken cancellation)
    {
        using var reservation = await runtime.Activator.ReserveForApplyAsync(root, original.Metadata.ExtensionId, cancellation, false)
            .ConfigureAwait(false);
        await using var activation = await runtime.PrepareAsync(original, root, reservation, cancellation).ConfigureAwait(false);
        activation.Publish();
    }

    private VerifiedExtensionCatalog? ReadCatalog(ExtensionApplyRequest request, LocalExtensionInput? input)
    {
        if (request.Action == PayloadAction.Remove) return null;
        if (request.Catalog is null)
        {
            if (!request.IsLocalApproval || input?.Manifest.ExtensionId != request.ExtensionId)
                throw new IOException("extension_local_source_unverified");
            if (runtime.Catalog is { } official &&
                (HasOfficialId(official.ReadCached(ExtensionStoreChannel.Stable)) ||
                 HasOfficialId(official.ReadCached(ExtensionStoreChannel.Develop))))
                throw new IOException("extension_local_id_conflict");
            return null;
        }
        var catalog = runtime.Catalog?.ReadCached(request.Catalog.Channel)
            ?? throw new IOException("extension_release_trust_unprovisioned");
        if (catalog.Identity != request.Catalog ||
            catalog.Entries.SingleOrDefault(item => item.ExtensionId == request.ExtensionId) != request.Candidate)
            throw new IOException("extension_apply_selection_changed");
        return catalog;

        bool HasOfficialId(VerifiedExtensionCatalog? signed) =>
            signed?.Entries.Any(entry => entry.ExtensionId == request.ExtensionId) == true;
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

    internal static ExtensionApplyReceipt ReadReceipt(NexusStateDatabase database, Guid operation) =>
        FindReceipt(database, operation) ?? throw new IOException("extension_operation_receipt_missing");

    private static ExtensionApplyReceipt? FindReceipt(NexusStateDatabase database, Guid operation)
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT receipt_json FROM main.operation_deduplication WHERE operation_id=$0;", operation.ToString("D"));
        return command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<ExtensionApplyReceipt>(json, RuntimeDocumentFile.Json)
                ?? throw new IOException("extension_operation_receipt_invalid")
            : null;
    }

    internal static void Recover(RuntimeInstance instance, NexusStateDatabase database, string directory)
    {
        foreach (var (id, operation, exchange) in ExtensionDirectoryExchange.ReadPending(instance, directory))
        {
            var receipt = FindReceipt(database, operation);
            if (receipt is not null && receipt.Request.ExtensionId != id) throw new IOException("extension_exchange_receipt_mismatch");
            if (receipt?.Outcome == ExtensionApplyOutcome.Pending)
            {
                var original = ExtensionInstalledRows.Read(database, id);
                var restored = exchange.Restore();
                database.Write((writer, transaction) =>
                {
                    Complete(writer, transaction, operation, receipt with
                    {
                        Outcome = restored ? ExtensionApplyOutcome.OriginalRestored : ExtensionApplyOutcome.NotExecuted,
                        Revision = original?.Metadata.Revision
                    });
                    return true;
                }, durable: true);
            }
            exchange.Cleanup(published: receipt?.Outcome is ExtensionApplyOutcome.Installed or ExtensionApplyOutcome.Removed);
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

    internal bool IsLocalApproval => Action == PayloadAction.Install && Catalog is null &&
        LocalUpdateConfirmation is not null && LocalExtensionEvidence.ValidId(ExtensionId);

    internal OperationIdentity Identity(Guid operationId, string subject)
    {
        if (!Enum.IsDefined(Action) || ExtensionId is not { Length: >= 1 and <= 80 } ||
            ExtensionId[0] is not (>= 'a' and <= 'z') || ExtensionId[^1] == '-' ||
            ExtensionId.Contains("--", StringComparison.Ordinal) ||
            ExtensionId.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')) ||
            ExpectedInstalledRevision is < 0 or > 9007199254740991 ||
            ExpectedSettingsRevision is < 0 or > 9007199254740991 ||
            (Action == PayloadAction.Remove) != (Candidate is null) ||
            (Action == PayloadAction.Remove) != (Catalog is null && !IsLocalApproval) ||
            LocalUpdateConfirmation is not null && (!IsLocalApproval && Action != PayloadAction.Upgrade ||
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
