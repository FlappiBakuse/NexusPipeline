using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace NexusPipeline.Core.Configuration;

public enum ConfigurationEditPhase { Prepared, Editing, Saved, Cancelled }
public sealed record DraftBindingIdentity(Guid UserId, Guid ScriptId, long ScriptRevision);
public sealed record ConfigurationEditRequest(long ExpectedBindingRevision, ImmutableArray<ConfigurationTarget> Targets)
{
    public ConfigurationEditorCommand? Editor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceRequestDigest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DraftBindingIdentity? DraftBinding { get; init; }
}
public sealed record ConfigurationEditResource(ConfigurationAddress Address, long ExpectedRevision, ConfigurationContractStamp Contract,
    Guid JournalId, string PlanPath, string PlanDigest);
public sealed record ConfigurationEditStatus(Guid SessionId, long Revision, ConfigurationEditPhase Phase, long ExpectedBindingRevision,
    ImmutableArray<ConfigurationEditResource> Resources, Guid? CompletionOperationId, bool IsNew)
{
    public bool IsDraft { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SimulationExtraTask { get; init; }
}
public sealed record ConfigurationEditCompletion(Guid SessionId, long ExpectedSessionRevision, ConfigurationRevisionBatch Batch);
public sealed record ConfigurationEditCancel(Guid SessionId, long ExpectedSessionRevision);

public static class ConfigurationEditPolicy
{
    public static ConfigurationEditRequest Freeze(ConfigurationEditRequest request)
    {
        if (request is null || request.ExpectedBindingRevision is < 1 or > 9007199254740991)
            throw new ConfigurationException("configuration_edit_request_invalid");
        if (request.SourceRequestDigest is not null && !FileTreePolicy.Digest(request.SourceRequestDigest))
            throw new ConfigurationException("configuration_source_request_invalid");
        var targets = ConfigurationTargetPolicy.Freeze(request.Targets);
        if (request.DraftBinding is { } draft && (request.ExpectedBindingRevision != 1 || request.Editor is null ||
            draft.UserId == Guid.Empty || draft.ScriptId == Guid.Empty || draft.ScriptRevision < 1 ||
            targets.Any(target => target.ExpectedRevision != 0)))
            throw new ConfigurationException("configuration_draft_binding_invalid");
        return new(request.ExpectedBindingRevision, targets)
            { Editor = request.Editor is null ? null : EditorCommandPolicy.Freeze(request.Editor, true),
                SourceRequestDigest = request.SourceRequestDigest, DraftBinding = request.DraftBinding };
    }

    public static ConfigurationEditCompletion Freeze(ConfigurationEditCompletion completion)
    {
        ValidateSession(completion?.SessionId ?? Guid.Empty, completion?.ExpectedSessionRevision ?? 0);
        return completion! with { Batch = RevisionBatchPolicy.Freeze(completion!.Batch) };
    }

    public static void ValidateSession(Guid sessionId, long revision)
    {
        if (sessionId == Guid.Empty || revision is < 1 or >= 9007199254740991)
            throw new ConfigurationException("configuration_edit_session_invalid");
    }

    public static void RequireCompletion(ConfigurationEditStatus session, ConfigurationEditCompletion completion)
    {
        completion = Freeze(completion);
        if (session.SessionId != completion.SessionId || session.Revision != completion.ExpectedSessionRevision || session.Phase != ConfigurationEditPhase.Editing)
            throw new ConfigurationException("configuration_edit_revision_conflict");
        var changes = completion.Batch.Changes;
        if (session.Resources.Length != changes.Length) throw new ConfigurationException("configuration_edit_resources_changed");
        for (var index = 0; index < changes.Length; index++)
        {
            var resource = session.Resources[index];
            var change = changes[index];
            if (change.Address != resource.Address || change.ExpectedRevision != resource.ExpectedRevision ||
                change.ExpectedBindingRevision != session.ExpectedBindingRevision || change.Contract != resource.Contract ||
                change.Kind != ConfigurationUpdateKind.Manual || change.SourceRequestDigest is not null)
                throw new ConfigurationException("configuration_edit_resources_changed");
        }
    }
}

public sealed record ConfigurationEditorCommand(string ExecutablePath, string ExecutableSha256,
    ImmutableArray<string> Arguments, string WorkingDirectory)
{
    public bool ExclusiveProgram { get; init; }
    public bool ExclusiveProgramInUserSession { get; init; }
}

public static class EditorCommandPolicy
{
    public static ConfigurationEditorCommand Freeze(ConfigurationEditorCommand command, bool requireImageDigest)
    {
        if (command is null || !PathValue(command.ExecutablePath) || !PathValue(command.WorkingDirectory) ||
            (requireImageDigest ? !FileTreePolicy.Digest(command.ExecutableSha256) : command.ExecutableSha256 != string.Empty) ||
            command.Arguments.IsDefault || command.Arguments.Length > 256 ||
            command.Arguments.Any(value => value is null || value.Length > 32767 || value.Any(char.IsControl)) ||
            command.Arguments.Sum(value => (long)value.Length + 3) > 30000 || command.ExclusiveProgramInUserSession && !command.ExclusiveProgram)
            throw new ConfigurationException("configuration_editor_command_invalid");
        return command with { Arguments = command.Arguments.ToImmutableArray() };
    }

    public static bool Equal(ConfigurationEditorCommand first, ConfigurationEditorCommand second) =>
        first.ExecutablePath == second.ExecutablePath && first.ExecutableSha256 == second.ExecutableSha256 &&
        first.ExclusiveProgram == second.ExclusiveProgram && first.ExclusiveProgramInUserSession == second.ExclusiveProgramInUserSession &&
        first.WorkingDirectory == second.WorkingDirectory && first.Arguments.SequenceEqual(second.Arguments);

    private static bool PathValue(string value) => !string.IsNullOrWhiteSpace(value) && value.Length is >= 4 and <= 32767 && !value.Any(char.IsControl);
}
