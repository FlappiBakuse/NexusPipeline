using System.Text.Json;
using System.Text.RegularExpressions;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization.Protocol;
using static NexusPipeline.Platform.Serialization.ControlRequestJson;

namespace NexusPipeline.Platform.Serialization;

internal static class ControlRequestValidation
{
    internal static ControlExecutionCancellation Validate(this ControlExecutionCancellation body)
    {
        Envelope(body.Format, body.Version, "execution-cancellation");
        Require(IsUuid(body.RunId) && IsUuid(body.AttemptId));
        return body;
    }

    internal static ControlEmulatorDiscover Validate(this ControlEmulatorDiscover body)
    {
        Envelope(body.Format, body.Version, "emulator-discover");
        Require(body.ExpectedCatalogRevision is null || Revision(body.ExpectedCatalogRevision.Value));
        Require(body.RootIds is null || ValidIds(body.RootIds, 0, 32));
        return body;
    }

    internal static MediaGrantBody Validate(this MediaGrantBody body)
    {
        Envelope(body.Format, body.Version, "media-grant");
        Require(IsUuid(body.RunId) && IsUuid(body.AttemptId));
        return body;
    }

    internal static RecordRetirementBody Validate(this RecordRetirementBody body)
    {
        Envelope(body.Format, body.Version, "record-retirement");
        Require(IsUuid(body.OperationId) && (body.AfterSha256 == "" || Digest(body.AfterSha256)) && body.Limit is >= 1 and <= 128);
        return body;
    }

    internal static ControlConfigurationImport Validate(this ControlConfigurationImport body)
    {
        Envelope(body.Format, body.Version, "configuration-import");
        Require(IsUuid(body.OperationId) && IsUuid(body.BindingId) && Revision(body.ExpectedBindingRevision, 1) &&
            Revision(body.ExpectedScriptRevision, 1));
        Require(body.Resources.Count is >= 1 and <= 32 && body.Resources.All(item =>
            item is not null && Text(item.ResourceId, 1, 120) && item.ExpectedRevision is >= 0 and < MaximumRevision));
        Require(body.CandidateId is null && body.ExpectedInstalledRevision is null ||
            Text(body.CandidateId, 1, 1024) && body.ExpectedInstalledRevision is >= 1 and <= MaximumRevision);
        return body;
    }

    internal static ScriptRootBody Validate(this ScriptRootBody body)
    {
        Envelope(body.Format, body.Version, "script-root");
        Require(Text(body.RootPath, 1, 32767));
        return body;
    }

    internal static ControlScriptSource Validate(this ControlScriptSource body)
    {
        Envelope(body.Format, body.Version, "script-source");
        Require(IsUuid(body.OperationId) && ExtensionId(body.ExtensionId) && Revision(body.ExpectedInstalledRevision, 1) &&
            Text(body.RootPath, 1, 32767) && body.Purpose is null or "edit");
        return body;
    }

    internal static ControlAutomationReorder Validate(this ControlAutomationReorder body)
    {
        Envelope(body.Format, body.Version, "automation-reorder");
        Require(IsUuid(body.OperationId) && Revision(body.ExpectedCatalogRevision) &&
            body.Kind is "script" or "user" or "queue" or "emulatorGroup" or "emulatorInstance" &&
            (body.GroupId is null || IsUuid(body.GroupId)) && ValidIds(body.Ids, 1, 4096));
        return body;
    }

    internal static ControlAdapterCommand Validate(this ControlAdapterCommand body)
    {
        Envelope(body.Format, body.Version, "adapter-command");
        Require(body.Action is "discover" or "propose" or "previewRepair" or "applyRepair");
        Require(body.Action is "previewRepair" or "applyRepair"
            ? body.CandidateIndex is >= 0 and <= 255 && Digest(body.ProposalDigest)
            : body.CandidateIndex is null && body.ProposalDigest is null);
        var selection = body.Selection;
        Require(IsUuid(selection.OperationId) && IsUuid(selection.BindingId) && ExtensionId(selection.ExtensionId) &&
            Revision(selection.ExpectedBindingRevision, 1) && Revision(selection.ExpectedInstalledRevision, 1));
        Require(selection.Resources.Count <= 64 && selection.Resources.All(item => item is not null &&
            Text(item.ResourceId, 1, 120) && Revision(item.ExpectedRevision, 1) && Text(item.RelativePath, 0, 1024)));
        Require(selection.ConfigurationIntents is null || selection.ConfigurationIntents.Count <= 256 &&
            selection.ConfigurationIntents.All(item => item is not null));
        foreach (var patch in selection.ConfigurationIntents ?? []) ValidatePatch(patch);
        return body;
    }

    internal static ControlConfigurationValue Validate(this ControlConfigurationValue body)
    {
        Envelope(body.Format, body.Version, "configuration-value");
        Require(Revision(body.ExpectedBindingRevision, 1) && Text(body.RelativePath, 0, 1024) &&
            body.Syntax is "json" or "jsonWithComments" or "yaml" or "ini");
        ValidatePatch(body.Patch);
        return body;
    }

    internal static void ValidatePatch(ConfigPatch patch)
    {
        Require(patch.Format == "nexus.config.patch" && patch.Version == 1 && IsUuid(patch.OperationId) &&
            Text(patch.ResourceId, 1, 120) && patch.ExpectedRevision >= 1 && Digest(patch.SourceSha256));
        Require(patch.Edits.Count is >= 1 and <= 256 && patch.Edits.All(edit => edit is not null &&
            (edit.ExpectedExists is not false || edit.Expected.ValueKind == JsonValueKind.Null) &&
            edit.Selector.Count is >= 1 and <= 64 && edit.Selector.All(ValidSelector)));
    }

    internal static bool ValidSelector(JsonElement step)
    {
        if (step.ValueKind == JsonValueKind.String) return Text(step.GetString(), 1, 256);
        if (step.ValueKind == JsonValueKind.Number) return step.TryGetInt32(out var index) && index >= 0;
        return step.ValueKind == JsonValueKind.Object && step.EnumerateObject().Count() == 1 &&
            step.TryGetProperty("match", out var match) && match.ValueKind == JsonValueKind.Object &&
            match.EnumerateObject().Count() == 2 && match.TryGetProperty("property", out var property) &&
            property.ValueKind == JsonValueKind.String && Text(property.GetString(), 1, 256) &&
            match.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String && Text(value.GetString(), 1, 256);
    }

    internal static ControlExtensionApply Validate(this ControlExtensionApply body)
    {
        Envelope(body.Format, body.Version, "extension-apply");
        var command = body.Command;
        Require(IsUuid(body.OperationId) && command.Action is "install" or "upgrade" or "remove" &&
            ExtensionKey(command.ExtensionId) && Revision(command.ExpectedInstalledRevision) && Revision(command.ExpectedSettingsRevision));
        if (command.Catalog.ValueKind != JsonValueKind.Null)
        {
            var catalog = Read(command.Catalog, Default.ExtensionCatalogBody);
            Require(catalog.Channel is "stable" or "develop" && IsUuid(catalog.GenerationId) &&
                Revision(catalog.Sequence, 1) && Digest(catalog.Sha256));
        }
        if (command.Candidate.ValueKind != JsonValueKind.Null)
        {
            var candidate = Read(command.Candidate, Default.ExtensionCandidateBody);
            Require(ExtensionKey(candidate.ExtensionId) && Text(candidate.ArtifactName, 1, 256) &&
                Text(candidate.PackageVersion, 1, 256) && candidate.Kind is "managed-code" or "data-specialized" &&
                Text(candidate.MinHostVersion, 1, 256) && Text(candidate.SdkVersion, 1, 256) && Text(candidate.ArtifactUrl, 0, 2048) &&
                candidate.ArtifactBytes is >= 1 and <= 1073741824 && Digest(candidate.ArtifactSha256) && Digest(candidate.ManifestSha256));
        }
        return body;
    }

    internal static ControlExtensionReconcile Validate(this ControlExtensionReconcile body)
    {
        Require(ExtensionKey(body.ExtensionId) && Revision(body.ExpectedInstalledRevision, 1) &&
            Revision(body.ExpectedSettingsRevision));
        return body;
    }

    internal static ControlInterfaceChange Validate(this ControlInterfaceChange body)
    {
        Envelope(body.Format, body.Version, "interface-change");
        var values = body.Values;
        Require(IsUuid(body.OperationId) && body.ExpectedRevision >= 0 && values.Theme is "dark" or "light" or "system" &&
            values.Locale is "zh-CN" or "en-US");
        const string cards = @"\A[a-z][a-z0-9.-]{0,95}\z";
        const string settings = @"\A(?:service|remote|proxy|advanced|updates|diagnostics|debug|extension:[a-z0-9-]{1,80}:[a-z0-9-]{1,40})\z";
        Require(OrderedKeys(values.DashboardCards, cards) && OrderedKeys(values.PinnedSettings, settings) &&
            OrderedKeys(values.CollapsedSettings, settings) &&
            (values.DashboardAvailableCards is null || OrderedKeys(values.DashboardAvailableCards, cards)));
        if (values.DashboardSizes is { } sizes)
            Require(sizes.Count <= 128 && sizes.All(pair => Regex.IsMatch(pair.Key, cards) &&
                pair.Value is "auto" or "small" or "medium" or "large" or "extra"));
        return body;
    }

    internal static ControlServiceSettings Validate(this ControlServiceSettings body)
    {
        Envelope(body.Format, body.Version, "service-settings");
        Require(IsUuid(body.OperationId) && Revision(body.ExpectedRevision) && Port(body.Service.WebPort, true) &&
            Port(body.Service.McpPort, false));
        return body;
    }

    internal static ControlHostSettings Validate(this ControlHostSettings body)
    {
        Envelope(body.Format, body.Version, "host-settings");
        var values = body.Values;
        Require(IsUuid(body.OperationId) && Revision(body.ExpectedRevision) && values.HistoryRetentionDays is >= 1 and <= 180 &&
            values.LogLevel is "debug" or "info" or "warning" or "error" or "fatal" && values.Locale is "zhCn" or "enUs" &&
            values.Desktop.Mode is "desktop" or "browser" && Port(values.Service.WebPort, true) && Port(values.Service.McpPort, false));
        Require(values.Proxy.Mode is "none" or "system" or "http" && Text(values.Proxy.UserName, 0, 256) &&
            (values.Proxy.Url is null || Text(values.Proxy.Url, 0, 2048)));
        Require(values.Updates.Channel is "stable" or "prerelease" && values.Updates.PluginSource is "stable" or "develop" &&
            (values.Updates.SourceUrl is null || Text(values.Updates.SourceUrl, 0, 2048)));
        Require(values.AutomaticRetry.BackoffSeconds is >= 0 and <= 86400 && values.Extensions.Count <= 256 &&
            values.Extensions.All(item => item is not null && ExtensionKey(item.ExtensionId)));
        return body;
    }

    internal static ControlMaintenancePrepare Validate(this ControlMaintenancePrepare body)
    {
        Envelope(body.Format, body.Version, "maintenance-prepare");
        Require(IsUuid(body.OperationId) && body.Feed.Channel is "stable" or "prerelease" &&
            Revision(body.Feed.Sequence, 1) && Digest(body.Feed.Sha256) && Text(body.HostVersion, 1, 80) &&
            body.Timing is "now" or "nextStartup" or "whenIdle" && body.Window.Mode is "desktop" or "browser" or "headless" &&
            Text(body.Window.Route, 1, 256) && body.Window.Route[0] == '/');
        return body;
    }

    internal static ControlNativeEditor Validate(this ControlNativeEditor body)
    {
        Envelope(body.Format, body.Version, "native-editor");
        Require(IsUuid(body.SessionId) && IsUuid(body.BindingId) && IsUuid(body.EditorRootId) &&
            Revision(body.ExpectedBindingRevision, 1) && Revision(body.ExpectedScriptRevision, 1) &&
            Revision(body.ExpectedEditorRootRevision, 1) && Text(body.EditorRelativePath, 1, 240) &&
            Regex.IsMatch(body.EditorRelativePath, @"\A(?!/)(?!.*(?:\A|/)\.\.(?:/|\z))[A-Za-z0-9_.@/-]+\z"));
        Require(body.Arguments.Count <= 256 && body.Arguments.All(item => Text(item, 0, 32767)) &&
            body.Resources.Count is >= 1 and <= 32 && body.Resources.All(item => item is not null &&
                Text(item.ResourceId, 1, 120) && item.ExpectedRevision is >= 0 and < MaximumRevision));
        return body;
    }

    internal static NativeEditorFinishBody Validate(this NativeEditorFinishBody body)
    {
        Envelope(body.Format, body.Version, "native-editor-finish");
        Require(IsUuid(body.OperationId) && Revision(body.ExpectedSessionRevision, 1));
        return body;
    }

    internal static ControlProjectSurface Validate(this ControlProjectSurface body)
    {
        var context = body.Context;
        Require(context.SurfaceId is "automation.binding.editor" or "automation.script.editor" &&
            IsUuid(context.InstanceId) && IsUuid(context.EntityId) && (body.OperationId is null || IsUuid(body.OperationId)));
        if (body.DraftBinding is { } draft)
            Require(IsUuid(draft.UserId) && IsUuid(draft.ScriptId) && Revision(draft.ScriptRevision, 1) &&
                (draft.CandidateId is null || IsUuid(draft.CandidateId)));
        return body;
    }

    internal static DesktopChannel Validate(this DesktopChannel body)
    {
        Require(body.Format == "nexus.desktop.channel" && body.Version == 1 && IsUuid(body.InstanceId) &&
            IsUuid(body.ClientId) && IsUuid(body.CorrelationId) && IsUuid(body.SessionId) &&
            body.Type is "show" or "hide" or "close.request" or "close.permit" or "close.rejected" or
                "file.select" or "folder.select" or "external.open" or "visibility" or "reply");
        Require(body.Url is null || Text(body.Url, 1, 2048) && body.Url.StartsWith("https://", StringComparison.Ordinal) &&
            Uri.TryCreate(body.Url, UriKind.Absolute, out _));
        Require((body.PermitId is null || IsUuid(body.PermitId)) &&
            (body.ExpiresAt is null || DateTimeOffset.TryParse(body.ExpiresAt, System.Globalization.CultureInfo.InvariantCulture, out _)));
        Require(body.Type switch
        {
            "close.permit" => body.IsApproved == true && body.PermitId is not null && body.ExpiresAt is not null && body.Code is null,
            "close.rejected" => body.IsApproved == false && body.PermitId is null && body.ExpiresAt is null &&
                body.Code is "completion_action_pending" or "close_in_progress" or "close_session_mismatch" or
                    "recovery_unverified" or "recovery_pending" or "desktop_close_pending",
            _ => body.Code is null
        });
        return body;
    }

    internal static void Validate(this ProjectCommandBody body, JsonElement raw)
    {
        Envelope(body.Format, body.Version, "project-command");
        Require(!raw.EnumerateObject().Any(member => member.Value.ValueKind == JsonValueKind.Null));
        var action = body.Action;
        Require(action is "context" or "discover" or "select" or "result" or "preview" or "page" or "release");
        var owner = action is not ("page" or "release");
        var revision = action is "discover" or "select" or "result" or "preview";
        var operation = action is "select" or "result";
        var binding = body.BindingId is not null;
        var script = body.ScriptId is not null;
        Require(owner ? binding != script && IsUuid(body.BindingId ?? body.ScriptId) : !binding && !script);
        Require(revision ? ExtensionId(body.ExtensionId) && (binding
            ? body.ExpectedBindingRevision is >= 1 and <= MaximumRevision && body.ExpectedScriptRevision is null
            : body.ExpectedScriptRevision is >= 1 and <= MaximumRevision && body.ExpectedBindingRevision is null)
            : body.ExtensionId is null && body.ExpectedBindingRevision is null && body.ExpectedScriptRevision is null);
        Require(operation ? IsUuid(body.OperationId) && body.ExpectedSelectionRevision is >= 0 and < MaximumRevision
            : body.OperationId is null && body.ExpectedSelectionRevision is null && body.ProviderId is null);
        Require(body.ProviderId is null || ExtensionId(body.ProviderId));
        Require(owner ? body.PreviewId is null : IsUuid(body.PreviewId));
        Require(action == "page" ? Text(body.Asset, 1, 128) && Regex.IsMatch(body.Asset!, @"\A[a-z][a-z0-9._-]*\z") : body.Asset is null);
        Require(action switch
        {
            "discover" or "select" or "result" => body.Selection.ValueKind == JsonValueKind.Object,
            "preview" => body.Selection.ValueKind is JsonValueKind.Object or JsonValueKind.Undefined,
            _ => body.Selection.ValueKind == JsonValueKind.Undefined
        });
        Require(body.Finish is null || action == "result" && !script);
        if (!raw.TryGetProperty("protectedInputs", out var inputs)) return;
        Require(operation && !script && inputs.ValueKind == JsonValueKind.Array && inputs.GetArrayLength() <= 32);
        foreach (var item in inputs.EnumerateArray()) ValidateProtectedInput(item);
    }

    private static void ValidateProtectedInput(JsonElement item)
    {
        Require(item.ValueKind == JsonValueKind.Object && item.EnumerateObject().All(member =>
            member.Name is "key" or "expectedRevision" or "intent" or "value"));
        Require(item.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String &&
            Text(key.GetString(), 1, 80) && Regex.IsMatch(key.GetString()!, @"\A[a-z0-9-]+\z"));
        Require(item.TryGetProperty("expectedRevision", out var revision) && revision.ValueKind == JsonValueKind.Number &&
            revision.TryGetInt64(out var expected) && expected is >= 0 and < MaximumRevision);
        Require(item.TryGetProperty("intent", out var intent) && intent.ValueKind == JsonValueKind.String &&
            intent.GetString() is "keep" or "set" or "clear");
        if (item.TryGetProperty("value", out var value))
            Require(value.ValueKind == JsonValueKind.String);
    }

    private static bool Port(long value, bool allowZero) => allowZero && value == 0 || value is >= 1024 and <= 65535;
    internal static bool ExtensionKey(string? value) =>
        value is { Length: > 0 and <= 80 } && Regex.IsMatch(value, @"\A[a-z][a-z0-9-]*\z");

    internal static bool ValidIds(IReadOnlyList<string> values, int minimum, int maximum) =>
        values.Count >= minimum && values.Count <= maximum && values.All(IsUuid) && values.Distinct().Count() == values.Count;

    private static bool OrderedKeys(IReadOnlyList<string> values, string expression) =>
        values.Count <= 64 && values.All(value => value is not null && Regex.IsMatch(value, expression)) &&
        values.Distinct().Count() == values.Count;
}
