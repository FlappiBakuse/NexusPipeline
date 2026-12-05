using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using ExecutionTarget = NexusPipeline.Core.Execution.ExecutionTarget;
using System.Security.Cryptography;

namespace NexusPipeline.Platform.Execution;

internal sealed record StartRequestDocument(string Format, int Version, Guid OperationId, string SubjectId,
    Guid RunId, Guid JournalId, Guid? RetrySourceOperationId, JsonElement Request);

internal static class StartRequestCodec
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal static byte[] Encode(OperationIdentity identity, ExecutionSelectionRequest request, Guid runId,
        Guid journalId, Guid? retrySource)
    {
        if (identity != ExecutionStartIdentity.Create(identity.OperationId, identity.SubjectId, request) ||
            runId == Guid.Empty || journalId == Guid.Empty || retrySource == Guid.Empty || retrySource == identity.OperationId)
            throw Invalid();
        using var body = StrictJson.Parse(ExecutionStartIdentity.Encode(request));
        return BoundedJson.Serialize(new StartRequestDocument("nexus.execution.start-source", 1,
            identity.OperationId, identity.SubjectId, runId, journalId, retrySource, body.RootElement.Clone()), Options);
    }

    internal static (StartRequestDocument Document, ExecutionSelectionRequest Request, OperationIdentity Identity) Decode(ReadOnlyMemory<byte> bytes)
    {
        using var json = StrictJson.Parse(bytes);
        var value = json.RootElement.Deserialize<StartRequestDocument>(Options) ?? throw Invalid();
        if (value.Format != "nexus.execution.start-source" || value.Version != 1) throw Invalid();
        var request = ExecutionStartIdentity.Decode(Encoding.UTF8.GetBytes(value.Request.GetRawText()));
        var identity = ExecutionStartIdentity.Create(value.OperationId, value.SubjectId, request);
        using var expected = StrictJson.Parse(Encode(identity, request, value.RunId, value.JournalId, value.RetrySourceOperationId));
        if (!JsonElement.DeepEquals(json.RootElement, expected.RootElement)) throw Invalid();
        return (value, request, identity);
    }

    internal static IOException Invalid() => new("execution_start_source_unbound");
}

public static class ExecutionStartIdentity
{
    public static OperationIdentity Create(Guid operationId, string subject, ExecutionSelectionRequest request)
    {
        var bytes = Encode(request);
        return new(operationId, subject, Convert.ToHexStringLower(SHA256.HashData(bytes)), "execution.start");
    }

    internal static byte[] Encode(ExecutionSelectionRequest request)
    {
        request = ExecutionSelectionPolicy.FreezeRequest(request, null);
        var (targetKind, ids) = request.Target switch
        {
            BindingTarget target => ("binding", new[] { target.BindingId.ToString("D") }),
            ProjectInitializationTarget target => ("projectInitialization", new[] { target.BindingId.ToString("D") }),
            ScriptTarget target => ("script", new[] { target.ScriptId.ToString("D") }),
            ScriptUserTarget target => ("scriptUser", new[] { target.ScriptId.ToString("D"), target.UserId.ToString("D") }),
            QueueTarget target => ("queue", new[] { target.QueueId.ToString("D") }),
            _ => throw new ExecutionSelectionException("execution_selection_request_invalid")
        };
        return BoundedJson.Serialize(new { operationKind = "execution.start", targetKind, ids,
            expectedCatalogRevision = request.ExpectedCatalogRevision, expectedSettingsRevision = request.ExpectedSettingsRevision }, null);
    }

    internal static ExecutionSelectionRequest Decode(ReadOnlyMemory<byte> bytes)
    {
        using var json = StrictJson.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object ||
            root.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal).SequenceEqual(
                new[] { "expectedCatalogRevision", "expectedSettingsRevision", "ids", "operationKind", "targetKind" }.Order(StringComparer.Ordinal)) != true ||
            root.GetProperty("operationKind").GetString() != "execution.start") throw Invalid();
        var ids = root.GetProperty("ids").EnumerateArray().Select(item =>
        {
            var text = item.GetString();
            if (!Guid.TryParseExact(text, "D", out var value) || value == Guid.Empty || value.ToString("D") != text) throw Invalid();
            return value;
        }).ToArray();
        ExecutionTarget target = root.GetProperty("targetKind").GetString() switch
        {
            "binding" when ids.Length == 1 => new BindingTarget(ids[0]),
            "projectInitialization" when ids.Length == 1 => new ProjectInitializationTarget(ids[0]),
            "script" when ids.Length == 1 => new ScriptTarget(ids[0]),
            "scriptUser" when ids.Length == 2 => new ScriptUserTarget(ids[0], ids[1]),
            "queue" when ids.Length == 1 => new QueueTarget(ids[0]),
            _ => throw Invalid()
        };
        var request = ExecutionSelectionPolicy.FreezeRequest(new(target,
            root.GetProperty("expectedCatalogRevision").GetInt64(), root.GetProperty("expectedSettingsRevision").GetInt64()), null);
        using var expected = StrictJson.Parse(Encode(request));
        if (!System.Text.Json.JsonElement.DeepEquals(root, expected.RootElement)) throw Invalid();
        return request;
    }

    private static IOException Invalid() => new("execution_start_source_unbound");
}
