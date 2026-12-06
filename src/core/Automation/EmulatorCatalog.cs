using System.Collections.Immutable;
using System.Net;
using System.Text.Json.Serialization;
using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Core.Automation;

public enum EmulatorVendor
{
    Mumu,
    [JsonStringEnumMemberName("ldplayer")] LdPlayer,
    [JsonStringEnumMemberName("bluestacks")] BlueStacks,
    Adb
}

public sealed record EmulatorGroup(Guid Id, long Revision, EmulatorVendor Vendor, string DisplayName, string Remark, int Order);
public sealed record ManagedEmulatorInstance(Guid Id, Guid GroupId, long Revision, string DisplayName, string Remark, int Order,
    EmulatorIdentification Identification);
public sealed record EmulatorIdentification(string? ExtensionId = null, string? ProviderId = null, string? InstallPath = null,
    string? NativeSelector = null, string? TargetId = null, string? Generation = null, string? Endpoint = null, string? AdbPath = null);
public sealed record DiscoveredEmulator(EmulatorVendor Vendor, string DisplayName, EmulatorIdentification Identification);
public sealed record EmulatorScriptReference(Guid Id, string Name);
public sealed class EmulatorInUseException(ImmutableArray<EmulatorScriptReference> scripts) : Exception("emulator_in_use")
{
    public ImmutableArray<EmulatorScriptReference> Scripts { get; } = scripts;
}

public static class EmulatorCatalogPolicy
{
    public static string Vendor(EmulatorVendor vendor) => vendor.ToString().ToLowerInvariant();

    public static string? DiscoveryKey(EmulatorIdentification value) => value.TargetId is null ? null :
        $"{value.ExtensionId}/{value.ProviderId}/{value.TargetId}";

    public static string RegistrationKey(EmulatorIdentification value) => DiscoveryKey(value) ?? "adb/" + Endpoint(value.Endpoint);

    public static string? Endpoint(string? value)
    {
        if (value is null || value.Length > 64 || value.LastIndexOf(':') <= 0 ||
            !IPEndPoint.TryParse(value, out var endpoint) || endpoint.Port == 0) return null;
        return endpoint.ToString();
    }

    internal static void Validate(AutomationCatalog catalog)
    {
        var groups = catalog.EmulatorGroups.ToDictionary(value => value.Id, value => value.Vendor);
        if (catalog.EmulatorGroups.Any(value => !Enum.IsDefined(value.Vendor) || !Labels(value.DisplayName, value.Remark, value.Order)) ||
            catalog.EmulatorGroups.Where(value => value.Vendor != EmulatorVendor.Adb).GroupBy(value => value.Vendor).Any(group => group.Count() != 1))
            throw new AutomationDefinitionException("emulator_group_invalid");

        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in catalog.EmulatorInstances)
        {
            if (!groups.TryGetValue(value.GroupId, out var vendor) || !Labels(value.DisplayName, value.Remark, value.Order) ||
                !ValidIdentification(vendor, value.Identification)) throw new AutomationDefinitionException("emulator_instance_invalid");
            if (!identities.Add(RegistrationKey(value.Identification)))
                throw new AutomationDefinitionException("emulator_identity_duplicate");
        }

        if (catalog.RemovedEmulatorKeys.IsDefault || catalog.RemovedEmulatorKeys.Length > 32768 ||
            catalog.RemovedEmulatorKeys.Any(value => value is not { Length: > 0 and <= 256 } || value.Any(char.IsControl)) ||
            catalog.RemovedEmulatorKeys.Distinct(StringComparer.Ordinal).Count() != catalog.RemovedEmulatorKeys.Length)
            throw new AutomationDefinitionException("emulator_removals_invalid");
        var instances = catalog.EmulatorInstances.Select(value => value.Id).ToHashSet();
        if (catalog.Scripts.Any(script => script.Target?.Android is { } target && !instances.Contains(target.EmulatorInstanceId)))
            throw new AutomationDefinitionException("emulator_reference_missing");
    }

    internal static bool ValidIdentification(EmulatorVendor vendor, EmulatorIdentification? value)
    {
        if (value is null) return false;
        if (vendor == EmulatorVendor.Adb)
            return Endpoint(value.Endpoint) is not null &&
                value is { ExtensionId: null, ProviderId: null, InstallPath: null, NativeSelector: null, TargetId: null, Generation: null } &&
                (value.AdbPath is null || AbsolutePath(value.AdbPath) && value.AdbPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        return Identifier(value.ExtensionId, 80) && Identifier(value.ProviderId, 96) &&
            AbsolutePath(value.InstallPath) && value.NativeSelector is { Length: > 0 and <= 128 } &&
            !value.NativeSelector.Any(char.IsControl) && FileTreePolicy.Digest(value.TargetId) && FileTreePolicy.Digest(value.Generation) &&
            (value.Endpoint is null || Endpoint(value.Endpoint) is { } endpoint && endpoint.StartsWith("127.0.0.1:", StringComparison.Ordinal)) &&
            value.AdbPath is null;
    }

    private static bool Labels(string? name, string? remark, int order) => name is { Length: > 0 and <= 512 } &&
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) && remark is { Length: <= 4000 } && !remark.Contains('\0') &&
        order is >= 0 and <= 4095;
    private static bool AbsolutePath(string? path) => path is { Length: > 3 and <= 32767 } && char.IsAsciiLetter(path[0]) &&
        path[1] == ':' && path[2] is '\\' or '/' && !path.Any(char.IsControl) && !path.AsSpan(2).Contains(':');
    private static bool Identifier(string? value, int limit) => value is { Length: > 0 } && value.Length <= limit &&
        value[0] is >= 'a' and <= 'z' && value.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character is '-' or '.');
}
