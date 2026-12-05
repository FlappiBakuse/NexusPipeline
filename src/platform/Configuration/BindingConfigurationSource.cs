using System.Text.Json;
using System.Security.Cryptography;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

internal static class BindingConfigurationSource
{
    internal const string ResourceId = "$script-source";

    internal static ConfigurationContractStamp Contract(AutomationScript script) => new(1,
        Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new {
            script.Id, script.RootId, script.ExtensionId, script.Executable, script.AdapterResources
        }, null))), null, false);

    internal static AutomationBinding Apply(RuntimePayloadStore blobs, AutomationBinding binding,
        AutomationScript script, FileTreeSnapshot tree)
    {
        if (tree.Shape != FileObjectKind.File || tree.Entries.Count != 1)
            throw new IOException("configuration_binding_source_invalid");
        var entry = tree.Entries.Single();
        using var stream = blobs.OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!));
        var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
        var wire = JsonSerializer.Deserialize<NexusPipeline.Platform.Serialization.Protocol.AutomationBindingSource>(bytes, RuntimeDocumentFile.Json)
            ?? throw new IOException("configuration_binding_source_invalid");
        var source = BindingSourceCodec.Read(wire);
        var next = binding with { Source = source };
        _ = Core.Automation.BindingScriptSource.Resolve(script, next);
        return next;
    }

    internal static ConfigurationRevisionChange Change(RuntimeInstance instance, ContractReader contracts, AutomationBinding binding,
        AutomationScript script, Core.Automation.BindingScriptSource source, string? digest, long expectedRevision)
    {
        var content = new RuntimePayloadStore(instance, contracts).PersistContent(BoundedJson.Serialize(BindingSourceCodec.Write(source), null), default);
        return new(new(binding.Id, ResourceId), expectedRevision, binding.Revision, Contract(script),
            new(FileObjectKind.File, [new("", FileObjectKind.File, content.SizeBytes, content.Sha256)]), ConfigurationUpdateKind.Manual)
            { SourceRequestDigest = digest };
    }
}
