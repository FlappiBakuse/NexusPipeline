using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Maintenance;
using System.Collections.Immutable;
using System.Globalization;
using NexusPipeline.Core.Extensions;
using ExtensionMetadata = NexusPipeline.Core.Extensions.ExtensionMetadata;
using WireMetadata = NexusPipeline.Extensibility.Protocol.ExtensionMetadata;

namespace NexusPipeline.Platform.Extensions;

public sealed class ExtensionManifestAdmission
{
    private readonly ContractReader _reader;
    private readonly string _hostVersion;

    public ExtensionManifestAdmission(ContractReader reader) : this(reader, UpdateReleaseTrust.CurrentVersion) { }

    internal ExtensionManifestAdmission(ContractReader reader, string hostVersion)
    {
        _reader = reader;
        _hostVersion = hostVersion;
    }

    public ExtensionManifest ReadCurrent(ReadOnlyMemory<byte> bytes, string expectedExtensionId)
    {
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate manifest bytes from a plugin package before admission.
        var manifest = _reader.Read<ExtensionManifest>(bytes, "extension-manifest.schema.json");
        if (manifest.ExtensionId != expectedExtensionId || manifest.SdkVersion != SdkIdentity.Version ||
            manifest.ContractFingerprint != SdkIdentity.ContractFingerprint)
            throw new JsonException("extension_contract_identity_mismatch");
        if (!AutomaticUpdatePolicy.IsValidVersion(manifest.MinHostVersion) ||
            AutomaticUpdatePolicy.CompareVersions(manifest.MinHostVersion, _hostVersion) > 0)
            throw new JsonException("extension_host_version_unsupported");
        if (manifest.Kind == "data-specialized" && manifest.Specialized?.Compiler?.ExtensionId == manifest.ExtensionId)
            throw new JsonException("extension_compiler_dependency_invalid");
        if (manifest.Kind == "data-specialized" && manifest.Specialized?.ExecutionProvider?.ExtensionId == manifest.ExtensionId)
            throw new JsonException("extension_execution_dependency_invalid");
        if (manifest.Specialized is { ExclusiveProgramInUserSession: true, ExclusiveProgram: not true })
            throw new JsonException("extension_exclusive_program_scope_invalid");
        if (manifest.Kind == "managed-code" && manifest.Specialized is { } driver &&
            (driver.Compiler?.ExtensionId != manifest.ExtensionId || driver.ExecutionProvider?.ExtensionId != manifest.ExtensionId ||
                manifest.Managed?.Compilers?.Contains(driver.Compiler.CompilerId, StringComparer.Ordinal) != true ||
                driver.ExecutionProvider.EntryId != manifest.Execution?.EntryId))
            throw new JsonException("extension_driver_declaration_unbound");
        if (ExtensionMetadataReader.Read(manifest.Metadata) is { } metadata &&
            (metadata.DisplayName != manifest.DisplayName || metadata.GameName != manifest.GameName || metadata.Summary != manifest.Summary ||
             metadata.DefaultLocale != manifest.Localization?.DefaultLocale ||
             !metadata.Locales.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(manifest.Localization.Locales.Keys)))
            throw new JsonException("extension_manifest_metadata_unbound");
        return manifest;
    }
}

internal static class ExtensionMetadataReader
{
    internal static ExtensionMetadata? Read(WireMetadata? value)
    {
        if (value is null) return null;
        var locales = value.Locales.ToImmutableDictionary(pair => pair.Key, pair => new ExtensionLocaleText(
            pair.Value.GetProperty("displayName").GetString()!, pair.Value.GetProperty("gameName").GetString()!,
            pair.Value.GetProperty("summary").GetString()!), StringComparer.Ordinal);
        if (!locales.TryGetValue(value.DefaultLocale, out var fallback) || fallback.DisplayName != value.DisplayName ||
            fallback.GameName != value.GameName || fallback.Summary != value.Summary)
            throw new JsonException("extension_localization_default_unbound");
        return new(value.DefaultLocale, value.DisplayName, value.GameName, value.Summary, value.Author,
            value.Tags.ToImmutableArray(), locales, Date(value.CreatedAt), Date(value.UpdatedAt));
    }

    private static DateTimeOffset? Date(string? value)
    {
        if (value is null) return null;
        var parsed = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.None);
        if (parsed.Offset != TimeSpan.Zero) throw new JsonException("extension_metadata_date_invalid");
        return parsed;
    }
}

public sealed class FrontendAdmission(ContractReader reader)
{
    public FrontendHandshake ReadHandshake(ReadOnlyMemory<byte> manifestBytes, ReadOnlyMemory<byte> handshakeBytes, string extensionId)
    {
        var manifest = new ExtensionManifestAdmission(reader).ReadCurrent(manifestBytes, extensionId);
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate the plugin frontend handshake at the extension boundary.
        var handshake = reader.Read<FrontendHandshake>(handshakeBytes, "frontend-handshake.schema.json");
        if (manifest.ExtensionId != extensionId || handshake.ExtensionId != extensionId ||
            manifest.Kind != "managed-code" || manifest.Frontend is null || !manifest.Capabilities.Contains("ui.contribute") ||
            handshake.SdkVersion != SdkIdentity.Version || handshake.ContractFingerprint != SdkIdentity.ContractFingerprint)
            throw new JsonException("frontend_contract_identity_mismatch");
        return handshake;
    }
}
