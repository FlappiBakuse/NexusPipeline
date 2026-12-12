using NexusPipeline.Core.Control;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Host.Control.Settings;
using System.Collections.Immutable;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Settings;
using System.Runtime.Versioning;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Host.Control.Http
{
    [SupportedOSPlatform("windows")]
    internal sealed class HostSettingsControl
    {
        private readonly ControlAuthentication authority;
        private readonly SettingsUseCases settings;

        internal HostSettingsControl(ControlAuthentication authority, SettingsUseCases settings, ContractReader contracts)
        {
            this.authority = authority;
            this.settings = settings;
        }
        internal void Map(WebApplication app)
        {
            app.MapGet("/control/v1/settings", (HttpContext context) =>
            {
                var request = authority.Require(context, ControlCapability.SettingsRead);
                var query = new ControlQueryValues(context.Request.Query, ["refreshStartup"]);
                query.Validate(256);
                var refresh = query.Text("refreshStartup");
                if (refresh is not (null or "true")) throw new ControlRequestException(400, "request_query_invalid");
                return Results.Json(settings.Read(request, refresh == "true"), NotificationUseCases.Json);
            });
            app.MapPost("/control/v1/settings", async (HttpContext context) =>
            {
                var request = authority.Require(context, ControlCapability.SettingsWrite); NoQuery(context);
                var body = (await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ControlHostSettings)).Validate();
                var saved = await settings.SaveAsync(request, body, context.RequestAborted);
                app.Logger.LogInformation("Host settings saved");
                return Results.Json(saved, NotificationUseCases.Json);
            });
        }
        private static void NoQuery(HttpContext context)
        { if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid"); }
    }

    [SupportedOSPlatform("windows")]
    internal sealed class InterfaceControl
    {
        private readonly ControlAuthentication authority;
        private readonly InterfacePreferences preferences;

        internal InterfaceControl(ControlAuthentication authority, InterfacePreferences preferences, ContractReader contracts)
        {
            this.authority = authority;
            this.preferences = preferences;
        }
        internal void Map(WebApplication app)
        {
            app.MapGet("/control/v1/settings/interface", (HttpContext context) =>
            {
                authority.Require(context, ControlCapability.SettingsRead); NoQuery(context);
                return Results.Json(preferences.Read(), NotificationUseCases.Json);
            });
            app.MapPost("/control/v1/settings/interface/change", async (HttpContext context) =>
            {
                var request = authority.Require(context, ControlCapability.SettingsWrite); NoQuery(context);
                var body = (await ControlRequestBody.ReadAsync(context, 16384, ControlRequestJson.Default.ControlInterfaceChange)).Validate();
                var values = body.Values;
                var operation = ControlRequestBody.Uuid(body.OperationId);
                try
                {
                    var saved = preferences.Save(operation, request.SubjectId, body.ExpectedRevision,
                        new(values.Theme, values.DashboardCards.ToArray(), values.PinnedSettings.ToArray(),
                            values.CollapsedSettings.ToArray(), values.Locale, values.DashboardAvailableCards?.ToArray(), values.DashboardSizes));
                    return Results.Json(saved, NotificationUseCases.Json);
                }
                catch (InterfaceConflictException) { return ControlErrors.Result(409, "interface_revision_conflict", operation); }
            });
        }
        private static void NoQuery(HttpContext context)
        { if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid"); }
    }

    [SupportedOSPlatform("windows")]
    internal sealed class ServiceSettingsControl
    {
        private readonly ControlAuthentication authority;
        private readonly HostSettingsService service;

        internal ServiceSettingsControl(ControlAuthentication authority, HostSettingsService service, ContractReader contracts)
        {
            this.authority = authority;
            this.service = service;
        }
        internal void Map(WebApplication app)
        {
            app.MapGet("/control/v1/settings/service", (HttpContext context) =>
            {
                _ = authority.Require(context, ControlCapability.SettingsRead); NoQuery(context);
                var saved = service.Read().Saved;
                return Results.Json(new { saved.Revision, service = saved.Values.Service });
            });
            app.MapPost("/control/v1/settings/service", async (HttpContext context) =>
            {
                var request = authority.Require(context, ControlCapability.SettingsWrite); NoQuery(context);
                var body = (await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ControlServiceSettings)).Validate();
                var operation = ControlRequestBody.Uuid(body.OperationId);
                var revision = body.ExpectedRevision;
                var item = body.Service;
                var candidate = new ServicePreferences((int)item.WebPort, item.AllowRemoteAccess, item.McpEnabled,
                    item.McpWriteEnabled, (int)item.McpPort);
                request.Require(ControlCapability.SettingsWrite);
                var saved = service.SaveService(operation, request.SubjectId, revision, candidate, DateTimeOffset.UtcNow);
                return Results.Json(new { saved.OperationId, saved.IsNew, saved = new
                    { saved.Saved.Revision, service = saved.Saved.Values.Service } });
            });
        }

        private static void NoQuery(HttpContext context)
        {
            if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid");
        }
    }
}

namespace NexusPipeline.Host.Control.Settings
{
    [SupportedOSPlatform("windows")]
    internal sealed class SettingsUseCases(HostSettingsService settings)
    {
        internal SettingsRuntimeSnapshot Read(AuthenticatedControlRequest request, bool refreshStartup)
        {
            request.Require(ControlCapability.SettingsRead);
            return refreshStartup ? settings.RefreshStartupRegistration() : settings.Read();
        }
        internal Task<SettingsSaveResult> SaveAsync(AuthenticatedControlRequest request, ControlHostSettings body, CancellationToken cancellation)
        {
            request.Require(ControlCapability.SettingsWrite);
            var operationId = ControlRequestBody.Uuid(body.OperationId);
            var value = body.Values;
            var service = value.Service;
            var values = new HostSettings(value.AutoStart,
                new(Enum.Parse<DesktopMode>(value.Desktop.Mode, true), value.Desktop.MinimizeToTray, value.Desktop.OpenOnStartup),
                new((int)service.WebPort, service.AllowRemoteAccess, service.McpEnabled, service.McpWriteEnabled, (int)service.McpPort),
                (int)value.HistoryRetentionDays, Enum.Parse<HostLogLevel>(value.LogLevel, true), Enum.Parse<HostLocale>(value.Locale, true),
                new(Enum.Parse<ProxyMode>(value.Proxy.Mode, true), value.Proxy.Url, value.Proxy.UserName),
                new(value.Updates.CheckEnabled, value.Updates.AutoApplyEnabled, value.Updates.PluginAutoUpdateEnabled,
                    Enum.Parse<UpdateChannel>(value.Updates.Channel, true), value.Updates.SourceUrl,
                    Enum.Parse<PluginSourceChannel>(value.Updates.PluginSource, true)),
                value.Extensions.Select(item => new ExtensionPreference(item.ExtensionId, item.Enabled)).ToImmutableArray())
            {
                AutomaticRetry = new(value.AutomaticRetry.Enabled, (int)value.AutomaticRetry.BackoffSeconds)
            };
            HostSettingsPolicy.Validate(values);
            var change = new HostSettingsChange(body.ExpectedRevision, values);
            request.Require(ControlCapability.SettingsWrite);
            return settings.SaveAsync(HostSettingsStore.Identity(operationId, request.SubjectId, change), change, DateTimeOffset.UtcNow,
                () => request.Require(ControlCapability.SettingsWrite), cancellation);
        }
    }
}
