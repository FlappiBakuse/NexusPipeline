using NexusPipeline.Core.Operations;
using System.Collections.Immutable;

namespace NexusPipeline.Core.Configuration;

public sealed record ConfigurationAddress
{
    public Guid BindingId { get; }
    public string ResourceId { get; }
    public ConfigurationAddress(Guid bindingId, string resourceId)
    {
        if (bindingId == Guid.Empty || string.IsNullOrWhiteSpace(resourceId) || resourceId.Length > 120 ||
            resourceId.Any(char.IsControl))
            throw new ConfigurationException("configuration_address_invalid");
        BindingId = bindingId; ResourceId = resourceId;
    }
}

public sealed record ConfigurationContractStamp(long Revision, string DefinitionSha256, string? InstanceKey, bool RequiresInstance);
public enum ConfigurationUpdateKind { Manual, Progress, Repair }
public sealed record ConfigurationRevision(ConfigurationAddress Address, long Revision, Guid UserId, Guid ScriptId,
    ConfigurationContractStamp Contract, FileTreeSnapshot Tree);
public sealed record ConfigurationRevisionChange(ConfigurationAddress Address, long ExpectedRevision, long ExpectedBindingRevision,
    ConfigurationContractStamp Contract, FileTreeSnapshot Tree, ConfigurationUpdateKind Kind)
{
    public string? SourceRequestDigest { get; init; }
}
public sealed record ConfigurationSaveResult(Guid OperationId, ConfigurationRevision Saved, FileTreeDelta Delta, bool IsNew)
{
    public bool HasChanges { get; init; } = true;
}

public static class ConfigurationRevisionPolicy
{
    public static ConfigurationRevisionChange Freeze(ConfigurationRevisionChange change)
    {
        if (change is null || change.Address is null || change.ExpectedRevision is < 0 or >= 9007199254740991 ||
            change.ExpectedBindingRevision is < 1 or > 9007199254740991 || !Enum.IsDefined(change.Kind))
            throw new ConfigurationException("configuration_change_invalid");
        ValidateContract(change.Contract);
        if (change.SourceRequestDigest is not null && !FileTreePolicy.Digest(change.SourceRequestDigest))
            throw new ConfigurationException("configuration_source_request_invalid");
        return change with { Tree = FileTreePolicy.Freeze(change.Tree) };
    }

    public static ConfigurationRevision Next(ConfigurationRevision? before, ConfigurationRevisionChange change, Guid userId, Guid scriptId)
    {
        change = Freeze(change);
        if (userId == Guid.Empty || scriptId == Guid.Empty) throw new ConfigurationException("configuration_owner_invalid");
        if ((before?.Revision ?? 0) != change.ExpectedRevision || before is not null &&
            (before.Address != change.Address || before.UserId != userId || before.ScriptId != scriptId))
            throw new ConfigurationException("configuration_revision_conflict");
        if (change.Kind != ConfigurationUpdateKind.Manual && (before is null || before.Contract != change.Contract))
            throw new ConfigurationException("configuration_contract_changed");
        return new(change.Address, checked(change.ExpectedRevision + 1), userId, scriptId, change.Contract, change.Tree);
    }

    public static void RequireCurrentContract(ConfigurationRevision? saved, ConfigurationContractStamp expected)
    {
        ValidateContract(expected);
        if (saved is null || saved.Contract != expected) throw new ConfigurationException("configuration_required");
    }

    public static void ValidateContract(ConfigurationContractStamp contract)
    {
        if (contract is null || contract.Revision is < 1 or > 9007199254740991 || !FileTreePolicy.Digest(contract.DefinitionSha256) ||
            contract.InstanceKey is { } key && (key.Length is < 1 or > 256 || key.Any(char.IsControl)))
            throw new ConfigurationException("configuration_contract_invalid");
        if (contract.RequiresInstance && contract.InstanceKey is null)
            throw new ConfigurationException("configuration_instance_selection_required");
    }
}

public sealed record ConfigurationRevisionBatch(ImmutableArray<ConfigurationRevisionChange> Changes);
public sealed record ConfigurationBatchResult(Guid OperationId, ImmutableArray<ConfigurationSaveResult> Items, bool IsNew);

public static class RevisionBatchPolicy
{
    public static ConfigurationRevisionBatch Freeze(ConfigurationRevisionBatch batch)
    {
        if (batch is null || batch.Changes.IsDefaultOrEmpty || batch.Changes.Length > 32)
            throw new ConfigurationException("configuration_batch_invalid");
        var changes = batch.Changes.Select(ConfigurationRevisionPolicy.Freeze).OrderBy(change => change.Address.ResourceId,
            StringComparer.Ordinal).ToImmutableArray();
        if (changes.Select(change => change.Address).Distinct().Count() != changes.Length ||
            changes.Select(change => change.Address.BindingId).Distinct().Count() != 1 ||
            changes.Select(change => change.ExpectedBindingRevision).Distinct().Count() != 1)
            throw new ConfigurationException("configuration_batch_owner_invalid");
        return new(changes);
    }
}

public interface IConfigurationRevisionStore
{
    ConfigurationRevision? Read(ConfigurationAddress address);
    ConfigurationSaveResult? Lookup(OperationIdentity operation, ConfigurationRevisionChange change);
    ConfigurationSaveResult Commit(OperationIdentity operation, ConfigurationRevisionChange change, DateTimeOffset acceptedAt);
}

public sealed record ConfigurationReadStamp(ConfigurationAddress Address, long ExpectedRevision,
    long ExpectedBindingRevision, ConfigurationContractStamp Contract, string RelativePath, string SourceSha256);

public static class ConfigurationReadPolicy
{
    public static ImmutableArray<ConfigurationReadStamp> Freeze(IReadOnlyList<ConfigurationReadStamp>? source)
    {
        if (source is null) return [];
        if (source.Count > 128) throw new ConfigurationException("configuration_read_set_limit");
        var result = source.Select(item =>
        {
            if (item is null || item.Address is null || item.Address.BindingId == Guid.Empty ||
                string.IsNullOrWhiteSpace(item.Address.ResourceId) || item.Address.ResourceId.Length > 120 ||
                item.Address.ResourceId.Any(char.IsControl) || item.ExpectedRevision is < 1 or > 9007199254740991 ||
                item.ExpectedBindingRevision is < 1 or > 9007199254740991 ||
                !FileTreePolicy.RelativePath(item.RelativePath) || !FileTreePolicy.Digest(item.SourceSha256))
                throw new ConfigurationException("configuration_read_set_invalid");
            ConfigurationRevisionPolicy.ValidateContract(item.Contract);
            return item with { };
        }).ToImmutableArray();
        if (result.Select(item => (item.Address, item.RelativePath.ToUpperInvariant())).Distinct().Count() != result.Length ||
            result.Select(item => item.Address.BindingId).Distinct().Count() > 1 ||
            result.Select(item => item.ExpectedBindingRevision).Distinct().Count() > 1 ||
            result.GroupBy(item => item.Address).Any(group => group.Select(item => (item.ExpectedRevision, item.Contract)).Distinct().Count() != 1))
            throw new ConfigurationException("configuration_read_set_invalid");
        return result;
    }
}
