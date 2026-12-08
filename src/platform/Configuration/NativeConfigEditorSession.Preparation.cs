using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed partial class NativeConfigEditorSession
{
    private EditorPlans Prepare(Guid sessionId, ConfigurationEditRequest request,
        Func<ConfigurationTarget, FileTreeSnapshot, FileTreeSnapshot>? initialize)
    {
        var plans = new List<PreparedConfigurationPlan>();
        var revisions = new ProfileSnapshotService.Revisions(_instance, _database, _contracts);
        var blobs = new RuntimePayloadStore(_instance, _contracts);
        var archive = new RuntimeTreeTransfer(new(SnapshotBudget.Default), blobs);
        try
        {
            foreach (var target in request.Targets)
            {
                var targetPath = ConfigurationTargetPaths.Canonical(target.TargetPath);
                var saved = request.DraftBinding is null ? revisions.Read(target.Address) : null;
                if ((saved?.Revision ?? 0) != target.ExpectedRevision) throw new ConfigurationException("configuration_revision_conflict");
                if (saved is not null)
                {
                    ConfigurationRevisionPolicy.RequireCurrentContract(saved, target.Contract);
                    revisions.FreezeProfileContent(saved, default);
                }
                var before = archive.Capture(targetPath, default);
                var tree = initialize is null ? saved?.Tree ?? before.Snapshot : initialize(target, before.Snapshot);
                if (target.WritePolicy?.Adapter is { } rule)
                    tree = ApplyAdapter(sessionId, target.Address, target.ExpectedRevision, tree, rule, "editPrepare");
                var candidate = new ArchivedFileTree(tree, [], Array.AsReadOnly(tree.Entries.Where(entry => entry.Kind == FileObjectKind.File)
                    .Select(entry => new BlobReference($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!)).Distinct().ToArray()));
                var plan = new FrozenConfigurationExchange(_instance.InstanceId, sessionId, Guid.NewGuid(), JournalKind.ConfigEdit,
                    targetPath, PhysicalObjectIdentity.Read(Path.GetDirectoryName(targetPath)!), before, candidate)
                    { EditPolicy = target.WritePolicy, Editor = request.Editor,
                        PhysicalClaims = PhysicalResourceAdmission.Read(target.TargetPath, global::NexusPipeline.Core.Maintenance.ResourceClaimMode.Mutation, true) };
                plans.Add(new ConfigurationPlanCodec(_instance, blobs).Freeze(plan));
            }
            return new(plans);
        }
        catch { for (var index = plans.Count - 1; index >= 0; index--) plans[index].Dispose(); throw; }
    }

    private sealed class EditorPlans(List<PreparedConfigurationPlan> plans) : IDisposable
    {
        internal IReadOnlyList<PreparedConfigurationPlan> Plans => plans;

        public void Dispose()
        {
            for (var index = plans.Count - 1; index >= 0; index--) plans[index].Dispose();
        }
    }

    private ConfigurationEditCompletion ReadCandidate(ConfigurationEditStatus session, long expectedSessionRevision)
    {
        var changes = session.Resources.Select(resource =>
        {
            var binding = Binding(resource);
            var tree = binding.Prepared?.Plan.Candidate.Snapshot ?? binding.Plan.Candidate.Snapshot;
            if (binding.Plan.EditPolicy?.Adapter is { } rule)
                tree = ApplyAdapter(session.SessionId, resource.Address, resource.ExpectedRevision, tree, rule, "editCommit");
            return new ConfigurationRevisionChange(resource.Address, resource.ExpectedRevision, session.ExpectedBindingRevision,
                resource.Contract, tree, ConfigurationUpdateKind.Manual);
        }).ToImmutableArray();
        return new(session.SessionId, expectedSessionRevision, new(changes));
    }

    private void ValidateCandidate(ConfigurationEditStatus session, ConfigurationEditCompletion completion)
    {
        var blobs = new RuntimePayloadStore(_instance, _contracts);
        foreach (var resource in session.Resources)
        {
            var policy = Binding(resource).Plan.EditPolicy ?? throw new IOException("configuration_editor_write_policy_required");
            var tree = completion.Batch.Changes.Single(change => change.Address == resource.Address).Tree;
            new ConfigurationContentValidation(blobs).Require(session.SessionId, resource.Address, resource.ExpectedRevision, policy, tree);
        }
    }

    private BoundConfigurationJournal Binding(ConfigurationEditResource resource) => ConfigurationJournalBinding.Read(_instance,
        new OperationStateStore(_instance, _contracts).Read(resource.JournalId), _contracts, _database, null);

    internal ConfigurationEditAdapter? BindAdapter(string extensionId, string resourceId, string relativePath, ConfigurationDocumentAccess access, IReadOnlyList<string> arguments)
    {
        var activator = RequireEditorAdapter();
        using var root = AcquireEditorAdapter(extensionId);
        return activator.RequirePublishedRuntime(extensionId).InvokeAdapterAsync(root, () => { }, (executor, current) =>
        {
            var original = executor.ReadInputs();
            var manifest = new ExtensionManifestAdmission(_contracts).ReadCurrent(original.Manifest, extensionId);
            if ((manifest.Specialized?.EditorForbiddenArguments ?? []).Any(forbidden =>
                arguments.Any(value => value.Split('=')[0] == forbidden)))
                throw new ConfigurationException("configuration_editor_automatic_arguments_forbidden");
            var rule = manifest.Specialized?.EditorLifecycle;
            if (rule is null || rule.ResourceId != resourceId) return ValueTask.FromResult<ConfigurationEditAdapter?>(null);
            var selector = new ConfigurationSelector([new ConfigurationProperty(rule.Field)]);
            bool Covers(ConfigurationSelector value, bool descendants) => value.Steps.SequenceEqual(selector.Steps) || descendants && value.Steps.IsEmpty;
            if (!access.Read.Any(grant => Covers(grant.Selector, grant.Descendants)) ||
                !access.Write.Any(grant => Covers(grant.Selector, grant.Descendants)) || access.Protected.Any(value => Covers(value, true)))
                throw new ConfigurationException("configuration_edit_adapter_field_not_granted");
            current();
            return ValueTask.FromResult<ConfigurationEditAdapter?>(new(extensionId, HashEditBytes(original.Manifest), HashEditBytes(original.Script),
                resourceId, relativePath, rule.Field, rule.PrepareValue, rule.CommitValue));
        }).GetAwaiter().GetResult();
    }

    internal FileTreeSnapshot ApplyAdapter(Guid operationId, ConfigurationAddress address, long revision,
        FileTreeSnapshot tree, ConfigurationEditAdapter rule, string purpose)
    {
        var activator = RequireEditorAdapter();
        if (purpose is not ("editPrepare" or "editCommit") || address.ResourceId != rule.ResourceId || revision is < 0 or >= 9007199254740991)
            throw new ConfigurationException("configuration_edit_adapter_purpose_invalid");
        var entry = tree.Entries.SingleOrDefault(item => item.RelativePath == rule.RelativePath && item.Kind == FileObjectKind.File)
            ?? throw new ConfigurationException("configuration_edit_adapter_resource_missing");
        if (entry.SizeBytes > 1048576) throw new ConfigurationException("configuration_edit_adapter_resource_limit");
        var blobs = new RuntimePayloadStore(_instance, _contracts);
        var bytes = new byte[checked((int)entry.SizeBytes)];
        try
        {
            using (var source = blobs.OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!)))
                source.ReadExactly(bytes);
            var patch = EditorPatch(operationId, revision, entry, rule, purpose, bytes);
            using var root = AcquireEditorAdapter(rule.ExtensionId);
            activator.RequirePublishedRuntime(rule.ExtensionId).InvokeAdapterAsync(root, () => { }, (executor, current) =>
            {
                var original = executor.ReadInputs();
                if (HashEditBytes(original.Manifest) != rule.ManifestSha256 || HashEditBytes(original.Script) != rule.ScriptSha256)
                    throw new ConfigurationException("configuration_edit_adapter_changed");
                var request = new TaskAdapter
                {
                    Format = "nexus.task.adapter", Version = 1, Direction = "request", Phase = "configuration", Purpose = purpose,
                    ExtensionId = rule.ExtensionId, OperationId = operationId.ToString("D"),
                    Resources = [TaskResourceValue.Create(operationId, rule.ResourceId, patch.Binding.Revision, entry.Sha256!, bytes, ConfigurationSyntax.Json)
                        with { RelativePath = rule.RelativePath }]
                };
                var identity = new TaskMessageIdentity(rule.ExtensionId, operationId, "configuration", null, null, null);
                var response = executor.Execute(JsonSerializer.SerializeToUtf8Bytes(request), identity, default);
                if (response.Diagnostics?.Any(item => item.Severity == "blocking") == true || response.ConfigPatches is not { Count: 1 })
                    throw new ConfigurationException("configuration_edit_adapter_patch_required");
                var actual = ConfigurationPatchReader.Decode(response.ConfigPatches[0]);
                var expected = patch.Edits[0];
                if (actual.Binding != patch.Binding || actual.Edits is not [var edit] ||
                    !edit.Selector.Steps.SequenceEqual(expected.Selector.Steps) || edit.ExpectedExists != expected.ExpectedExists ||
                    !JsonElement.DeepEquals(edit.Expected, expected.Expected) || !JsonElement.DeepEquals(edit.Value, expected.Value))
                    throw new ConfigurationException("configuration_edit_adapter_patch_exceeds_declaration");
                current();
                return ValueTask.FromResult(true);
            }).GetAwaiter().GetResult();

            var grant = new ConfigurationAccessGrant(patch.Edits[0].Selector, false);
            using var document = new ConfigurationDocument(patch.Binding, ConfigurationSyntax.Json, new([grant], [grant], []), bytes);
            var content = document.Apply(patch);
            try
            {
                blobs.PersistContent(content, default);
                return tree with { Entries = Array.AsReadOnly(tree.Entries.Select(item => item == entry
                    ? item with { Sha256 = HashEditBytes(content), SizeBytes = content.Length } : item).ToArray()) };
            }
            finally { CryptographicOperations.ZeroMemory(content); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static ConfigurationPatchRequest EditorPatch(Guid operationId, long revision, FileTreeEntry entry,
        ConfigurationEditAdapter rule, string purpose, byte[] bytes)
    {
        using var parsed = StrictJson.Parse(bytes);
        var exists = parsed.RootElement.TryGetProperty(rule.Field, out var previous);
        var selector = new ConfigurationSelector([new ConfigurationProperty(rule.Field)]);
        return new(new(operationId, rule.ResourceId, checked(revision + 1), entry.Sha256!),
            [new(selector, exists ? previous.Clone() : JsonSerializer.SerializeToElement<object?>(null),
                JsonSerializer.SerializeToElement(purpose == "editPrepare" ? rule.PrepareValue : rule.CommitValue), exists)]);
    }

    private ExtensionActivator RequireEditorAdapter() => _activator ??
        throw new ConfigurationException("configuration_edit_adapter_unavailable");

    private ResourceOperationLease AcquireEditorAdapter(string extensionId) => _resources.TryAcquire(Guid.NewGuid(),
        [new("extension:" + extensionId, ResourceClaimMode.Reference), new("runtime:payloads", ResourceClaimMode.Reference)]).Lease
        ?? throw new ConfigurationException("configuration_edit_adapter_unavailable");

    private static string HashEditBytes(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
