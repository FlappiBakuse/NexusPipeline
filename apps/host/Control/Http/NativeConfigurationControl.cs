using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Extensions;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class NativeConfigurationControl
{
    private readonly ControlAuthentication authority;
    private readonly ScriptSourceService sources;
    private readonly NativeConfigEditorSession edits;

    internal NativeConfigurationControl(ControlAuthentication authority, ScriptSourceService sources, NativeConfigEditorSession edits)
    {
        this.authority = authority;
        this.sources = sources;
        this.edits = edits;
    }
    private readonly MemoryCache _receipts = new(new MemoryCacheOptions { SizeLimit = 256 });

    internal void Map(WebApplication app)
    {
        app.MapPost("/control/v1/configuration/editor/results/{operationId}", ReadBindingResult);
        app.MapGet("/control/v1/configuration/editor/{sessionId}", (HttpContext context, string sessionId) =>
        {
            var request = authority.Require(context, ControlCapability.NativeConfigurationOpen); Query(context);
            var value = edits.Read(ControlQueryValues.Id(sessionId), request.SubjectId);
            return value is null ? Results.NotFound() : Results.Json(Public(value), NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/configuration/editor/begin", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.NativeConfigurationOpen); Query(context);
            var body = (await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ControlNativeEditor)).Validate();
            var selection = new GenericEditorSelection(ControlRequestBody.Uuid(body.SessionId), ControlRequestBody.Uuid(body.BindingId),
                body.ExpectedBindingRevision, body.ExpectedScriptRevision, ControlRequestBody.Uuid(body.EditorRootId),
                body.ExpectedEditorRootRevision, body.EditorRelativePath, body.Arguments.ToImmutableArray(),
                body.Resources.Select(item => new GenericEditorResource(item.ResourceId, item.ExpectedRevision)).ToImmutableArray());
            request.Require(ControlCapability.NativeConfigurationOpen);
            return Results.Json(Public(await edits.BeginAsync(request.SubjectId, selection, DateTimeOffset.UtcNow)), NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/configuration/editor/open-binding", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.NativeConfigurationOpen); Query(context);
            using var body = await ControlRequestBody.ReadAsync(context, 4096);
            var root = body.Root;
            var selection = ReadOpenSelection(root);
            var opened = await edits.OpenBindingAsync(sources, request.SubjectId, selection,
                () => request.Require(ControlCapability.NativeConfigurationOpen), context.RequestAborted);
            return Record(request, "open", selection.SessionId, null, root, OpenResult(opened));
        });
        app.MapPost("/control/v1/configuration/editor/{sessionId}/save-binding", async (HttpContext context, string sessionId) =>
        {
            var request = authority.Require(context, ControlCapability.NativeConfigurationOpen); Query(context);
            using var body = await ControlRequestBody.ReadAsync(context, 4096);
            ControlRequestBody.RequireMembers(body.Root, "operationId", "expectedSessionRevision", "candidateId", "simulationExtraTask");
            var id = ControlQueryValues.Id(sessionId);
            var operation = Identity(body.Root, "operationId");
            var result = await edits.SaveBindingAsync(operation, request.SubjectId, id,
                Revision(body.Root, "expectedSessionRevision"), Candidate(body.Root), DateTimeOffset.UtcNow, SimulationExtraTask(body.Root));
            return Record(request, "save", operation, id, body.Root,
                SaveResult(edits.Read(id, request.SubjectId)!, result.Inspection, result.CanResume, result.DraftCandidate));
        });
        app.MapPost("/control/v1/configuration/editor/drafts/{draftId}/discard", (HttpContext context, string draftId) =>
        {
            var request = authority.Require(context, ControlCapability.ConfigurationEdit); Query(context);
            edits.Drafts.Discard(ControlQueryValues.Id(draftId), request.SubjectId);
            return Results.Json(new { discarded = true }, NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/configuration/editor/{sessionId}/resume-binding", async (HttpContext context, string sessionId) =>
        {
            var request = authority.Require(context, ControlCapability.NativeConfigurationOpen); Query(context);
            using var body = await ControlRequestBody.ReadAsync(context, 4096);
            ControlRequestBody.RequireMembers(body.Root, "expectedSessionRevision", "nextSessionId");
            var id = ControlQueryValues.Id(sessionId);
            var next = Identity(body.Root, "nextSessionId");
            var status = await edits.ResumeBindingAsync(request.SubjectId, id, Revision(body.Root, "expectedSessionRevision"), next);
            return Record(request, "resume", next, id, body.Root, Public(status));
        });
        app.MapPost("/control/v1/configuration/editor/{sessionId}/{action}", async (HttpContext context, string sessionId, string action) =>
        {
            if (action is not ("save" or "cancel")) throw new ControlRequestException(404, "control_not_found");
            var request = authority.Require(context, ControlCapability.NativeConfigurationOpen); Query(context);
            using var body = await ControlRequestBody.ReadAsync(context, 4096);
            var finish = ControlRequestJson.Read(body.Root, ControlRequestJson.Default.NativeEditorFinishBody).Validate();
            var operation = ControlRequestBody.Uuid(finish.OperationId);
            var revision = finish.ExpectedSessionRevision;
            var id = ControlQueryValues.Id(sessionId);
            request.Require(ControlCapability.NativeConfigurationOpen);
            if (action == "cancel")
                return Record(request, "cancel", operation, id, body.Root,
                    Public(await edits.CancelAsync(operation, request.SubjectId, id, revision, DateTimeOffset.UtcNow)));
            var saved = await edits.SaveAsync(operation, request.SubjectId, id, revision, DateTimeOffset.UtcNow);
            return Results.Json(new { saved.OperationId, saved.IsNew, session = Public(edits.Read(id, request.SubjectId)!) }, NotificationUseCases.Json);
        });
    }

    private async Task<IResult> ReadBindingResult(HttpContext context, string operationId)
    {
        var request = authority.Require(context, ControlCapability.OperationsRead);
        request.Require(ControlCapability.NativeConfigurationOpen);
        Query(context);
        using var body = await ControlRequestBody.ReadAsync(context, 8192);
        ControlRequestBody.RequireMembers(body.Root, "action", "sessionId", "request");
        var id = ControlQueryValues.Id(operationId);
        if (!body.Root.TryGetProperty("action", out var actionMember) || actionMember.ValueKind != JsonValueKind.String ||
            !body.Root.TryGetProperty("request", out var original) || original.ValueKind != JsonValueKind.Object)
            throw new ControlRequestException(400, "request_shape_invalid");
        var action = actionMember.GetString();
        object? result;
        if (action == "open")
        {
            var selection = ReadOpenSelection(original);
            if (selection.SessionId != id || body.Root.TryGetProperty("sessionId", out _)) throw new OperationConflictException();
            result = ReadReceipt(request, action, id, null, original) ??
                (edits.ReadBindingOpen(request.SubjectId, selection) is { } opened ? OpenResult(opened) : null);
        }
        else if (action is "save" or "resume" or "cancel")
        {
            var session = Identity(body.Root, "sessionId");
            var revision = Revision(original, "expectedSessionRevision");
            if (action == "save") ControlRequestBody.RequireMembers(original, "operationId", "expectedSessionRevision", "candidateId", "simulationExtraTask");
            if (action == "resume") ControlRequestBody.RequireMembers(original, "nextSessionId", "expectedSessionRevision");
            if (action == "cancel") ControlRequestJson.Read(original, ControlRequestJson.Default.NativeEditorFinishBody).Validate();
            if (Identity(original, action == "resume" ? "nextSessionId" : "operationId") != id || id == session)
                throw new OperationConflictException();
            result = ReadReceipt(request, action, id, session, original) ?? ReadFinish(request.SubjectId, action, id, session, revision,
                action == "save" ? Candidate(original) : null, action == "save" ? SimulationExtraTask(original) : null);
        }
        else throw new ControlRequestException(400, "request_action_invalid");
        request.Require(ControlCapability.OperationsRead);
        request.Require(ControlCapability.NativeConfigurationOpen);
        return result is null ? Results.NotFound() : Results.Json(new { operationId = id, action, result }, NotificationUseCases.Json);
    }

    private object? ReadFinish(string subject, string action, Guid operation, Guid session, long revision, string? candidate, bool? extraTask)
    {
        if (action == "save")
            return edits.ReadBindingSave(operation, subject, session, revision, candidate, out var draftCandidate, extraTask) is { } saved
                ? SaveResult(saved, null, false, draftCandidate) : null;
        var status = action == "resume" ? edits.ReadBindingResume(operation, subject, session, revision) :
            edits.ReadBindingCancel(operation, subject, session, revision);
        return status is null ? null : Public(status);
    }

    private IResult Record(AuthenticatedControlRequest request, string action, Guid id, Guid? session, JsonElement body, object result)
    {
        _receipts.Set((request.SubjectId, id), new Receipt(action, session, Digest(body), result),
            new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30) });
        return Results.Json(result, NotificationUseCases.Json);
    }

    private object? ReadReceipt(AuthenticatedControlRequest request, string action, Guid id, Guid? session, JsonElement body)
    {
        if (!_receipts.TryGetValue((request.SubjectId, id), out Receipt? receipt) || receipt is null) return null;
        if (receipt.Action != action || receipt.Session != session || receipt.Digest != Digest(body)) throw new OperationConflictException();
        return receipt.Result;
    }

    private static string Digest(JsonElement value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value.GetRawText())));
    private sealed record Receipt(string Action, Guid? Session, string Digest, object Result);

    private static object OpenResult(BindingEditorOpen result) => new {
        session = result.Session is { } status ? Public(status) : null, result.Options, result.Issue, result.CanResume
    };

    private static object SaveResult(ConfigurationEditStatus status, BindingEditorInspection? inspection, bool canResume, Guid? draftCandidate) =>
        new { session = Public(status), inspection, canResume, draftCandidate };

    private static BindingEditorSelection ReadOpenSelection(JsonElement root)
    {
        ControlRequestBody.RequireMembers(root, "sessionId", "bindingId", "expectedBindingRevision", "expectedScriptRevision", "candidateId", "draft", "draftCandidateId");
        var scriptRevision = Revision(root, "expectedScriptRevision");
        var draft = ReadDraft(root, scriptRevision);
        return new(Identity(root, "sessionId"), Identity(root, "bindingId"),
            draft is null ? Revision(root, "expectedBindingRevision") : DraftRevision(root), scriptRevision, Candidate(root))
        {
            Draft = draft,
            DraftCandidateId = root.TryGetProperty("draftCandidateId", out var prior) ? ControlRequestBody.Uuid(prior) : null
        };
    }
    private static object Public(ConfigurationEditStatus value) => new
    {
        value.SessionId, value.Revision, value.Phase, value.ExpectedBindingRevision, value.CompletionOperationId, value.IsNew, value.SimulationExtraTask,
        resources = value.Resources.Select(item => new { item.Address, item.ExpectedRevision }).ToArray()
    };
    private static Guid Identity(JsonElement value, string name) =>
        value.TryGetProperty(name, out var member) ? ControlRequestBody.Uuid(member) :
            throw new ControlRequestException(400, "request_identity_invalid");
    private static long Revision(JsonElement value, string name) => value.TryGetProperty(name, out var member) &&
        member.ValueKind == JsonValueKind.Number && member.TryGetInt64(out var revision) && revision is >= 1 and <= 9007199254740991
        ? revision : throw new ControlRequestException(400, "request_revision_invalid");
    private static long DraftRevision(JsonElement value) =>
        value.TryGetProperty("expectedBindingRevision", out var revision) && revision.ValueKind == JsonValueKind.Number &&
        revision.TryGetInt64(out var number) && number == 0 ? number : throw new ControlRequestException(400, "request_revision_invalid");
    private static DraftBindingIdentity? ReadDraft(JsonElement root, long scriptRevision)
    {
        if (!root.TryGetProperty("draft", out var draft)) return null;
        ControlRequestBody.RequireMembers(draft, "userId", "scriptId");
        return new(Identity(draft, "userId"), Identity(draft, "scriptId"), scriptRevision);
    }
    private static string? Candidate(JsonElement value)
    {
        if (!value.TryGetProperty("candidateId", out var member)) return null;
        return member.ValueKind == JsonValueKind.String && member.GetString() is { Length: >= 1 and <= 1024 } id &&
            !id.Any(char.IsControl) ? id : throw new ControlRequestException(400, "request_shape_invalid");
    }
    private static bool? SimulationExtraTask(JsonElement value) => !value.TryGetProperty("simulationExtraTask", out var member) ? null :
        member.ValueKind is JsonValueKind.True or JsonValueKind.False ? member.GetBoolean() :
        throw new ControlRequestException(400, "request_shape_invalid");
    private static void Query(HttpContext context)
    { if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid"); }
}
