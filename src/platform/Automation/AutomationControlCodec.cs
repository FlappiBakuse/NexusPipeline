using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Automation;

public sealed record AutomationControlChange(Guid OperationId, AutomationChanges Changes);
internal sealed record AutomationControlReorder(Guid OperationId, AutomationReorder Reorder);

public sealed class AutomationControlCodec(ContractReader contracts)
{
    public AutomationControlChange Read(ReadOnlyMemory<byte> bytes)
    {
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate the untrusted automation control request before decoding changes.
        using var json = contracts.Read(bytes, "control-automation-change.schema.json");
        return Decode(json.RootElement);
    }

    internal AutomationControlChange ReadParsed(JsonElement root)
    {
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate HTTP and MCP automation changes before applying them.
        contracts.RequireParsedSchema(root, "control-automation-change.schema.json");
        return Decode(root);
    }

    internal AutomationControlReorder ReadReorder(JsonElement root)
    {
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate the external automation reorder request before reading its identifiers.
        contracts.RequireParsedSchema(root, "control-automation-reorder.schema.json");
        var kind = Enum.Parse<AutomationDefinitionKind>(root.GetProperty("kind").GetString()!, true);
        return new(Id(root.GetProperty("operationId")),
            new(root.GetProperty("expectedCatalogRevision").GetInt64(), kind, Read(root, "ids", Id)) { GroupId = root.TryGetProperty("groupId", out var group) ? Id(group) : null });
    }

    private static AutomationControlChange Decode(JsonElement root)
    {
        return new(Id(root.GetProperty("operationId")), new(root.GetProperty("expectedCatalogRevision").GetInt64(),
            Read(root, "roots", item => new AutomationRoot(Id(item.GetProperty("id")), item.GetProperty("expectedRevision").GetInt64(),
                item.GetProperty("name").GetString()!, Enum.Parse<AutomationRootKind>(item.GetProperty("kind").GetString()!, true),
                item.GetProperty("path").GetString()!)),
            Read(root, "scripts", item => AutomationBundleCodec.Script(Wire<AutomationScriptScript>(item)) with { Revision = Revision(item) }),
            Read(root, "users", item => AutomationBundleCodec.User(Wire<AutomationRelationsUser>(item)) with { Revision = Revision(item) }),
            Read(root, "bindings", item => AutomationBundleCodec.Binding(Wire<AutomationRelationsBinding>(item)) with { Revision = Revision(item) }),
            Read(root, "queues", item => AutomationBundleCodec.Queue(Wire<AutomationRelationsQueue>(item)) with { Revision = Revision(item) }),
            Read(root, "schedules", item => AutomationBundleCodec.Schedule(Wire<AutomationRelationsSchedule>(item)) with { Revision = Revision(item) }),
            Read(root, "removed", item => new RemoveAutomationDefinition(
                Enum.Parse<AutomationDefinitionKind>(item.GetProperty("kind").GetString()!, true),
                Id(item.GetProperty("id")), item.GetProperty("expectedRevision").GetInt64())))
        {
            EmulatorGroups = Read(root, "emulatorGroups", item => EmulatorCatalogCodec.Read(Wire<EmulatorCatalogGroup>(item), Revision(item))),
            EmulatorInstances = Read(root, "emulatorInstances", item => EmulatorCatalogCodec.Read(Wire<EmulatorCatalogInstance>(item), Revision(item))),
            MergeEmulators = Read(root, "mergeEmulators", item => EmulatorCatalogCodec.Read(item.Deserialize<EmulatorCatalogCandidate>() ??
                throw new JsonException("automation_control_value_invalid"))),
            RestoreRemovedEmulators = root.TryGetProperty("restoreRemovedEmulators", out var restore) && restore.GetBoolean()
        });
    }
    private static ImmutableArray<T> Read<T>(JsonElement root, string name, Func<JsonElement, T> decode) =>
        root.TryGetProperty(name, out var rows) ? rows.EnumerateArray().Select(decode).ToImmutableArray() : [];
    private static long Revision(JsonElement item) => item.GetProperty("expectedRevision").GetInt64();
    private static T Wire<T>(JsonElement item) where T : class => item.GetProperty("value").Deserialize<T>() ??
        throw new JsonException("automation_control_value_invalid");
    private static Guid Id(JsonElement value)
    {
        var text = value.GetString();
        return Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty && id.ToString("D") == text
            ? id : throw new JsonException("automation_control_identity_invalid");
    }
}
