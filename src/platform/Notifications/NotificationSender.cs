using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class NotificationSender(RuntimeInstance instance, NexusStateDatabase database, SecretFieldService secrets,
    NotificationWebhookEndpoints endpoints)
{
    internal static readonly ResourceClaim[] Claims =
    [
        new("notifications:catalog", ResourceClaimMode.Reference), new("secrets:fields", ResourceClaimMode.Reference),
        new("settings:host", ResourceClaimMode.Reference)
    ];

    internal async Task<NotificationTransportResult> SendAsync(NotificationDelivery delivery, ResourceOperationLease root,
        CancellationToken cancellation)
    {
        var payload = delivery.Payload;
        var task = payload.Task;
        var dispatched = false;
        try
        {
            using var material = new NotificationSecretMaterial(new SecretFieldStore(instance, database, null), payload);
            using var attachment = NotificationAttachment.Open(instance, payload.Attachment);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.Token.ThrowIfCancellationRequested();
            timeout.CancelAfter(TimeSpan.FromSeconds(task.Configuration.TimeoutSeconds));
            if (task.Kind == NotificationTaskKind.Smtp)
                return await NotificationSmtpTransport.SendAsync(payload, task, material, attachment, timeout.Token, null,
                    () => dispatched = true).ConfigureAwait(false);
            using var proxy = secrets.PrepareProxyCredential(root, delivery.Id);
            var proxyPreferences = new HostSettingsStore(database).Read().Values.Proxy;
            using var client = CreateHttpClient(proxyPreferences, proxy);
            dispatched = true;
            return await new NotificationWebhookTransport(endpoints).SendAsync(payload, task, material, client, attachment, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or
            System.Security.Cryptography.CryptographicException or UnauthorizedAccessException or FormatException or OperationCanceledException)
        {
            return new(dispatched ? NotificationTransportOutcome.Unknown : NotificationTransportOutcome.Rejected, null);
        }
    }

    private static HttpClient CreateHttpClient(ProxyPreferences preferences, PreparedProxyCredential proxy)
    {
        if (preferences.Mode != ProxyMode.Http || string.IsNullOrWhiteSpace(preferences.UserName) || !proxy.IsConfigured)
            return ProbeHttpClient.Create(preferences, null);
        HttpClient? client = null;
        proxy.Use(value =>
        {
            using var material = new SecretValue(value);
            client = ProbeHttpClient.Create(preferences, material);
        });
        return client ?? throw new IOException("notification_proxy_unavailable");
    }
}

[SupportedOSPlatform("windows")]
internal sealed class NotificationSecretMaterial : IDisposable
{
    private readonly Dictionary<NotificationSecretField, SecretValue> _values = [];

    internal NotificationSecretMaterial(SecretFieldStore store, NotificationDeliveryPayload payload)
    {
        try
        {
            foreach (var (field, secret) in payload.Secrets)
                _values.Add(field, store.ReadNotificationSnapshot(payload.Task.Id, field, secret));
        }
        catch { Dispose(); throw; }
    }

    internal bool Has(NotificationSecretField field) => _values.ContainsKey(field);
    internal void Use(NotificationSecretField field, SecretValueReader reader) => _values[field].Use(reader);

    internal string Text(NotificationSecretField field)
    {
        string? text = null;
        Use(field, value => text = new string(value));
        return text ?? throw new IOException("notification_secret_unavailable");
    }

    public void Dispose()
    {
        foreach (var value in _values.Values) value.Dispose();
        _values.Clear();
    }
}

internal enum NotificationTransportOutcome { Delivered, Rejected, Unknown }
internal sealed record NotificationTransportResult(NotificationTransportOutcome Outcome, int? StatusCode, bool Retryable = false);
