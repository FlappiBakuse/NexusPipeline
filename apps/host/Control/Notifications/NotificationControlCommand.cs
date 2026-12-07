using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Serialization.Protocol;
using static NexusPipeline.Platform.Serialization.ControlRequestJson;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Notifications;

namespace NexusPipeline.Host.Control.Notifications;

internal sealed class NotificationControlCommand : IDisposable
{
    internal string Action { get; private init; } = "";
    internal Guid OperationId { get; private init; }
    internal long CatalogRevision { get; private init; }
    internal Guid TaskId { get; private init; }
    internal long TaskRevision { get; private init; }
    internal NotificationTaskInput? Input { get; private init; }
    internal Guid[] Order { get; private init; } = [];
    internal int Maximum { get; private init; }
    internal List<NotificationSecretEdit> Secrets { get; } = [];

    internal static NotificationControlCommand Read(JsonElement root)
    {
        try { return ReadCore(root); }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException or ArgumentException)
        { throw Invalid(); }
    }

    private static NotificationControlCommand ReadCore(JsonElement root)
    {
        var body = ControlRequestJson.Read(root, Default.NotificationCommandBody);
        Envelope(body.Format, body.Version, "notification-command");
        Require(!root.EnumerateObject().Any(member => member.Value.ValueKind == JsonValueKind.Null) &&
            IsUuid(body.OperationId) && ControlRequestJson.Revision(body.ExpectedCatalogRevision));
        var hasSecrets = root.TryGetProperty("secrets", out var secrets);
        var task = body.TaskId is not null && IsUuid(body.TaskId) && body.ExpectedTaskRevision is >= 0 and <= MaximumRevision;
        var noTask = body.TaskId is null && body.ExpectedTaskRevision is null;
        Require(body.Action switch
        {
            "save" => task && body.Input is not null && body.Order is null && body.Maximum is null,
            "delete" or "test" => task && body.Input is null && body.Order is null && body.Maximum is null && !hasSecrets,
            "reorder" => noTask && body.Input is null && body.Order is not null && body.Maximum is null && !hasSecrets &&
                ControlRequestValidation.ValidIds(body.Order, 0, 99),
            "limit" => noTask && body.Input is null && body.Order is null && body.Maximum is >= 1 and <= 99 && !hasSecrets,
            _ => false
        });
        var result = new NotificationControlCommand
        {
            Action = body.Action, OperationId = ControlRequestBody.Uuid(body.OperationId),
            CatalogRevision = body.ExpectedCatalogRevision,
            TaskId = body.TaskId is null ? Guid.Empty : ControlRequestBody.Uuid(body.TaskId),
            TaskRevision = body.ExpectedTaskRevision ?? 0,
            Input = body.Input is null ? null : InputValue(body.Input),
            Order = body.Order?.Select(ControlRequestBody.Uuid).ToArray() ?? [],
            Maximum = body.Maximum ?? 0
        };
        try
        {
            if (hasSecrets) result.ReadSecrets(secrets);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static NotificationTaskInput InputValue(ControlNotificationCommandInput value)
    {
        var config = value.Configuration;
        Require(Text(value.Name, 1, 64) && Text(value.Remark, 0, 512) && value.Kind is "smtp" or "webhook");
        Require(config.TimeoutSeconds is >= 1 and <= 300 && config.SmtpPort is >= 1 and <= 65535 &&
            config.WebhookKind is "feishu" or "wecom" or "slack" or "discord" or "generic" &&
            config.SmtpSecurity is "auto" or "ssl" or "startTls" or "none");
        Require(Text(config.WebhookTemplate, 0, 65536) && Text(config.FeishuAppId, 0, 1024) &&
            Text(config.SlackChannelId, 0, 1024) && Text(config.SmtpHost, 0, 1024) &&
            Text(config.SmtpUser, 0, 1024) && Text(config.SmtpFrom, 0, 1024) &&
            Text(config.SmtpTo, 0, 4096) && Text(config.SmtpSubjectPrefix, 0, 1024));
        return new(value.Name, value.Remark, Enum.Parse<NotificationTaskKind>(value.Kind, true), value.IsEnabled,
            new(config.ScreenshotEnabled, (int)config.TimeoutSeconds, Enum.Parse<NotificationWebhookKind>(config.WebhookKind, true),
                config.WebhookTemplate, config.FeishuAppId, config.SlackChannelId, config.SmtpHost, (int)config.SmtpPort,
                Enum.Parse<NotificationSmtpSecurity>(config.SmtpSecurity, true), config.SmtpUser, config.SmtpFrom,
                config.SmtpTo, config.SmtpSubjectPrefix));
    }

    private void ReadSecrets(JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > 5) throw Invalid();
        var seen = new HashSet<NotificationSecretField>();
        foreach (var item in values.EnumerateArray())
        {
            ControlRequestBody.RequireMembers(item, "field", "expectedRevision", "disposition", "value");
            var field = NotificationSecretFields.Parse(Required(item, "field").GetString() ?? throw Invalid());
            if (!seen.Add(field)) throw Invalid();
            var revision = Revision(Required(item, "expectedRevision"));
            var disposition = Required(item, "disposition").GetString() switch
                { "keep" => SecretDisposition.Keep, "set" => SecretDisposition.Set, "clear" => SecretDisposition.Clear, _ => throw Invalid() };
            var hasValue = item.TryGetProperty("value", out var value);
            if (hasValue != (disposition == SecretDisposition.Set)) throw Invalid();
            Secrets.Add(new(field, revision, disposition, hasValue ? CopySecret(value) : null));
        }
    }

    private static SecretValue CopySecret(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        var chars = ArrayPool<char>.Shared.Rent(65537);
        try
        {
            using var encoded = new ControlJsonBuffer(6 * 65536 + 8192, Invalid);
            using (var writer = new Utf8JsonWriter(encoded)) { value.WriteTo(writer); writer.Flush(); }
            var reader = new Utf8JsonReader(encoded.Written.Span);
            if (!reader.Read() || reader.TokenType != JsonTokenType.String) throw Invalid();
            var count = reader.CopyString(chars);
            if (count is < 1 or > 65536) throw Invalid();
            return new(chars.AsSpan(0, count));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(chars.AsSpan()));
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    private static long Revision(JsonElement value) =>
        value.TryGetInt64(out var revision) && revision is >= 0 and <= NotificationTaskPolicy.MaximumRevision ? revision : throw Invalid();
    private static JsonElement Required(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var member) ? member : throw Invalid();
    private static ControlRequestException Invalid() => new(400, "notification_request_invalid");
    public void Dispose()
    {
        foreach (var edit in Secrets) edit.Value?.Dispose();
        Secrets.Clear();
    }
}
