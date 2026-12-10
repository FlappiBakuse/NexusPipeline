using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Settings;

internal sealed record DebugAdapterPlan(long ResourceRevision, bool ExtraTask, ImmutableArray<AdapterTask> Tasks);

internal static class DebugAdapterConfiguration
{
    internal const string ExtensionId = "debug-plugin-current";
    internal const string ResourceId = "project";
    internal const string RelativePath = "sample.json";
    internal const string TaskId = "task-6";
    internal const string Field = "extraTask";
    internal static readonly ConfigurationSelector Selector = new([new ConfigurationProperty(Field)]);

    internal static bool IsSample(AutomationScript script) => script.ExtensionId == ExtensionId &&
        script.AdapterResources is [{ ResourceId: ResourceId, RelativePath: RelativePath, Syntax: ConfigurationSyntax.Json } resource] &&
        resource.Access.Write.Any(grant => !grant.Descendants && grant.Selector.Steps.SequenceEqual(Selector.Steps));

    internal static bool ReadFlag(JsonElement? document) => document is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty(Field, out var member) && member.ValueKind == JsonValueKind.True;

    internal static bool ReadFlag(ProfileSnapshotService.Revisions revisions, ConfigurationRevision revision, string path)
    {
        var entry = revision.Tree.Entries.Single(item => item.RelativePath == path && item.Kind == FileObjectKind.File);
        using var input = revisions.OpenSavedFile(revision, entry);
        using var document = JsonDocument.Parse(input);
        return ReadFlag(document.RootElement);
    }

    internal static ImmutableArray<AdapterTask> Tasks(AutomationScript script, bool extraTask) =>
        DebugGameProfiles.Tasks(script.Order, null, false, script.ExtensionId, extraTask).Select(task =>
            new AdapterTask(task.TaskId, task.Title, task.IsSelected, task.IsEnabled, task.Dependencies.ToImmutableArray(), false,
                task.WorkflowRole == "technical" ? AdapterWorkflowRole.Technical : AdapterWorkflowRole.Business)).ToImmutableArray();

    internal static FileTreeSnapshot CreateTree(RuntimePayloadStore blobs, string path, bool extraTask)
    {
        var content = blobs.PersistContent(JsonSerializer.SerializeToUtf8Bytes(new { extraTask }), default);
        var file = new FileTreeEntry(path, FileObjectKind.File, content.SizeBytes, content.Sha256);
        return path.Length == 0 ? new(FileObjectKind.File, [file]) :
            new(FileObjectKind.Directory, [new("", FileObjectKind.Directory, 0, null), file]);
    }
}
