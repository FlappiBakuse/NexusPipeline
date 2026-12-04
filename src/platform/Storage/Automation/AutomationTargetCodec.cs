using System.Collections.Immutable;
using NexusPipeline.Core.Automation;
using NexusPipeline.Extensibility.Protocol;
using Target = NexusPipeline.Core.Automation.AutomationTarget;
using WireTarget = NexusPipeline.Platform.Serialization.Protocol.AutomationTarget;

namespace NexusPipeline.Platform.Storage.Automation;

internal static class AutomationTargetCodec
{
    internal static Target? FromWire(WireTarget? value) => value is null ? null : new(
        value.Kind switch { "pc" => AutomationTargetKind.Pc, "android" => AutomationTargetKind.Android, _ => throw Invalid() },
        value.LaunchByHost, checked((int)value.WaitSeconds), value.ForceCloseAtEnd,
        value.Pc is not { } pc ? null : new(Path(pc.LaunchExecutable), pc.Arguments.ToImmutableArray(), Path(pc.ReadyExecutable),
            pc.ReadinessMode switch { "process" => AutomationPcReadiness.Process, "visibleWindow" => AutomationPcReadiness.VisibleWindow, _ => throw Invalid() }),
        value.Android is not { } android ? null : new(
            android.Driver switch { "genericAdb" => AutomationAndroidDriver.GenericAdb, "mumu" => AutomationAndroidDriver.Mumu, _ => throw Invalid() },
            Path(android.Tool), android.Endpoint, android.Package, android.StartArguments.ToImmutableArray())
        {
            ScreenshotTool = android.ScreenshotTool is { } screenshot ? Path(screenshot) : null,
            Emulator = android.Emulator is not { } emulator ? null : new(emulator.Vendor,
                Guid.ParseExact(emulator.RootId, "D"), emulator.TargetId, emulator.Generation, emulator.ExtensionId, emulator.ProviderId)
        });

    internal static WireTarget? ToWire(Target? value) => value is null ? null : new()
    {
        Kind = value.Kind switch { AutomationTargetKind.Pc => "pc", AutomationTargetKind.Android => "android", _ => throw Invalid() },
        LaunchByHost = value.LaunchByHost, WaitSeconds = value.WaitSeconds, ForceCloseAtEnd = value.ForceCloseAtEnd,
        Pc = value.Pc is not { } pc ? null : new()
        {
            LaunchExecutable = Path(pc.LaunchExecutable), Arguments = pc.Arguments, ReadyExecutable = Path(pc.ReadyExecutable),
            ReadinessMode = pc.ReadinessMode switch { AutomationPcReadiness.Process => "process", AutomationPcReadiness.VisibleWindow => "visibleWindow", _ => throw Invalid() }
        },
        Android = value.Android is not { } android ? null : new()
        {
            Driver = android.Driver switch { AutomationAndroidDriver.GenericAdb => "genericAdb", AutomationAndroidDriver.Mumu => "mumu", _ => throw Invalid() },
            Tool = Path(android.Tool), Endpoint = android.Endpoint, Package = android.Package, StartArguments = android.StartArguments,
            ScreenshotTool = android.ScreenshotTool is { } screenshot ? Path(screenshot) : null,
            Emulator = android.Emulator is not { } emulator ? null : new()
            { Vendor = emulator.Vendor, RootId = emulator.RootId.ToString("D"), TargetId = emulator.TargetId, Generation = emulator.Generation,
                ExtensionId = emulator.ExtensionId, ProviderId = emulator.ProviderId }
        }
    };

    private static AutomationPath Path(AutomationPathsPortablePath value) => new(Guid.ParseExact(value.RootId, "D"), value.Relative);
    private static AutomationPathsPortablePath Path(AutomationPath value) => new() { RootId = value.RootId.ToString("D"), Relative = value.RelativePath };
    private static IOException Invalid() => new("automation_target_persisted_invalid");
}
