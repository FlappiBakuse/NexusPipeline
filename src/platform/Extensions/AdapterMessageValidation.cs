using System.Text.Json;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using static NexusPipeline.Platform.Serialization.ControlRequestJson;

namespace NexusPipeline.Platform.Extensions;

internal static class AdapterMessageValidation
{
    internal static ScriptSource Validate(ScriptSource source)
    {
        Require(source.Format == "nexus.script.source" && source.Version == 1 && source.Direction == "response" &&
            IsUuid(source.OperationId) && ExtensionId(source.ExtensionId) && source.Purpose is null or "edit" &&
            source.Candidates is { Count: <= 128 } && source.Candidates.All(ValidCandidate) &&
            source.Diagnostics is { } diagnostics && Strings(diagnostics, 128, 1, 120, unique: true) &&
            diagnostics.All(value => value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')));
        if (source.Editor is { } editor)
            Require(Text(editor.Executable, 1, 1024) && Strings(editor.Arguments, 64, 0, 4096) &&
                editor.Scopes.Count >= 1 && Strings(editor.Scopes, 32, 1, 1024, unique: true));
        if (source.AccountPreview is { } preview)
            Require(source.Purpose == "edit" && source.ExtensionId == "okww" && ValidAccountPreview(preview));
        return source;
    }

    private static bool ValidCandidate(ScriptSourceCandidate? candidate) =>
        candidate is not null && Text(candidate.CandidateId, 1, 1024) && Text(candidate.Title, 1, 1024) &&
        Text(candidate.Executable, 1, 1024) && Strings(candidate.Arguments, 64, 0, 4096) &&
        candidate.Resources.Count is >= 1 and <= 32 && candidate.Resources.All(resource =>
            resource is not null && Text(resource.ResourceId, 1, 120) && Text(resource.Path, 1, 1024) && resource.Syntax is "json" or "yaml") &&
        Strings(candidate.LogPaths, 16, 1, 1024, unique: true) &&
        (candidate.IsolationPath is null || Text(candidate.IsolationPath, 1, 1024)) &&
        (candidate.RunIdentity is null || Text(candidate.RunIdentity, 1, 256)) &&
        (candidate.Instance is not { } instance || Text(instance.Collection, 1, 128) && Text(instance.Identity, 1, 128) &&
            Text(instance.Value, 1, 128) && instance.Selection.Count >= 1 && Strings(instance.Selection, 8, 1, 128));

    private static bool ValidAccountPreview(ScriptSourceAccountPreview preview) =>
        preview.Mode is "enabled" or "disabled" or "unknown" && (preview.State switch
        {
            "ready" => preview.Accounts.Count is >= 1 and <= 128,
            "empty" or "invalid" => preview.Accounts.Count == 0,
            _ => false
        }) && preview.Accounts.All(account => account is not null && account.OverrideCount is >= 0 and <= 262144 &&
            account.Task is "DailyTask" or "RahaiBlocksTask" or "FarmEchoTask" or "NightmareNestTask" or "TacetTask" or
                "ForgeryTask" or "SimulationTask" or "CultivationTask" or "MergeEchoTask" or "EnhanceEchoTask" or
                "ChangeEchoTask" or "GardenTask" or "loginOnly" or "unknown");

    internal static TaskAdapter Validate(TaskAdapter message)
    {
        Require(message.Format == "nexus.task.adapter" && message.Version == 1 && ExtensionId(message.ExtensionId) &&
            IsUuid(message.OperationId) && message.Phase is "discover" or "configuration" or "observe" or "retry" &&
            (message.Phase is "observe" or "retry"
                ? IsUuid(message.RunId) && IsUuid(message.AttemptId) && Digest(message.PlanDigest)
                : message.RunId is null && message.AttemptId is null && message.PlanDigest is null));
        Require(message.Direction switch
        {
            "request" => message.Resources is not null,
            "response" => message.Compiled is null && (message.Phase switch
            {
                "discover" => message.Tasks is not null,
                "observe" => message.Observations is not null,
                "retry" => message.SelectedTaskIds is not null && Text(message.IdempotencyKey, 1, 256),
                "configuration" => message.Diagnostics is not null,
                _ => false
            }),
            _ => false
        });
        Require((message.Purpose is null || message is { Phase: "configuration", Direction: "request",
                Purpose: "run" or "editPrepare" or "editCommit" }) &&
            (message.Compiled is null || Digest(message.Compiled.Fingerprint)) &&
            (message.RepetitionOffsets is null || message is { Phase: "observe", Direction: "request", SelectedTaskIds: not null }) &&
            (message.IdempotencyKey is null || Text(message.IdempotencyKey, 1, 256)) &&
            (message.ObservationCheckpoint is null || Text(message.ObservationCheckpoint, 0, 65536)) &&
            message.UpstreamProcessId is null or >= 1 and <= uint.MaxValue);
        Require(Rows(message.Resources, 256, resource => ValidResource(resource, message.Compiled is not null)) &&
            Rows(message.Tasks, 4096, ValidTask) && Rows(message.Observations, 4096, ValidObservation) &&
            Rows(message.RepetitionOffsets, 4096, offset => Text(offset.TaskId, 1, 120) && offset.CompletedRepetitions is >= 0 and <= 99) &&
            Rows(message.LogEvents, 256, item => Text(item.SourceId, 1, 120) && Revision(item.Epoch) &&
                Revision(item.Sequence, 1) && Text(item.Text, 0, 65536)) &&
            Rows(message.Diagnostics, 256, item => Text(item.Code, 1, 120) && Text(item.ResourceId, 1, 120) &&
                item.Severity is "info" or "warning" or "blocking") &&
            Strings(message.SelectedTaskIds, 4096, 1, 120, unique: true) && Strings(message.LogLines, 256, 0, 65536) &&
            Rows(message.ConfigurationIntents, 256, _ => true) && Rows(message.ConfigPatches, 256, _ => true));
        foreach (var patch in (message.ConfigurationIntents ?? []).Concat(message.ConfigPatches ?? []))
            ControlRequestValidation.ValidatePatch(patch);
        return message;
    }

    private static bool ValidResource(TaskDefinitionsResource value, bool compiled) =>
        Text(value.ResourceId, 1, 120) && Digest(value.Sha256) && Text(value.Content, 0, 262144) &&
        (value.Revision is null || Revision(value.Revision.Value, 1)) &&
        (value.RelativePath is null || Text(value.RelativePath, 0, 1024)) &&
        (!compiled || value.RelativePath is not null && value.Revision is not null) &&
        (value.SourcePath is null || Text(value.SourcePath, 1, 1024)) &&
        value.Syntax is null or "opaque" or "json" or "jsonWithComments" or "yaml";

    private static bool ValidTask(TaskDefinitionsTask task) =>
        Text(task.TaskId, 1, 120) && Text(task.Title, 1, 256) &&
        (task.ExecutionTaskId is null || Text(task.ExecutionTaskId, 1, 120)) &&
        task.RepetitionLimit is null or >= 2 and <= 100 && task.RetrySafety is "safe" or "unknown" &&
        task.WorkflowRole is null or "business" or "technical" or "cleanup" &&
        Strings(task.Dependencies, 256, 1, 120, unique: true) &&
        Strings(task.RetryPrerequisites, 256, 1, 120, unique: true) &&
        (task.NativeResumeScope is null || task.NativeResumeScope.Count >= 1 && Strings(task.NativeResumeScope, 4096, 1, 120, unique: true)) &&
        (task.TitleLocales is null || task.TitleLocales.Count is >= 1 and <= 16 &&
            task.TitleLocales.All(pair => ExtensionMetadataReader.Locale(pair.Key) && pair.Value.ValueKind == JsonValueKind.String &&
                Text(pair.Value.GetString(), 1, 256))) &&
        (task.Projection is not { } projection || Text(projection.ResourceId, 1, 120) &&
            Text(projection.RelativePath, 0, 1024) && ValidProjection(projection.Selector) &&
            (projection.RepetitionSelector is null || ValidProjection(projection.RepetitionSelector)));

    private static bool ValidProjection(IReadOnlyList<JsonElement> selector) =>
        selector.Count is >= 1 and <= 32 && selector.All(ControlRequestValidation.ValidSelector);

    private static bool ValidObservation(TaskDefinitionsObservation item) =>
        Text(item.TaskId, 1, 120) && Text(item.ReasonCode, 1, 120) && item.State is "succeeded" or "partial" or "failed" or "unknown" &&
        item.CompletedRepetitions is null or >= 0 and <= 100 &&
        item.CompletionKind is null or "completed" or "satisfied" or "inapplicable" or "notExecuted";

    private static bool Rows<T>(IReadOnlyList<T>? values, int maximum, Func<T, bool> valid) where T : class =>
        values is null || values.Count <= maximum && values.All(value => value is not null && valid(value));

    private static bool Strings(IReadOnlyList<string>? values, int maximum, int shortest, int longest, bool unique = false) =>
        Rows(values, maximum, value => Text(value, shortest, longest)) &&
        (!unique || values is null || values.Distinct(StringComparer.Ordinal).Count() == values.Count);
}
