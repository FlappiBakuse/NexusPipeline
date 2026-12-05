using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class RuntimeStorageControl(ControlAuthentication authority, RuntimeConfigStore config, NexusStateDatabase state,
    RuntimeInstance instance)
{
    private const string Route = "/control/v1/runtime/storage";

    internal void Map(WebApplication app)
    {
        app.MapGet(Route, (HttpContext context) =>
        {
            RequireLocal(context, ControlCapability.SettingsRead);
            return Results.Json(config.Read(true));
        });
        app.MapPost(Route + "/config", async (HttpContext context) =>
        {
            RequireLocal(context, ControlCapability.ConfigurationRepair);
            using var body = await ControlRequestBody.ReadAsync(context, 2097152);
            ControlRequestBody.RequireMembers(body.Root, "expectedRevision", "changes", "overwrite");
            if (!body.Root.TryGetProperty("expectedRevision", out var expected) || expected.ValueKind != JsonValueKind.String ||
                !body.Root.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Object ||
                body.Root.TryGetProperty("overwrite", out var overwrite) && overwrite.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ControlRequestException(400, "request_shape_invalid");
            try
            {
                return Results.Json(config.Save(expected.GetString()!,
                    changes.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal),
                    overwrite.ValueKind == JsonValueKind.True));
            }
            catch (RuntimeConfigConflictException error) { return ControlErrors.Result(409, error.Message, default); }
            catch (RuntimeConfigValidationException error) { return Results.Json(new { error.Diagnostics }, statusCode: 400); }
        });
        app.MapPost(Route + "/confirm-recovery", async (HttpContext context) =>
        {
            RequireLocal(context, ControlCapability.ConfigurationRepair);
            using var body = await ControlRequestBody.ReadAsync(context, 2097152);
            ControlRequestBody.RequireMembers(body.Root, "confirm");
            if (!body.Root.TryGetProperty("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True)
                throw new ControlRequestException(400, "storage_recovery_confirmation_required");
            _ = state.ConfirmRecovery();
            return Results.Json(new StorageAdmission(config, state).Read(localActions: true));
        });
        app.MapPost(Route + "/open", (Delegate)OpenAsync);
    }

    private async Task<IResult> OpenAsync(HttpContext context)
    {
        RequireLocal(context, ControlCapability.ConfigurationRepair);
        using var body = await ControlRequestBody.ReadAsync(context, 4096);
        ControlRequestBody.RequireMembers(body.Root, "kind", "id");
        var kind = Text(body.Root, "kind");
        var id = Text(body.Root, "id");
        var layout = new RuntimeLayout(instance);
        try
        {
            var (path, select) = kind switch
            {
                "data" when id is null => (layout.Data, false),
                "config" when id is null => (layout.Config, false),
                "logs" when id is null => (layout.HostLogs, false),
                "screenshots" when id is null => (layout.Screenshots, false),
                "config-file" when id is not null => (ConfigurationFile(layout, id), true),
                "judgement" when id is not null => (Judgement(layout, ControlQueryValues.Id(id)), true),
                "run-logs" when id is not null => (RunDirectory(layout, ControlQueryValues.Id(id), false), false),
                "run-screenshots" when id is not null => (RunDirectory(layout, ControlQueryValues.Id(id), true), false),
                _ => throw new ControlRequestException(400, "local_resource_invalid")
            };
            LocalExplorer.Open(layout.Data, path, select);
            return Results.Json(new { opened = true });
        }
        catch (FileNotFoundException) { return ControlErrors.Result(404, "local_resource_missing", default); }
        catch (IOException) { return ControlErrors.Result(409, "local_resource_unavailable", default); }
        catch (System.ComponentModel.Win32Exception) { return ControlErrors.Result(409, "local_explorer_unavailable", default); }
    }

    private string ConfigurationFile(RuntimeLayout layout, string id)
    {
        if (RuntimeConfigStore.Names.Contains(id, StringComparer.Ordinal) || id == RuntimeConfigStore.PendingFile)
            return Path.Combine(layout.Config, id);
        if (RuntimeConfigStore.IsJudgementTarget(id) && config.Read(true).Diagnostics.Any(issue => issue.FileName == id))
            return Path.Combine(layout.Judgements, id["judgements/".Length..]);
        throw new ControlRequestException(400, "local_resource_invalid");
    }

    private string Judgement(RuntimeLayout layout, Guid id)
    {
        var filename = config.Read(true).Automation?.Scripts.FirstOrDefault(script => script.Id == id)?.Judgement.JudgementScriptPath;
        if (filename is null || !RuntimeConfigStore.IsJudgementTarget("judgements/" + filename))
            throw new FileNotFoundException("local_resource_missing");
        return Path.Combine(layout.Judgements, filename);
    }

    private string RunDirectory(RuntimeLayout layout, Guid id, bool screenshots)
    {
        using var connection = DatabaseConnections.Open(state.DatabasePath, readOnly: true, allowPooling: true);
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT relative_path FROM history_runs WHERE run_id=$0;", id.ToString("D"));
        if (command.ExecuteScalar() is not string path || path.Split('/') is not ["data", "logs", "runs", var day, var run, "run.json"] ||
            !RuntimeFileNames.IsLeaf(day) || !RuntimeFileNames.IsLeaf(run)) throw new FileNotFoundException("local_resource_missing");
        return Path.Combine(screenshots ? layout.Screenshots : layout.RunLogs, day, run);
    }

    private static string? Text(JsonElement root, string name) => !root.TryGetProperty(name, out var value) ? null :
        value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ControlRequestException(400, "local_resource_invalid");

    private void RequireLocal(HttpContext context, ControlCapability capability)
    {
        if (authority.Require(context, capability).Origin != ControlOrigin.Local || !RequestAuthority.IsAllowed(context))
            throw new UnauthorizedAccessException();
        if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid");
    }
}
