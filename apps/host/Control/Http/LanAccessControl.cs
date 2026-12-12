using System.Runtime.Versioning;
using NexusPipeline.Core.Control;
using NexusPipeline.Platform.Networking;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class LanAccessControl(ControlAuthentication authority, LanFirewall firewall)
{
    internal void Map(WebApplication app)
    {
        app.MapGet("/control/v1/local/lan-access", (Delegate)((HttpContext context) => Check(context, false)));
        app.MapPost("/control/v1/local/lan-access/repair", (Delegate)((HttpContext context) => Check(context, true)));
    }

    private async Task<IResult> Check(HttpContext context, bool repair)
    {
        var request = authority.Require(context, repair ? ControlCapability.SettingsWrite : ControlCapability.SettingsRead);
        if (request.Origin != ControlOrigin.Local || !RequestAuthority.IsAllowed(context) ||
            context.Request.QueryString.HasValue || context.Request.ContentLength is > 0 ||
            context.Request.Headers.ContainsKey("Transfer-Encoding")) return Results.StatusCode(403);
        if (repair && (context.Request.Headers.Origin.Count != 1 ||
            context.Request.Headers["Sec-Fetch-Site"] is not { Count: 1 } site || site[0] != "same-origin"))
            return Results.StatusCode(403);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(await firewall.CheckAsync(repair, context.RequestAborted));
    }
}
