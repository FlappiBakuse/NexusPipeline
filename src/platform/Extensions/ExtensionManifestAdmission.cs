using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Maintenance;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NexusPipeline.Core.Extensions;
using ExtensionMetadata = NexusPipeline.Core.Extensions.ExtensionMetadata;
using WireMetadata = NexusPipeline.Extensibility.Protocol.ExtensionMetadata;
using static NexusPipeline.Platform.Serialization.ControlRequestJson;

namespace NexusPipeline.Platform.Extensions;

public sealed class ExtensionManifestAdmission
{
    internal const string Incompatible = "extension_manifest_incompatible";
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
        var manifest = Validate(_reader.Read<ExtensionManifest>(bytes));
        return RequireCurrent(manifest, expectedExtensionId, _hostVersion);
    }

    internal ExtensionManifest? ReadInstalled(ExtensionInstallation installed)
    {
        if (!installed.Metadata.IsInstalled) return null;
        try { return ReadCurrent(installed.ManifestBytes, installed.Metadata.ExtensionId); }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException)
        { return null; }
    }

    internal ExtensionManifest ReadLocal(ReadOnlyMemory<byte> bytes)
    {
        var manifest = Validate(_reader.Read<ExtensionManifest>(bytes));
        return RequireCurrent(manifest, manifest.ExtensionId, _hostVersion);
    }

    internal static ExtensionManifest Validate(ExtensionManifest manifest)
    {
        Require(manifest.Format == "nexus.extension.manifest" && manifest.Version == 1 &&
            ExtensionId(manifest.ExtensionId) && ArtifactName(manifest.ArtifactName) && Text(manifest.DisplayName, 1, 120) &&
            AutomaticUpdatePolicy.IsValidVersion(manifest.PackageVersion) && AutomaticUpdatePolicy.IsValidVersion(manifest.MinHostVersion) &&
            manifest.SdkVersion == SdkIdentity.Version && Digest(manifest.ContractFingerprint));
        var capabilities = manifest.Capabilities;
        Require(Options(capabilities, "ui.contribute", "execution.drive", "emulator.provide", "target.android", "task.adapt",
            "configuration.edit", "schedule.register", "notification.submit", "source.compile"));
        Require(manifest.Kind switch
        {
            "managed-code" => manifest.Managed is not null,
            "data-specialized" => manifest.Specialized is not null && manifest.Managed is null && manifest.Frontend is null,
            _ => false
        });
        Require(capabilities.Contains("ui.contribute") == (manifest.Frontend is not null));
        Require(capabilities.Contains("source.compile") == (manifest.Managed?.Compilers is not null) &&
            capabilities.Contains("emulator.provide") == (manifest.Managed?.Emulators is not null));
        var permissions = manifest.Permissions;
        Require(Options(permissions.DesktopAccess, "interactive-login", "window-inventory") &&
            Options(permissions.FileAccess, "instance-data", "selected-script-root", "selected-media-root") &&
            Options(permissions.ProcessAccess, "owned-worker", "selected-upstream") &&
            Options(permissions.SecretAccess, "own-extension", "selected-binding") &&
            (permissions.NetworkOrigins is null || permissions.NetworkOrigins.Count <= 32 &&
                permissions.NetworkOrigins.All(Origin)) &&
            (permissions.LoginOrigins is null || Unique(permissions.LoginOrigins, 16, Origin)));
        if (manifest.Managed is { } managed)
        {
            Require(RelativePath(managed.EntryAssembly) && Text(managed.EntryType, 1, 256) &&
                (managed.Compilers is null || managed.Compilers.Count > 0 && Unique(managed.Compilers, 4, ProviderId)) &&
                (managed.Emulators is null || managed.Emulators.Count > 0 && Unique(managed.Emulators, 4, ProviderId)) &&
                (managed.NativeLibraries is null || Unique(managed.NativeLibraries, 32,
                    path => RelativePath(path) && path.EndsWith(".dll", StringComparison.Ordinal))));
        }
        if (manifest.Frontend is { } frontend)
            Require(frontend.SdkVersion == SdkIdentity.Version && RelativePath(frontend.Entry) &&
                frontend.Styles.Count <= 16 && frontend.Styles.All(RelativePath));
        if (manifest.Specialized is { } specialized) ValidateSpecialized(specialized);
        if (capabilities.Contains("source.compile") || manifest.Specialized?.Compiler is not null)
            Require(permissions.FileAccess?.Contains("selected-script-root") == true);
        if (manifest.Execution is { } execution)
            ValidateExecution(execution, capabilities, permissions.ProcessAccess);
        Require((manifest.GameName is null || Text(manifest.GameName, 0, 120)) &&
            (manifest.Summary is null || Text(manifest.Summary, 0, 1024)) &&
            (manifest.Author is null || Text(manifest.Author, 0, 120)) &&
            (manifest.Tags is null || Unique(manifest.Tags, 32, tag => Text(tag, 1, 80))) &&
            (manifest.Icon is null || RelativePath(manifest.Icon) &&
                (manifest.Icon.EndsWith(".png", StringComparison.Ordinal) || manifest.Icon.EndsWith(".ico", StringComparison.Ordinal))));
        if (manifest.Localization is { } localization)
            Require(ExtensionMetadataReader.Locale(localization.DefaultLocale) && localization.Locales.Count is >= 1 and <= 16 &&
                localization.Locales.All(pair => ExtensionMetadataReader.Locale(pair.Key) &&
                    pair.Value.ValueKind == JsonValueKind.String && RelativePath(pair.Value.GetString())));
        return manifest;
    }

    private static void ValidateSpecialized(ExtensionManifestSpecialized specialized)
    {
        Require(RelativePath(specialized.AdapterEntry) &&
            (specialized.EditorForbiddenArguments is null || Unique(specialized.EditorForbiddenArguments, 64, value => Text(value, 1, 120))) &&
            (specialized.EditorLifecycle is not { } editor || Text(editor.ResourceId, 1, 120) &&
                Text(editor.Field, 1, 120) && Text(editor.PrepareValue, 0, 256) && Text(editor.CommitValue, 0, 256)) &&
            (specialized.Compiler is not { } compiler || ExtensionId(compiler.ExtensionId) && ProviderId(compiler.CompilerId)) &&
            (specialized.ExecutionProvider is not { } provider ||
                ExtensionId(provider.ExtensionId) && Matches(provider.EntryId, 120, @"\A[a-z][a-z0-9.-]*\z")));
        if (specialized.ReadOnlySources is { } sources)
            Require(sources.Entries.Count > 0 && Unique(sources.Entries, 256, RelativePath) && Unique(sources.Directories, 16, RelativePath));
        if (specialized.InstancePolicy is { } instance)
            Require(instance.GamePathResource is null && instance.GamePathSelector is null ||
                Text(instance.GamePathResource, 1, 120) && instance.GamePathSelector is { Count: >= 1 and <= 16 } &&
                instance.GamePathSelector.All(value => Text(value, 1, 120)));
    }

    private static void ValidateExecution(ExtensionManifestExecution execution, IReadOnlyList<string> capabilities,
        IReadOnlyList<string>? permissions)
    {
        Require(capabilities.Contains("execution.drive") && permissions?.Contains("owned-worker") == true &&
            permissions.Contains("selected-upstream") && execution.Protocol == "nexus.execution.provider/1" &&
            execution.GracefulStop is not false && execution.TargetControl is not false &&
            Matches(execution.EntryId, 120, @"\A[a-z][a-z0-9.-]*\z") && WorkerPath(execution.WorkerEntry) &&
            execution.Arguments.Count <= 128 && execution.Arguments.All(value => Text(value, 0, 4096)));
        if (execution.Launcher is { } launcher)
            Require(WorkerPath(launcher.Entry) && !launcher.WritesManagedConfiguration &&
                launcher.TerminalProtocol == "worker-terminal/1" && launcher.Arguments.Count <= 128 &&
                launcher.Arguments.All(value => Text(value, 0, 4096)));
        if (execution.Retry is { } retry) ValidateRetry(retry);
        if (execution.ConfigurationResources is { } resources)
            Require(resources.Count <= 32 && resources.All(resource => resource is not null &&
                Matches(resource.ResourceId, 120, @"\A[a-z][a-z0-9.-]*\z") &&
                resource.DeclarationIndex is >= 0 and <= 31 && Revision(resource.DefinitionRevision, 1)));
    }

    internal static void ValidateRetry(ExecutionProviderRetry retry) =>
        Require(retry.Safety == "safe" && retry.Scope == "workerAndUpstream" &&
            retry.IdempotencyProtocol == "stable-run-binding/1" && retry.Outcomes.Count == 2 &&
            retry.Outcomes.Contains("failed") && retry.Outcomes.Contains("interrupted"));

    internal static bool ArtifactName(string? value) => Matches(value, 100, @"\A[A-Za-z][A-Za-z0-9]*\z");
    private static bool ProviderId(string? value) => Matches(value, 64, @"\A[a-z][a-z0-9.-]*\z");
    internal static bool Matches(string? value, int limit, string pattern) =>
        value is { Length: > 0 } && value.Length <= limit && Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant);
    private static bool RelativePath(string? value) =>
        Matches(value, 240, @"\A(?!/)(?!.*(?:\A|/)\.\.(?:/|\z))[A-Za-z0-9_.@/-]+\z");
    private static bool WorkerPath(string value) => RelativePath(value) && value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    private static bool Origin(string value) => value is { Length: <= 512 } &&
        (value.StartsWith("https://", StringComparison.Ordinal) || value.StartsWith("http://", StringComparison.Ordinal)) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString();
    private static bool Options(IReadOnlyList<string>? values, params string[] allowed) =>
        values is null || Unique(values, allowed.Length, allowed.Contains);
    private static bool Unique(IReadOnlyList<string> values, int maximum, Func<string, bool> valid) =>
        values.Count <= maximum && values.All(valid) && values.Distinct(StringComparer.Ordinal).Count() == values.Count;

    internal static ExtensionManifest ReadAdmitted(ReadOnlyMemory<byte> bytes, string extensionId) =>
        RequireCurrent(StrictJson.ReadFrozen<ExtensionManifest>(bytes), extensionId, UpdateReleaseTrust.CurrentVersion);

    private static ExtensionManifest RequireCurrent(ExtensionManifest manifest, string expectedExtensionId, string hostVersion)
    {
        if (manifest.ExtensionId != expectedExtensionId || manifest.SdkVersion != SdkIdentity.Version ||
            manifest.ContractFingerprint != SdkIdentity.ContractFingerprint)
            throw new JsonException("extension_contract_identity_mismatch");
        if (!AutomaticUpdatePolicy.IsValidVersion(manifest.MinHostVersion) ||
            AutomaticUpdatePolicy.CompareVersions(manifest.MinHostVersion, hostVersion) > 0)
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
        if (ExtensionMetadataReader.Read(manifest.Metadata) is { } metadata)
        {
            if (manifest.Localization is not { } localization || metadata.DisplayName != manifest.DisplayName ||
                metadata.GameName != manifest.GameName || metadata.Summary != manifest.Summary ||
                metadata.DefaultLocale != localization.DefaultLocale ||
                !metadata.Locales.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(localization.Locales.Keys))
                throw new JsonException("extension_manifest_metadata_unbound");
        }
        return manifest;
    }
}

internal static class ExtensionMetadataReader
{
    internal static ExtensionMetadata? Read(WireMetadata? value)
    {
        if (value is null) return null;
        Require(Locale(value.DefaultLocale) && Text(value.DisplayName, 1, 120) && Text(value.GameName, 0, 120) &&
            Text(value.Summary, 0, 1024) && (value.Author is null || Text(value.Author, 0, 120)) &&
            value.Tags.Count <= 32 && value.Tags.All(tag => Text(tag, 1, 80)) &&
            value.Tags.Distinct(StringComparer.Ordinal).Count() == value.Tags.Count &&
            value.Locales.Count <= 16 && value.Locales.Keys.All(Locale));
        var locales = value.Locales.ToImmutableDictionary(pair => pair.Key, pair => ReadLocale(pair.Value), StringComparer.Ordinal);
        if (!locales.TryGetValue(value.DefaultLocale, out var fallback) || fallback.DisplayName != value.DisplayName ||
            fallback.GameName != value.GameName || fallback.Summary != value.Summary)
            throw new JsonException("extension_localization_default_unbound");
        return new(value.DefaultLocale, value.DisplayName, value.GameName, value.Summary, value.Author,
            value.Tags.ToImmutableArray(), locales, Date(value.CreatedAt), Date(value.UpdatedAt));
    }

    private static DateTimeOffset? Date(string? value)
    {
        if (value is null) return null;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
            parsed.Offset != TimeSpan.Zero) throw new JsonException("extension_metadata_date_invalid");
        return parsed;
    }

    internal static bool Locale(string? value) =>
        ExtensionManifestAdmission.Matches(value, 35, @"\A[a-z]{2,3}(?:-[A-Z][a-z]{3})?(?:-[A-Z]{2}|-[0-9]{3})?\z");

    private static ExtensionLocaleText ReadLocale(JsonElement value)
    {
        var text = StrictJson.ReadFrozen<LocaleText>(value);
        Require(Text(text.DisplayName, 1, 120) && Text(text.GameName, 0, 120) && Text(text.Summary, 0, 1024));
        return new(text.DisplayName, text.GameName, text.Summary);
    }

    private sealed record LocaleText
    {
        [JsonPropertyName("displayName")]
        public required string DisplayName { get; init; }
        [JsonPropertyName("gameName")]
        public required string GameName { get; init; }
        [JsonPropertyName("summary")]
        public required string Summary { get; init; }
    }
}
