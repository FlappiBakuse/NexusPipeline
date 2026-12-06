using System.Collections.Immutable;
using NexusPipeline.Core.Automation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization.Protocol;
using Target = NexusPipeline.Core.Automation.AutomationTarget;
using WireTarget = NexusPipeline.Platform.Serialization.Protocol.AutomationTarget;

namespace NexusPipeline.Platform.Automation;

internal static class AutomationTargetCodec
{
    internal static Target? FromWire(WireTarget? value) => value is null ? null : new(
        value.Kind switch { "pc" => AutomationTargetKind.Pc, "android" => AutomationTargetKind.Android, _ => throw Invalid() },
        value.LaunchByHost, checked((int)(value.WaitSeconds ?? 0)), value.ForceCloseAtEnd,
        value.Pc is not { } pc ? null : new(Path(pc.LaunchExecutable), pc.Arguments.ToImmutableArray(), Path(pc.ReadyExecutable),
            pc.ReadinessMode switch { "process" => AutomationPcReadiness.Process, "visibleWindow" => AutomationPcReadiness.VisibleWindow, _ => throw Invalid() }),
        value.Android is not { } android ? null : new(Guid.ParseExact(android.EmulatorInstanceId, "D"),
            checked((int)android.WaitSeconds), string.IsNullOrEmpty(android.Package) ? null : android.Package));

    internal static WireTarget? ToWire(Target? value) => value is null ? null : new()
    {
        Kind = value.Kind switch { AutomationTargetKind.Pc => "pc", AutomationTargetKind.Android => "android", _ => throw Invalid() },
        LaunchByHost = value.LaunchByHost, WaitSeconds = value.Pc is null ? null : value.WaitSeconds, ForceCloseAtEnd = value.ForceCloseAtEnd,
        Pc = value.Pc is not { } pc ? null : new()
        {
            LaunchExecutable = Path(pc.LaunchExecutable), Arguments = pc.Arguments, ReadyExecutable = Path(pc.ReadyExecutable),
            ReadinessMode = pc.ReadinessMode switch { AutomationPcReadiness.Process => "process", AutomationPcReadiness.VisibleWindow => "visibleWindow", _ => throw Invalid() }
        },
        Android = value.Android is not { } android ? null : new()
        {
            EmulatorInstanceId = android.EmulatorInstanceId.ToString("D"), WaitSeconds = android.WaitSeconds,
            Package = string.IsNullOrEmpty(android.Package) ? null : android.Package
        }
    };

    private static AutomationPath Path(AutomationPathsPortablePath value) => new(Guid.ParseExact(value.RootId, "D"), value.Relative);
    private static AutomationPathsPortablePath Path(AutomationPath value) => new() { RootId = value.RootId.ToString("D"), Relative = value.RelativePath };
    private static IOException Invalid() => new("automation_target_persisted_invalid");
}

internal static class EmulatorCatalogCodec
{
    internal static EmulatorGroup Read(EmulatorCatalogGroup row, long revision = 0) =>
        new(Guid.ParseExact(row.Id, "D"), revision, Enum.Parse<EmulatorVendor>(row.Vendor, true), row.DisplayName, row.Remark, checked((int)row.Order));
    internal static ManagedEmulatorInstance Read(EmulatorCatalogInstance row, long revision = 0) =>
        new(Guid.ParseExact(row.Id, "D"), Guid.ParseExact(row.GroupId, "D"), revision, row.DisplayName, row.Remark, checked((int)row.Order), Read(row.Identification));
    internal static DiscoveredEmulator Read(EmulatorCatalogCandidate row) =>
        new(Enum.Parse<EmulatorVendor>(row.Vendor, true), row.DisplayName, Read(row.Identification));
    internal static EmulatorCatalogGroup Write(EmulatorGroup row) => new() { Id = row.Id.ToString("D"),
        Vendor = EmulatorCatalogPolicy.Vendor(row.Vendor), DisplayName = row.DisplayName, Remark = row.Remark, Order = row.Order };
    internal static EmulatorCatalogInstance Write(ManagedEmulatorInstance row) => new() { Id = row.Id.ToString("D"),
        GroupId = row.GroupId.ToString("D"), DisplayName = row.DisplayName, Remark = row.Remark, Order = row.Order,
        Identification = Write(row.Identification) };

    private static EmulatorIdentification Read(EmulatorCatalogIdentification row) => new(row.ExtensionId, row.ProviderId, row.InstallPath,
        row.NativeSelector, row.TargetId, row.Generation, row.Endpoint is null ? null : EmulatorCatalogPolicy.Endpoint(row.Endpoint) ??
            throw new AutomationDefinitionException("emulator_endpoint_invalid"), row.AdbPath);
    private static EmulatorCatalogIdentification Write(EmulatorIdentification row) => new()
    {
        ExtensionId = row.ExtensionId, ProviderId = row.ProviderId, InstallPath = row.InstallPath, NativeSelector = row.NativeSelector,
        TargetId = row.TargetId, Generation = row.Generation, Endpoint = row.Endpoint, AdbPath = row.AdbPath
    };
}
