using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Configuration;

public sealed partial class NativeConfigEditorSession
{
    private const string SimulationCandidate = "debug-profile";
    private sealed record SimulationEditor(AutomationBinding Binding, AutomationScript Script, DraftBindingIdentity? Draft,
        ConfigurationAddress Address, ConfigurationContractStamp Contract, string Path, ConfigurationRevision? Source,
        ConfigurationDocumentAccess Access);
    private sealed record SimulationCompletion(bool Save, bool? ExtraTask, BindingEditorSave? Result);

    private async Task<ConfigurationEditStatus> BeginSimulationAsync(string subject, Guid sessionId, string digest, AutomationBinding binding,
        AutomationScript script, DraftBindingIdentity? draft, ConfigurationRevisionBatch? prior,
        ImmutableArray<GenericEditorResource> selected = default)
    {
        ValidateFinish(sessionId, subject, sessionId, 1);
        var state = GetSession(sessionId); await state.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            VerifyActive();
            if (ReadAcceptedSource(sessionId, subject, digest, draft) is { } replay) return replay;
            lock (_admissionGate) if (_stopping) throw new IOException("configuration_editor_stopping");
            var sample = DebugAdapterConfiguration.IsSample(script) ? script.AdapterResources.Single() : null;
            var generic = script.Kind == AutomationKind.Generic && script.ConfigurationPaths is [{ RelativePath: "sample.json" } path] ? path : null;
            if (sample is null && generic is null) throw new ConfigurationException("configuration_edit_adapter_unavailable");
            var address = new ConfigurationAddress(binding.Id, sample?.ResourceId ?? GenericConfigurationPolicy.ResourceId(generic!));
            var contract = sample is null ? GenericConfigurationPolicy.Contract(generic!) : AdapterConfigurationPolicy.Contract(script, sample);
            var relative = sample?.RelativePath ?? "";
            var access = sample?.Access ?? new([new(DebugAdapterConfiguration.Selector, false)], [new(DebugAdapterConfiguration.Selector, false)], []);
            var claims = new List<ResourceClaim>
            {
                new("automation:definitions", ResourceClaimMode.Reference), new("runtime:payloads", ResourceClaimMode.Reference),
                new(ProfileSnapshotService.Revisions.ResourceKey(address), ResourceClaimMode.Mutation)
            };
            if (sample is not null) claims.Add(new("extension:" + script.ExtensionId, ResourceClaimMode.Reference));
            state.Lease = _resources.TryAcquire(sessionId, claims).Lease ?? throw new ConfigurationException("configuration_resource_conflict");
            RequireSimulationBinding(binding, script, draft);
            var stored = draft is null ? _editProfiles.Read(address) : null;
            var priorChange = prior?.Changes.SingleOrDefault(change => change.Address == address);
            var source = priorChange is null ? stored : ConfigurationRevisionPolicy.Next(null, priorChange, binding.UserId, binding.ScriptId);
            if (source is not null) ConfigurationRevisionPolicy.RequireCurrentContract(source, contract);
            if (!selected.IsDefault && (selected.Length != 1 || selected[0] != new GenericEditorResource(address.ResourceId, stored?.Revision ?? 0)))
                throw new ConfigurationException("configuration_revision_conflict");
            var extraTask = false;
            if (source is not null)
            {
                using var input = OpenSimulationSource(source, SimulationEntry(source, relative), draft is not null);
                using var json = JsonDocument.Parse(input);
                extraTask = DebugAdapterConfiguration.ReadFlag(json.RootElement);
            }
            var status = new ConfigurationEditStatus(sessionId, 2, ConfigurationEditPhase.Editing, binding.Revision, [], null, true)
                { IsDraft = draft is not null, SimulationExtraTask = extraTask };
            state.Simulation = new(binding, script, draft, address, contract, relative, source, access);
            state.Subject = subject;
            state.LiveResult = new(status, digest);
            return status;
        }
        catch { if (state.LiveResult is null) state.Release(); throw; }
        finally { state.Gate.Release(); LeaveCall(); }
    }

    private void RequireSimulationBinding(AutomationBinding binding, AutomationScript script, DraftBindingIdentity? draft)
    {
        var catalog = new AutomationDefinitionStore(_database).Read();
        var current = draft is null ? catalog.Bindings.SingleOrDefault(item => item.Id == binding.Id) : DraftBindingOwner.Resolve(catalog, binding.Id, draft);
        if (current?.Revision != binding.Revision || catalog.Scripts.SingleOrDefault(item => item.Id == script.Id)?.Revision != script.Revision)
            throw new ConfigurationException("configuration_binding_revision_conflict");
        if (script.ExtensionId is { } extension)
            _ = ResolvedAdapterSelection.SimulationInstallation(_instanceLease, _database, _contracts,
                new(PhysicalPathPolicy.RuntimeApplicationDirectory(), Path.Combine(_instance.RuntimeRoot, "extensions")), extension);
    }

    private async Task<BindingEditorSave> SaveSimulationAsync(Guid operationId, string subject, Guid sessionId, long revision,
        bool? extraTask, DateTimeOffset acceptedAt, bool allowDraft)
    {
        ValidateFinish(operationId, subject, sessionId, revision);
        var state = GetSession(sessionId); await state.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            VerifyActive();
            var status = Required(sessionId, subject);
            if (!allowDraft && status.IsDraft) throw new ConfigurationException("configuration_editor_binding_save_required");
            if (ReadSimulationCompletion(operationId, subject, sessionId, revision, true, extraTask, out _) is not null)
                return state.SimulationFinished!.Result!;
            RequireOpen(status, revision, ConfigurationEditPhase.Editing);
            var edit = state.Simulation ?? throw new ConfigurationException("configuration_editor_session_unavailable");
            RequireSimulationBinding(edit.Binding, edit.Script, edit.Draft);
            var blobs = new RuntimePayloadStore(_instance, _contracts);
            var tree = EditSimulationTree(blobs, edit, operationId, extraTask ?? status.SimulationExtraTask!.Value);
            var change = new ConfigurationRevisionChange(edit.Address, status.IsDraft ? 0 : edit.Source?.Revision ?? 0,
                edit.Binding.Revision, edit.Contract, tree, ConfigurationUpdateKind.Manual);
            BindingEditorSave result;
            if (edit.Draft is { } draft)
            {
                var source = new BindingScriptSource(SimulationCandidate, edit.Script.RootId, edit.Script.Executable, edit.Script.Arguments,
                    edit.Script.ConfigurationPaths, edit.Script.LogPaths);
                var changes = edit.Script.Kind == AutomationKind.Generic ? ImmutableArray.Create(change) :
                    [change, BindingConfigurationSource.Change(_instance, _contracts, edit.Binding, edit.Script, source, null, 0)];
                Drafts.Stage(operationId, subject, sessionId, SimulationFinishDigest(sessionId, revision, extraTask), draft, new(changes), null, null);
                _database.Write((connection, transaction) =>
                {
                    var begin = new OperationIdentity(sessionId, subject, state.LiveResult!.SourceDigest!, DraftBeginKind);
                    if (OperationRows.Accept(connection, transaction, begin, acceptedAt).IsNew)
                        WriteEditResult(connection, transaction, status with { SimulationExtraTask = null }, ConfigurationEditPhase.Cancelled, operationId);
                    else RequireTerminal(Required(connection, transaction, sessionId, subject), operationId, ConfigurationEditPhase.Cancelled);
                    return true;
                }, durable: true);
                result = new(null, null, false) { DraftCandidate = operationId };
            }
            else
            {
                var batch = new ConfigurationRevisionBatch([change]);
                using var prepared = _editProfiles.Prepare(batch);
                var saved = _editProfiles.Commit(ProfileSnapshotService.Revisions.Identity(operationId, subject, batch), prepared, acceptedAt);
                result = new(saved, null, false);
            }
            CompleteSimulation(state, status, operationId, true, extraTask, result);
            return result;
        }
        finally { state.Gate.Release(); LeaveCall(); }
    }

    private FileTreeSnapshot EditSimulationTree(RuntimePayloadStore blobs, SimulationEditor edit, Guid operationId, bool extraTask)
    {
        if (edit.Source is not { } source) return DebugAdapterConfiguration.CreateTree(blobs, edit.Path, extraTask);
        var entry = SimulationEntry(source, edit.Path);
        using var input = OpenSimulationSource(source, entry, edit.Draft is not null);
        var bytes = new byte[checked((int)entry.SizeBytes)]; input.ReadExactly(bytes);
        using var json = JsonDocument.Parse(bytes);
        var exists = json.RootElement.TryGetProperty(DebugAdapterConfiguration.Field, out var current);
        var binding = new ConfigurationPatchBinding(operationId, edit.Address.ResourceId, source.Revision, entry.Sha256!);
        using var document = new ConfigurationDocument(binding, ConfigurationSyntax.Json, edit.Access, bytes);
        var content = blobs.PersistContent(document.Apply(new(binding, [new(DebugAdapterConfiguration.Selector,
            exists ? current : JsonSerializer.SerializeToElement<object?>(null), JsonSerializer.SerializeToElement(extraTask), exists)])), default);
        return source.Tree with { Entries = source.Tree.Entries.Select(item => item == entry
            ? entry with { Sha256 = content.Sha256, SizeBytes = content.SizeBytes } : item).ToArray() };
    }

    private static FileTreeEntry SimulationEntry(ConfigurationRevision source, string path) =>
        source.Tree.Entries.Single(item => item.RelativePath == path && item.Kind == FileObjectKind.File);

    private Stream OpenSimulationSource(ConfigurationRevision source, FileTreeEntry entry, bool draft) => draft
        ? new RuntimePayloadStore(_instance, _contracts).OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!))
        : _editProfiles.OpenSavedFile(source, entry);

    private async Task<ConfigurationEditStatus> CancelSimulationAsync(Guid operationId, string subject, Guid sessionId, long revision)
    {
        ValidateFinish(operationId, subject, sessionId, revision);
        var state = GetSession(sessionId); await state.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            VerifyActive();
            var status = Required(sessionId, subject);
            if (ReadSimulationCompletion(operationId, subject, sessionId, revision, false, null, out _) is { } replay) return replay;
            RequireOpen(status, revision, ConfigurationEditPhase.Editing);
            return CompleteSimulation(state, status, operationId, false, null, null);
        }
        finally { state.Gate.Release(); LeaveCall(); }
    }

    private static ConfigurationEditStatus CompleteSimulation(Session state, ConfigurationEditStatus status, Guid operationId,
        bool save, bool? extraTask, BindingEditorSave? result)
    {
        var completed = status with { Revision = status.Revision + 1, Phase = save && !status.IsDraft ? ConfigurationEditPhase.Saved :
            ConfigurationEditPhase.Cancelled, CompletionOperationId = operationId, SimulationExtraTask = null };
        state.SimulationFinished = new(save, extraTask, result);
        state.LiveResult = new(completed, state.LiveResult!.SourceDigest);
        state.Simulation = null;
        state.Release();
        return completed;
    }

    private ConfigurationEditStatus? ReadSimulationCompletion(Guid operationId, string subject, Guid sessionId, long revision,
        bool save, bool? extraTask, out Guid? draftCandidate)
    {
        draftCandidate = null;
        var completed = Read(sessionId, subject);
        if (completed?.CompletionOperationId != operationId) return null;
        var receipt = _sessions[sessionId].SimulationFinished ?? throw new OperationConflictException();
        if (completed.Revision != revision + 1 || receipt.Save != save || receipt.ExtraTask != extraTask) throw new OperationConflictException();
        draftCandidate = receipt.Result?.DraftCandidate;
        if (draftCandidate is { } id && !Drafts.HasStagedResult(id, subject, sessionId, SimulationFinishDigest(sessionId, revision, extraTask)))
            return null;
        return completed;
    }

    private static string SimulationFinishDigest(Guid sessionId, long revision, bool? extraTask) => Digest(new { sessionId, revision, extraTask });
}
