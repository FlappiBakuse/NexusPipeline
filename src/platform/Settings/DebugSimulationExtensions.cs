using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Maintenance;

namespace NexusPipeline.Platform.Settings;

internal sealed partial class DebugSimulationExtensions
{
    internal const string ReadOnly = "debug_simulation_readonly";
    private readonly object _gate = new();
    private readonly Guid _generation = Guid.NewGuid();
    private readonly Dictionary<string, Installation> _installed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LocalExtensionCandidate> _local = new(StringComparer.Ordinal);
    private readonly Dictionary<ExtensionStoreChannel, ExtensionCatalogView> _catalogs = [];
    private readonly Dictionary<Guid, Receipt> _operations = [];
    private long _revision;

    private sealed record Installation(ExtensionRuntimeState State, ExtensionCatalogEntry Release, Guid? PreferenceOperation = null);
    private sealed record Receipt(string? Subject, object Request, ExtensionApplyState Result, DateTimeOffset CreatedAt);

    internal event Action? Changed;
    internal long Revision => Interlocked.Read(ref _revision);
    internal string Identity => $"{_generation:D}/{Revision}";

    internal IReadOnlyList<ExtensionRuntimeState> ReadStates()
    { lock (_gate) return _installed.Values.Select(item => item.State).ToArray(); }

    internal (long Revision, string ManifestSha256)? ReadAdapterInstallation(string id)
    {
        lock (_gate)
            return _installed.TryGetValue(id, out var item) && item.State is { IsInstalled: true, DesiredEnabled: true, UnavailableReason: null }
                ? (item.State.InstalledRevision, item.Release.ManifestSha256) : null;
    }

    internal ExtensionDetails? ReadDetails(string id)
    {
        lock (_gate)
        {
            if (!_installed.TryGetValue(id, out var value) || !value.State.IsInstalled) return null;
            var entry = value.Release;
            return new(id, value.State.InstalledRevision, entry.PackageVersion, Manifest(entry), Documents(entry), entry.ArtifactSha256);
        }
    }

    internal ExtensionCatalogView ReadCatalog(ExtensionStoreChannel channel)
    {
        if (!Enum.IsDefined(channel)) throw new ArgumentException("extension_channel_invalid");
        lock (_gate) return _catalogs[channel];
    }

    internal ExtensionCatalogView Refresh(ExtensionStoreChannel channel)
    {
        if (!Enum.IsDefined(channel)) throw new ArgumentException("extension_channel_invalid");
        lock (_gate)
        {
            var previous = _catalogs[channel];
            var next = CreateCatalog(channel, previous.Identity.Sequence + 1, previous.Entries);
            _catalogs[channel] = next;
            Notify();
            return next;
        }
    }

    internal ExtensionCatalogDetails? ReadCatalogDetails(ExtensionCatalogIdentity identity, string id)
    {
        lock (_gate)
        {
            var catalog = _catalogs[identity.Channel];
            var entry = catalog.Identity == identity ? catalog.Entries.SingleOrDefault(item => item.ExtensionId == id) : null;
            return entry is null ? null : new(identity, id, entry.PackageVersion, Manifest(entry), Documents(entry));
        }
    }

    internal LocalExtensionSnapshot ReadLocal()
    { lock (_gate) return new(_local.Values.ToArray(), null, false, _revision); }

    internal ExtensionApplyState? ReadOperation(Guid operationId, string subject)
    {
        lock (_gate) return _operations.TryGetValue(operationId, out var operation) &&
            (operation.Subject is null || operation.Subject == subject) ? operation.Result : null;
    }

    internal ExtensionOperationPage ListOperations(string subject, int offset, int limit)
    {
        lock (_gate)
        {
            var page = _operations.Values.Where(item => item.Subject is null || item.Subject == subject)
                .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Result.Operation.OperationId)
                .Skip(offset).Take(limit + 1).Select(item => new ExtensionOperationItem(
                    item.Result.Operation.OperationId, item.CreatedAt, item.Result.ExtensionId,
                    item.Result.Action, item.Result.Operation.Status, item.Result.Outcome)).ToArray();
            return new(page.Take(limit).ToArray(), page.Length > limit && offset + limit <= 10000 ? offset + limit : null);
        }
    }

    internal ExtensionApplyAccepted Apply(Guid operationId, string subject, ExtensionApplyCommand command,
        HostSettingsSnapshot settings)
    {
        ExtensionIdentifiers.Require(command.ExtensionId);
        lock (_gate)
        {
            if (Replay(operationId, subject, command)) return new(operationId, operationId, "completed");
            var id = command.ExtensionId;
            var original = _installed.GetValueOrDefault(id);
            var remove = command.Action == ExtensionApplyAction.Remove;
            if (remove && original is null) throw new ExtensionApplyException("extension_not_installed");
            if (command.ExpectedSettingsRevision != settings.Revision)
                throw new ExtensionApplyException("extension_settings_revision_conflict");
            var candidate = remove ? null : SelectRelease(command);
            if (remove && (command.Catalog is not null || command.Candidate is not null))
                throw new ExtensionApplyException("extension_remove_candidate_forbidden");
            var desired = settings.Values.Extensions.SingleOrDefault(item => item.ExtensionId == id)?.Enabled
                ?? original?.State.DesiredEnabled ?? true;
            var previous = original is null ? null : new ExtensionInstalledRevision(original.State.InstalledRevision,
                original.State.IsInstalled, Package(original.Release));
            _ = ExtensionApplyPolicy.Freeze(new(command.Action, id, command.ExpectedInstalledRevision,
                candidate is null ? null : Package(candidate)), previous, desired,
                original?.State.ActivationId is null ? ExtensionObservedActivity.None : ExtensionObservedActivity.Active,
                command.Catalog?.Channel == ExtensionStoreChannel.Develop);
            if (command.Action == ExtensionApplyAction.Upgrade && original!.Release.PackageVersion != candidate!.PackageVersion &&
                !ExtensionUpgradeSource.IsNewer(candidate.PackageVersion, original.Release.PackageVersion))
                throw new ExtensionApplyException("extension_package_downgrade_rejected");
            var state = remove
                ? new ExtensionRuntimeState(id, original!.State.InstalledRevision + 1, false, desired, null, null)
                : Installed(candidate!, command.ExpectedInstalledRevision + 1, desired);
            _installed[id] = new(state, candidate ?? original!.Release);
            Record(operationId, subject, command, "extension.apply", state,
                remove ? ExtensionApplyOutcome.Removed : ExtensionApplyOutcome.Installed, command.Action);
            return new(operationId, operationId, "completed");
        }
    }

    private ExtensionCatalogEntry SelectRelease(ExtensionApplyCommand command)
    {
        var catalog = command.Catalog is { } identity ? _catalogs.GetValueOrDefault(identity.Channel) : null;
        if (catalog is null || catalog.Identity != command.Catalog)
            throw new ExtensionApplyException("extension_apply_selection_changed");
        var entry = catalog.Entries.SingleOrDefault(item => item.ExtensionId == command.ExtensionId)
            ?? throw new ExtensionApplyException("extension_not_installed");
        if (entry != command.Candidate) throw new ExtensionApplyException("extension_apply_selection_changed");
        if (AutomaticUpdatePolicy.CompareVersions(entry.MinHostVersion, UpdateReleaseTrust.CurrentVersion) > 0)
            throw new ExtensionApplyException("extension_host_version_unsupported");
        return entry;
    }

    internal ExtensionRuntimeState? Reconcile(ExtensionRuntimeSelection selection, string subject, HostSettingsSnapshot settings)
    {
        lock (_gate)
        {
            if (!_installed.TryGetValue(selection.ExtensionId, out var item)) return null;
            var state = item.State;
            if (settings.Revision != selection.ExpectedSettingsRevision || state.InstalledRevision != selection.ExpectedInstalledRevision)
                throw new ExtensionApplyException("extension_runtime_revision_conflict");
            if (!state.IsInstalled) throw new ExtensionApplyException("extension_not_installed");
            var enabled = settings.Values.Extensions.SingleOrDefault(value => value.ExtensionId == state.ExtensionId)?.Enabled
                ?? state.DesiredEnabled;
            if (enabled == state.DesiredEnabled)
                return item.PreferenceOperation is { } prior && _operations[prior].Subject == subject
                    ? state with { OperationId = prior } : state;
            state = state with { DesiredEnabled = enabled, ActivationId = enabled && state.UnavailableReason is null ? Guid.NewGuid() : null };
            var operation = Guid.NewGuid();
            _installed[state.ExtensionId] = item with { State = state, PreferenceOperation = operation };
            Record(operation, subject, selection, "extension.reconcile", state,
                enabled ? ExtensionApplyOutcome.Enabled : ExtensionApplyOutcome.Disabled);
            return state with { OperationId = operation };
        }
    }

    internal LocalExtensionApply ApplyLocal(string candidateId, Guid operationId, string subject, bool reject)
    {
        lock (_gate)
        {
            var request = (candidateId, reject);
            var status = reject ? "rejected" : "installed";
            if (Replay(operationId, subject, request)) return new(operationId, status);
            if (!_local.TryGetValue(candidateId, out var candidate))
                throw new ExtensionApplyException("extension_local_candidate_changed");
            if (!reject && candidate.State != "pendingApproval")
                throw new ExtensionApplyException("extension_local_source_unverified");
            var id = candidate.ExtensionId;
            var release = Release(id, candidate.Name, candidate.PackageVersion);
            var state = reject ? new ExtensionRuntimeState(id, 0, false, false, null, null)
                : Installed(release, (_installed.GetValueOrDefault(id)?.State.InstalledRevision ?? 0) + 1, true, unofficial: true);
            if (!reject) _installed[id] = new(state, release);
            _local.Remove(candidateId);
            Record(operationId, subject, request, reject ? "extension.local.reject" : "extension.apply", state,
                reject ? ExtensionApplyOutcome.Rejected : ExtensionApplyOutcome.Installed,
                reject ? null : ExtensionApplyAction.Install);
            return new(operationId, status);
        }
    }

    private bool Replay(Guid id, string subject, object request)
    {
        if (id == Guid.Empty || subject is not { Length: >= 1 and <= 256 } || subject.Any(char.IsControl))
            throw new ArgumentException("extension_operation_identity_invalid");
        if (!_operations.TryGetValue(id, out var receipt)) return false;
        if (receipt.Subject != subject || !receipt.Request.Equals(request)) throw new OperationConflictException();
        return true;
    }

    private void Record(Guid id, string? subject, object request, string kind, ExtensionRuntimeState state,
        ExtensionApplyOutcome outcome, ExtensionApplyAction? action = null)
    {
        var operation = new OperationSnapshot(id, kind, "completed", id);
        _operations.Add(id, new(subject, request, new(operation, state.ExtensionId, JournalPhase.Committed,
            outcome, state.InstalledRevision, state.IsInstalled, state.ActivationId) { Action = action }, DateTimeOffset.UtcNow));
        Notify();
    }

    private void Notify()
    {
        Interlocked.Increment(ref _revision);
        Changed?.Invoke();
    }

    private static ExtensionPackageIdentity Package(ExtensionCatalogEntry entry) => new(entry.ExtensionId, entry.PackageVersion,
        ExtensionPackageKind.ManagedCode, entry.ArtifactSha256, entry.ManifestSha256);
}
