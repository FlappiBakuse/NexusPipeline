using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record InitialExtensionFile(string Name, long SizeBytes, string Sha256, PhysicalObjectIdentity Identity);
internal sealed record InitialExtensionState(string Format, int Version, Guid InstanceId, string SourcePath,
    PhysicalObjectIdentity SourceIdentity, InitialExtensionFile[] Files, BlobReference Pointer, BlobReference Catalog,
    BlobReference Signature, string[] ExtensionIds, string[] EnableIds,
    bool PreferencesPrepared, bool Complete, Guid CatalogOperation, Guid OperationId, ExtensionApplyRequest? Request,
    Guid PreferenceOperation, HostSettingsChange? PreferenceChange);

internal sealed class InitialExtensionStateStore(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    internal InitialExtensionState? Read()
    {
        lease.VerifyHeld(instance);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = DatabaseConnections.Command(connection, null, "SELECT state_json FROM initial_extension_state WHERE singleton=1;");
        if (command.ExecuteScalar() is not byte[] bytes) return null;
        using var strict = StrictJson.Parse(bytes, 1048576, 262144, false);
        var value = strict.RootElement.Deserialize<InitialExtensionState>(Json) ?? throw Invalid();
        Validate(value); return value;
    }

    internal InitialExtensionState Save(InitialExtensionState value)
    {
        Validate(value); lease.VerifyHeld(instance);
        var bytes = BoundedJson.Serialize(value, Json, 1048576);
        return database.Write((connection, transaction) =>
        {
            DatabaseConnections.Execute(connection, transaction,
                "INSERT INTO initial_extension_state VALUES(1,$0) ON CONFLICT(singleton) DO UPDATE SET state_json=excluded.state_json;", bytes);
            return value;
        }, durable: true);
    }

    internal static byte[] ReadBytes(Stream input)
    {
        var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes); return bytes;
    }

    private void Validate(InitialExtensionState value)
    {
        if (value.Format != "nexus.extensions.initialization" || value.Version != 1 || value.InstanceId != instance.InstanceId ||
            value.ExtensionIds is not { Length: >= 1 and <= 64 } || value.Files is not { Length: >= 4 and <= 68 } ||
            value.EnableIds is null || value.ExtensionIds.Distinct(StringComparer.Ordinal).Count() != value.ExtensionIds.Length ||
            value.EnableIds.Any(id => !value.ExtensionIds.Contains(id, StringComparer.Ordinal)) ||
            value.Files.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Files.Length ||
            value.SourceIdentity is null || value.CatalogOperation == Guid.Empty || value.SourcePath != PhysicalPathPolicy.NormalizeWithoutLinks(value.SourcePath) ||
            value.SourcePath == instance.RuntimeRoot || value.SourcePath.StartsWith(instance.RuntimeRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            value.Request is not null && (value.OperationId == Guid.Empty || !value.ExtensionIds.Contains(value.Request.ExtensionId)) ||
            value.PreferenceChange is not null && value.PreferenceOperation == Guid.Empty) throw Invalid();
        foreach (var id in value.ExtensionIds) NexusPipeline.Core.Extensions.ExtensionIdentifiers.Require(id);
        foreach (var file in value.Files)
        {
            PhysicalPathPolicy.ValidateRelativePath(file.Name);
            if (file.Name.Contains('/') || file.Name.Contains('\\') || file.Identity is null ||
                file.SizeBytes is < 1 or > 268435456 || file.Sha256 is not { Length: 64 } ||
                file.Sha256.Any(c => !char.IsAsciiHexDigitLower(c))) throw Invalid();
        }
    }

    internal static IOException Invalid() => new("initial_extensions_state_invalid");
}
