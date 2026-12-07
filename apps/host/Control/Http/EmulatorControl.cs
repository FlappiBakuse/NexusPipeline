using System.Runtime.Versioning;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Emulation;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class EmulatorControl
{
    private readonly ControlAuthentication authority;
    private readonly EmulatorTargetService emulators;

    internal EmulatorControl(ControlAuthentication authority, EmulatorTargetService emulators, ContractReader contracts)
    {
        this.authority = authority;
        this.emulators = emulators;
    }
    internal void Map(WebApplication app)
    {
        app.MapPost("/control/v1/automation/emulators/discover", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationRead);
            var query = new ControlQueryValues(context.Request.Query); query.Validate(256);
            var value = (await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ControlEmulatorDiscover)).Validate();
            var result = await emulators.DiscoverAsync(value.ExpectedCatalogRevision,
            value.RootIds?.Select(Guid.Parse).ToArray() ?? [], () => request.Require(ControlCapability.AutomationRead), context.RequestAborted);
            request.Require(ControlCapability.AutomationRead);
            return Results.Json(result, NotificationUseCases.Json);
        });
    }
}
