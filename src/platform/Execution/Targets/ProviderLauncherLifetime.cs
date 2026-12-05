using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class ProviderLauncherLifetime
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly string _subject;
    private readonly OwnedWorkerJob _job;
    private readonly OwnedTargetHandoff _handoff;
    private readonly ImmutableArray<ResourceClaim> _claims;
    private readonly RetainedResourceReferences _references;
    private readonly IDisposable _package;
    private readonly Guid _endOperation = Guid.NewGuid();
    private bool _ended;
    private (string Stage, Type Type, int HResult)? _lastFailure;
    internal ProviderLauncherBinding Binding { get; }
    internal BlobReference Retained { get; }

    internal ProviderLauncherLifetime(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        InstanceLease lease, ResourceLeaseManager resources, ProviderLauncherBinding binding, string subject,
        BlobReference retained, OwnedWorkerJob job, OwnedTargetHandoff handoff, ImmutableArray<ResourceClaim> claims,
        RetainedResourceReferences references, IDisposable package)
    {
        _instance = instance; _database = database; _contracts = contracts; _lease = lease; _resources = resources;
        Binding = binding; _subject = subject; Retained = retained; _job = job; _handoff = handoff;
        _claims = claims; _references = references; _package = package;
    }

    internal async Task WaitForEndAsync(CancellationToken stopping)
    {
        await _job.AwaitEmptyFamilyAsync(stopping).ConfigureAwait(false);
        while (true)
        {
            var released = _resources.ObserveRelease();
            var hostChanged = _resources.ObserveHostActivityChange();
            if (TryPublishEnded(out var denial)) return;
            var changed = denial switch
            {
                ResourceLeaseDenial.Conflict => released,
                ResourceLeaseDenial.HostUnavailable => hostChanged,
                _ => _database.Changes.Observe()
            };
            await changed.WaitAsync(stopping).ConfigureAwait(false);
        }
    }

    private bool TryPublishEnded(out ResourceLeaseDenial denial)
    {
        denial = ResourceLeaseDenial.None;
        if (_ended) return true;
        var stage = "provider-launcher-observation";
        try
        {
            _references.VerifyHeld(_resources, Binding.ParentOperationId);
            var requested = PhysicalResourceAdmission.Merge(_claims.Append(new ResourceClaim("runtime:payloads", ResourceClaimMode.Reference)));
            var admission = _resources.TryAcquire(_endOperation, requested);
            if (admission.Lease is null)
            {
                denial = admission.Denial;
                return false;
            }
            using var write = admission.Lease;
            var ended = _job.UseTargetHandoff(_handoff, () => _references.Use(() =>
            {
                var inventory = _job.CaptureTargetInventory();
                TargetJobEvidence.RequireInventory(inventory, false);
                if (inventory.LimitFlags != 0 || inventory.ActiveProcesses != 0 || !inventory.LivingFamily.IsEmpty) return false;
                return _lease.PublishExecution(() =>
                {
                    _lease.VerifyHeld(_instance);
                    var state = AttemptWriterState.Read(_instance, _database, _contracts, Binding.ParentJournalId);
                    var retained = ProviderLauncherCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256)
                        .SingleOrDefault(item => item.Binding == Binding);
                    if (retained?.Stage != "retained" || retained.Artifact != Retained) throw Invalid();
                    var document = new ProviderLauncherEnded("nexus.execution.provider-launcher-ended", 1, Binding, Retained, inventory);
                    var bytes = BoundedJson.Serialize(document, StepResultCodec.Options);
                    var blobs = new RuntimePayloadStore(_instance, _contracts);
                    var artifact = blobs.PersistPlan(bytes);
                    using var held = blobs.OpenVerified(artifact);
                    var previous = ProviderLauncherRows.Ended(_database, Binding, Retained);
                    if (previous is not null)
                    { if (previous != artifact) throw Invalid(); return true; }
                    var identity = new OperationIdentity(_endOperation, _subject,
                        // lint-allow: PERF_SHA256_HOT_PATH_GUARD - The digest identifies the exact persisted launcher-ended request for idempotent recovery.
                        Convert.ToHexStringLower(SHA256.HashData(bytes)), "execution.provider-launcher-ended");
                    _database.Write((connection, transaction) =>
                    {
                        ProviderLauncherRows.InsertEndedInside(connection, transaction, identity, Binding, Retained, artifact);
                        return true;
                    }, false);
                    return true;
                });
            }));
            if (!ended) return false;
            _ended = true;
            stage = "provider-launcher-release";
            var cleanup = new CleanupFailures();
            cleanup.Attempt(_job.Dispose); cleanup.Attempt(_package.Dispose); cleanup.Attempt(_references.Dispose);
            cleanup.Preserve(null);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            var failure = (stage, error.GetType(), error.HResult);
            if (_lastFailure != failure)
            {
                _lastFailure = failure;
                ExecutionFailureTrace.Record(_instance.InstanceId, Binding.ParentOperationId, stage, error);
            }
            return _ended;
        }
    }

    private static IOException Invalid() => new("execution_provider_launcher_ended_unbound");
}
