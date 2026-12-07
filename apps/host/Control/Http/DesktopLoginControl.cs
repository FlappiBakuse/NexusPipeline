using System.Text.Json;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Desktop;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Host.Control.Http;

internal sealed class DesktopLoginControl
{
    private readonly ControlAuthentication authority;
    private readonly DesktopControl desktop;
    private readonly BrowserLoginSessions sessions;

    internal DesktopLoginControl(ControlAuthentication authority, DesktopControl desktop,
    BrowserLoginSessions sessions, ContractReader contracts)
    {
        this.authority = authority;
        this.desktop = desktop;
        this.sessions = sessions;
    }
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    internal void Map(WebApplication app)
    {
        app.MapPost("/control/v1/desktop/login", async (HttpContext context) =>
        {
            _ = authority.Require(context, ControlCapability.Desktop);
            if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid");
            using var body = await ControlRequestBody.ReadAsync(context, 262144);
            var value = body.Root;
            var bodyHeaders = ControlRequestJson.Read(value, ControlRequestJson.Default.DesktopLoginBody);
            Validate(bodyHeaders, value);
            var kind = bodyHeaders.Type;
            var native = desktop.RequireNative(context, ControlRequestBody.Uuid(bodyHeaders.InstanceId),
                ControlRequestBody.Uuid(bodyHeaders.NativeClientId), ControlRequestBody.Uuid(bodyHeaders.SessionId));
            var correlation = ControlRequestBody.Uuid(bodyHeaders.CorrelationId);
            if (kind == "poll")
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, desktop.NativeLifetime);
                var pending = await sessions.WaitForOffersAsync(native, waiting.Token);
                desktop.RequireCurrent(native);
                var offers = pending.Select(offer => new { captureId = offer.CaptureId, nonce = offer.Nonce,
                    clientId = offer.ClientId, extensionId = offer.ExtensionId, activationId = offer.ActivationId, operationId = offer.OperationId,
                    policy = JsonSerializer.SerializeToElement(offer.Policy, Wire), isCanceled = offer.IsCanceled }).ToArray();
                return desktop.SignedFrontend(new { format = "nexus.desktop.login", version = 1, instanceId = native.InstanceId,
                    nativeClientId = native.ClientId, sessionId = native.SessionId, correlationId = correlation, type = "offers", offers });
            }
            var candidate = kind == "candidate";
            if (!candidate && kind != "complete") throw new ControlRequestException(400, "browser_login_request_invalid");
            var capture = ControlRequestBody.Uuid(bodyHeaders.CaptureId); var nonce = ControlRequestBody.Uuid(bodyHeaders.Nonce);
            var values = new Dictionary<string, SecretValue>(StringComparer.Ordinal);
            try
            {
                foreach (var member in value.GetProperty("values").EnumerateObject())
                {
                    ControlRequestJson.Require(member.Value.ValueKind == JsonValueKind.String);
                    var secret = member.Value.GetString();
                    ControlRequestJson.Require(ControlRequestJson.Text(secret, 1, 32768));
                    values.Add(member.Name, new(secret!));
                }
                if (candidate)
                {
                    var accepted = await sessions.ValidateAsync(native, capture, nonce, values);
                    return desktop.SignedFrontend(new { format = "nexus.desktop.login", version = 1, instanceId = native.InstanceId,
                        nativeClientId = native.ClientId, sessionId = native.SessionId, correlationId = correlation,
                        type = "candidateResult", captureId = capture, nonce, accepted });
                }
                sessions.Complete(native, capture, nonce, bodyHeaders.Status!, values);
                return desktop.SignedFrontend(new { format = "nexus.desktop.login", version = 1, instanceId = native.InstanceId,
                    nativeClientId = native.ClientId, sessionId = native.SessionId, correlationId = correlation, type = "completed", captureId = capture, nonce });
            }
            finally { foreach (var secret in values.Values) secret.Dispose(); }
        });
    }

    private static void Validate(DesktopLoginBody body, JsonElement raw)
    {
        ControlRequestJson.Require(body.Format == "nexus.desktop.login" && body.Version == 1 &&
            ControlRequestJson.IsUuid(body.InstanceId) && ControlRequestJson.IsUuid(body.NativeClientId) &&
            ControlRequestJson.IsUuid(body.SessionId) && ControlRequestJson.IsUuid(body.CorrelationId) &&
            !raw.EnumerateObject().Any(member => member.Value.ValueKind == JsonValueKind.Null));
        var capture = ControlRequestJson.IsUuid(body.CaptureId) && ControlRequestJson.IsUuid(body.Nonce);
        var noCapture = body.CaptureId is null && body.Nonce is null;
        var hasValues = raw.TryGetProperty("values", out var values);
        var hasOffers = body.Offers.ValueKind != JsonValueKind.Undefined;
        var hasAccepted = body.Accepted.HasValue;
        ControlRequestJson.Require(body.Type switch
        {
            "poll" => noCapture && !hasValues && !hasOffers && !hasAccepted && body.Status is null,
            "candidate" => capture && hasValues && !hasOffers && !hasAccepted && body.Status is null,
            "complete" => capture && hasValues && !hasOffers && !hasAccepted && body.Status is "completed" or "canceled" or "failed",
            "offers" => noCapture && !hasValues && body.Offers.ValueKind == JsonValueKind.Array && body.Offers.GetArrayLength() <= 1 &&
                !hasAccepted && body.Status is null,
            "completed" => capture && !hasValues && !hasOffers && !hasAccepted && body.Status is null,
            "candidateResult" => capture && !hasValues && !hasOffers && hasAccepted && body.Status is null,
            _ => false
        });
        if (hasValues)
            ControlRequestJson.Require(values.ValueKind == JsonValueKind.Object && values.EnumerateObject().Count() <= 28);
    }
}
