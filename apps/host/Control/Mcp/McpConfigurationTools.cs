using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Configuration;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Control.Notifications;
using System.Runtime.Versioning;
using System.Text.Json;

namespace NexusPipeline.Host.Control.Mcp;

[SupportedOSPlatform("windows")]
internal sealed class McpProjectTools(ProjectUseCases projects)
{
    internal static readonly string[] Names = ["project_context", "project_discover", "project_select", "project_result", "project_preview", "project_page", "project_release"];

    internal IReadOnlyList<McpToolDescription> List(AuthenticatedControlRequest request) =>
        Array.AsReadOnly(Names.Where(name => request.Visible().Any(item => item.Id == Capability(name)) &&
            (name != "project_result" || request.Visible().Any(item => item.Id == ControlCapability.OperationsRead)))
            .Select(name => new McpToolDescription(name, name.Replace('_', ' '),
                name == "project_select" ? "Save an explicit compiler source choice with revision and operation identity." :
                "Read bounded compiler discovery or a subject-bound expiring project preview.",
                McpToolSchemas.Project(name["project_".Length..]), new(name != "project_select", false, true, false))).ToArray());

    internal async Task<object> CallAsync(AuthenticatedControlRequest request, JsonElement parameters)
    {
        if (!parameters.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String ||
            !parameters.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Object ||
            nameValue.GetString() is not { } name || !Names.Contains(name)) throw new McpProtocolException(-32602, "tool_arguments_invalid");
        request.Require(Capability(name));
        var command = ProjectUseCases.Command.Borrow(name["project_".Length..], arguments);
        var result = await projects.ExecuteAsync(request, command, CancellationToken.None, null, null, default, null, null);
        return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, NotificationUseCases.Json) } },
            structuredContent = result, isError = false };
    }

    private static ControlCapability Capability(string name) => name == "project_select" ? ControlCapability.ConfigurationEdit : ControlCapability.ConfigurationRead;
}

[SupportedOSPlatform("windows")]
internal sealed class McpConfigurationTools(ConfigurationValueUseCases values, ImportUseCases imports)
{
    internal IReadOnlyList<McpToolDescription> List(AuthenticatedControlRequest request)
    {
        var tools = new List<McpToolDescription>();
        if (request.Visible().Any(item => item.Id == ControlCapability.ConfigurationRead))
            tools.Add(new("configuration_resources", "Configuration resources",
                "Read declared saved Generic resource metadata.",
                JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false,
                    required = new[] { "bindingId" }, properties = new { bindingId = new { type = "string", format = "uuid" } } }),
                new(true, false, true, false)));
        if (request.Visible().Any(item => item.Id == ControlCapability.ConfigurationEdit))
            tools.Add(new("configuration_import", "Import configuration",
                "Read declared source files into revision-bound account snapshots without changing source files or starting an editor.",
                McpToolSchemas.ConfigurationImport(), new(false, false, true, false)));
        return tools.AsReadOnly();
    }
    internal async Task<object> CallAsync(AuthenticatedControlRequest request, JsonElement parameters, CancellationToken cancellation)
    {
        if (!parameters.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty("bindingId", out var binding))
            throw new McpProtocolException(-32602, "tool_arguments_invalid");
        object result;
        if (parameters.GetProperty("name").GetString() == "configuration_import")
            result = await imports.ExecuteAsync(request, arguments, cancellation);
        else
        {
            ControlRequestBody.RequireMembers(arguments, "bindingId");
            request.Require(ControlCapability.ConfigurationRead);
            result = values.Read(request, ControlRequestBody.Uuid(binding));
        }
        return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, NotificationUseCases.Json) } },
            structuredContent = result, isError = false };
    }
}
