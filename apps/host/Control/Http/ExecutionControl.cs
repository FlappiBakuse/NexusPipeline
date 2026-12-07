using System.Runtime.Versioning;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Execution;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class ExecutionControl
{
    private readonly ControlAuthentication authority;
    private readonly ExecutionUseCases useCases;

    internal ExecutionControl(ControlAuthentication authority, ExecutionUseCases useCases, ContractReader contracts)
    {
        this.authority = authority;
        this.useCases = useCases;
    }
    internal void Map(WebApplication app)
    {
        app.MapPost("/control/v1/execution/preview", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.ExecutionPreview);
            if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid");
            var body = await ControlRequestBody.ReadAsync(context, 4096, ControlRequestJson.Default.ExecutionSelectionBody);
            return Results.Json(useCases.Preview(request, body.Validate()),
                NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/execution/start/{operationId}", async (HttpContext context, string operationId) =>
        {
            var request = authority.Require(context, ControlCapability.ExecutionStart);
            var body = await ControlRequestBody.ReadAsync(context, 4096, ControlRequestJson.Default.ExecutionSelectionBody);
            var result = useCases.Start(request, ControlQueryValues.Id(operationId), body.Validate());
            return Results.Json(result, NotificationUseCases.Json, statusCode: 202);
        });
        app.MapPost("/control/v1/execution/{startOperationId}/cancel/{operationId}",
            async (HttpContext context, string startOperationId, string operationId) =>
        {
            var request = authority.Require(context, ControlCapability.ExecutionCancel);
            var body = (await ControlRequestBody.ReadAsync(context, 1024, ControlRequestJson.Default.ControlExecutionCancellation)).Validate();
            var result = useCases.Cancel(request, ControlQueryValues.Id(operationId), ControlQueryValues.Id(startOperationId),
                ControlRequestBody.Uuid(body.RunId), ControlRequestBody.Uuid(body.AttemptId));
            return Results.Json(result, NotificationUseCases.Json, statusCode: 202);
        });
    }
}
