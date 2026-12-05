using System.Text.Json.Serialization;
using NexusPipeline.Core.Extensions;

namespace NexusPipeline.Core.Secrets;

public enum SecretAccessKind { Status, Read, Write }
public enum SecretDisposition { Keep, Set, Clear }
public enum FieldOwnerKind { Unknown, Extension, Host, NotificationTask }
[Flags]
public enum SecretSubjectScopes { None = 0, OwnExtension = 1, SelectedBinding = 2 }

public sealed record SecretFieldKey
{
    public FieldOwnerKind OwnerKind { get; }
    public string? ExtensionId { get; }
    public Guid SubjectId { get; }
    public Guid? OwnerInstanceId { get; }
    public string Field { get; }
    public SecretFieldKey(string extensionId, Guid subjectId, string field)
        : this(FieldOwnerKind.Extension, extensionId, subjectId, field, default) { }

    [JsonConstructor]
    public SecretFieldKey(FieldOwnerKind ownerKind, string? extensionId, Guid subjectId, string field, Guid? ownerInstanceId)
    {
        if (ownerKind == FieldOwnerKind.Extension)
        {
            ExtensionIdentifiers.Require(extensionId!);
            if (ownerInstanceId is not null) throw new ArgumentException("secret_field_owner_invalid");
        }
        else if (ownerKind == FieldOwnerKind.Host)
        {
            if (extensionId is not null || field is not ("proxy-password" or "control-bearer") || ownerInstanceId is not null)
                throw new ArgumentException("secret_field_owner_invalid");
        }
        else if (ownerKind == FieldOwnerKind.NotificationTask)
        {
            if (extensionId is not null || ownerInstanceId is null || ownerInstanceId == Guid.Empty)
                throw new ArgumentException("secret_field_owner_invalid");
            _ = NotificationSecretFields.Parse(field);
        }
        else throw new ArgumentException("secret_field_owner_invalid");
        if (subjectId == Guid.Empty ||
            string.IsNullOrWhiteSpace(field) || field.Length > 80 ||
            field.Any(character => character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new ArgumentException("secret_field_identity_invalid");
        OwnerKind = ownerKind;
        ExtensionId = extensionId;
        SubjectId = subjectId;
        OwnerInstanceId = ownerInstanceId;
        Field = field;
    }

    public static SecretFieldKey HostProxyPassword(Guid instanceId) =>
        new(FieldOwnerKind.Host, null, instanceId, "proxy-password", default);

    public static SecretFieldKey HostControlBearer(Guid instanceId) =>
        new(FieldOwnerKind.Host, null, instanceId, "control-bearer", default);

    public static SecretFieldKey NotificationTask(Guid instanceId, Guid taskId, NotificationSecretField field) =>
        new(FieldOwnerKind.NotificationTask, null, taskId, NotificationSecretFields.Name(field), instanceId);

    public void RequireStandaloneMutation()
    {
        if (OwnerKind == FieldOwnerKind.NotificationTask)
            throw new UnauthorizedAccessException("notification_secret_publication_required");
    }

    public void RequireGenericRead()
    {
        if (OwnerKind == FieldOwnerKind.Host) throw new UnauthorizedAccessException("host_secret_reference_required");
        if (OwnerKind == FieldOwnerKind.NotificationTask)
            throw new UnauthorizedAccessException("notification_secret_reference_required");
    }

    public void RequireExtensionOwner(string extensionId)
    {
        ExtensionIdentifiers.Require(extensionId);
        if (OwnerKind != FieldOwnerKind.Extension || ExtensionId != extensionId)
            throw new UnauthorizedAccessException("secret_extension_owner_unbound");
    }
}

public sealed record SecretFieldStatus(long Revision, Guid? SecretId, bool IsConfigured, bool IsReadable);

public interface ISecretAccessPolicy
{
    void AssertAllowed(SecretFieldKey key, SecretAccessKind access, SecretSubjectScopes declaredScopes);
}

public interface ISecretFieldStore
{
    ValueTask<SecretFieldStatus> GetStateAsync(SecretFieldKey key, CancellationToken cancellationToken);
    ValueTask<SecretFieldStatus> ApplyAsync(Guid operationId, SecretFieldKey key, long expectedRevision,
        SecretDisposition disposition, SecretValue? value, CancellationToken cancellationToken);
    ValueTask<SecretValue> ReadAsync(SecretFieldKey key, CancellationToken cancellationToken);
    ValueTask<(SecretValue? Content, Guid? SecretId, long Revision)> ReadVersionedAsync(
        SecretFieldKey key, CancellationToken cancellationToken);
}

public enum NotificationSecretField { WebhookUrl, WebhookSecret, FeishuAppSecret, SlackBotToken, SmtpPassword }

public static class NotificationSecretFields
{
    public static string Name(NotificationSecretField field) => field switch
    {
        NotificationSecretField.WebhookUrl => "webhook-url",
        NotificationSecretField.WebhookSecret => "webhook-secret",
        NotificationSecretField.FeishuAppSecret => "feishu-app-secret",
        NotificationSecretField.SlackBotToken => "slack-bot-token",
        NotificationSecretField.SmtpPassword => "smtp-password",
        _ => throw new ArgumentException("notification_secret_field_invalid", nameof(field))
    };

    public static NotificationSecretField Parse(string name) => name switch
    {
        "webhook-url" => NotificationSecretField.WebhookUrl,
        "webhook-secret" => NotificationSecretField.WebhookSecret,
        "feishu-app-secret" => NotificationSecretField.FeishuAppSecret,
        "slack-bot-token" => NotificationSecretField.SlackBotToken,
        "smtp-password" => NotificationSecretField.SmtpPassword,
        _ => throw new ArgumentException("notification_secret_field_invalid", nameof(name))
    };
}

public sealed class OwnSecretPolicy : ISecretAccessPolicy
{
    public void AssertAllowed(SecretFieldKey key, SecretAccessKind access, SecretSubjectScopes declaredScopes)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Enum.IsDefined(access) || (declaredScopes & ~(SecretSubjectScopes.OwnExtension | SecretSubjectScopes.SelectedBinding)) != 0)
            throw new UnauthorizedAccessException("secret_access_scope_invalid");
        if (key.OwnerKind != FieldOwnerKind.Extension ||
            (declaredScopes & SecretSubjectScopes.OwnExtension) == 0)
            throw new UnauthorizedAccessException("secret_subject_scope_unbound");
        // The extension port creates this namespace from its actual activation, never a caller-supplied extension ID.
        key.RequireExtensionOwner(key.ExtensionId!);
    }
}

public sealed record SecretFieldReference
{
    public const long MaximumRevision = 9007199254740991L;
    public long Revision { get; }
    public Guid? SecretId { get; }

    public SecretFieldReference(long revision, Guid? secretId)
    {
        if (revision is < 0 or > MaximumRevision || secretId == Guid.Empty) throw new ArgumentException("secret_reference_invalid");
        Revision = revision;
        SecretId = secretId;
    }
}

public static class SecretMutationPolicy
{
    public static SecretFieldReference Apply(SecretFieldReference current, long expectedRevision, SecretDisposition disposition, Guid? candidate)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (!Enum.IsDefined(disposition) || expectedRevision is < 0 or > SecretFieldReference.MaximumRevision
            || candidate == Guid.Empty || (disposition == SecretDisposition.Set) != candidate.HasValue)
            throw new ArgumentException("secret_mutation_invalid");
        if (current.Revision != expectedRevision) throw new InvalidOperationException("secret_revision_conflict");
        return disposition == SecretDisposition.Keep ? current : new(checked(current.Revision + 1), candidate);
    }
}

public delegate void SecretValueReader(ReadOnlySpan<char> value);

public sealed class SecretValue : IDisposable
{
    private readonly object _gate = new();
    private char[]? _value;
    public SecretValue(ReadOnlySpan<char> value)
    {
        if (value.Length is < 1 or > 65536) throw new ArgumentException("secret_value_size_invalid");
        _value = value.ToArray();
    }
    public void Use(SecretValueReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_value is null, this);
            reader(_value);
        }
    }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_value is null) return;
            Array.Clear(_value);
            _value = null;
        }
    }
    public override string ToString() => "[secret value]";
}
