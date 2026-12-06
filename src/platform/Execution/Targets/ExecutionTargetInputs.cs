using NexusPipeline.Core.Automation;
using NexusPipeline.Extensibility.Protocol;
using WireTarget = NexusPipeline.Platform.Serialization.Protocol.ExecutionTarget;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Emulation;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionTargetInputs
{
    internal static WireTarget? Capture(NexusPipeline.Core.Automation.AutomationTarget? target, IReadOnlyDictionary<Guid, AutomationRoot> roots,
        EmulatorPlanSource? emulator, PlanInputLease? inputs)
    {
        if (target is null) return null;
        using var temporary = inputs is null ? new PlanInputLease() : null;
        var lease = inputs ?? temporary!;
        AutomationTargetPolicy.Validate(target, roots.Keys.ToHashSet());
        string Resolve(AutomationPath path) => PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(roots[path.RootId].Path, path.RelativePath));
        if (target.Pc is { } pc)
        {
            var launch = ExecutionLaunchInputs.PcLaunch(Resolve(pc.LaunchExecutable), pc.Arguments);
            var ready = Resolve(pc.ReadyExecutable);
            if (!File.Exists(launch.SourcePath) || !File.Exists(launch.CommandPath) || !File.Exists(ready)) throw Invalid();
            return new()
            {
                Kind = "pc", LaunchByHost = target.LaunchByHost, WaitSeconds = target.WaitSeconds, ForceCloseAtEnd = target.ForceCloseAtEnd,
                Pc = new()
                {
                    Launch = launch, ReadyExecutable = ready,
                    ReadinessMode = pc.ReadinessMode == AutomationPcReadiness.Process ? "process" : "visibleWindow"
                }
            };
        }
        var android = target.Android ?? throw Invalid();
        if (emulator?.InstanceId != android.EmulatorInstanceId) throw Invalid();
        var package = string.IsNullOrEmpty(android.Package) ? null : android.Package;
        var arguments = StartArguments(package);
        _ = ExecutionAndroidCommands.Generic(emulator.Endpoint, package is not null && target.LaunchByHost ?
            ExecutionAndroidAction.StartApplication : ExecutionAndroidAction.DeviceState, arguments, package);
        var adb = ExecutionHookImages.Capture(emulator.AdbPath, runtime: true, lease);
        return new()
        {
            Kind = "android", LaunchByHost = target.LaunchByHost, WaitSeconds = android.WaitSeconds, ForceCloseAtEnd = target.ForceCloseAtEnd,
            Android = new()
            {
                Driver = "genericAdb", Tool = adb, Endpoint = emulator.Endpoint, EmulatorInstanceId = android.EmulatorInstanceId.ToString("D"),
                Package = package, StartArguments = arguments, Emulator = emulator.Target
            }
        };
    }

    private static string[] StartArguments(string? package) => package is null ? [] :
        ["-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER", "-p", package];

    internal static void Require(WireTarget? target, NexusPipeline.Platform.Serialization.Protocol.AutomationTarget? definition,
        IReadOnlyDictionary<string, ExecutionPlanRootBindingsItem> roots,
        IReadOnlyDictionary<string, EmulatorCatalogInstance> instances, IReadOnlyDictionary<string, EmulatorCatalogGroup> groups)
    {
        if (definition is null)
        {
            if (target is not null) throw Invalid();
            return;
        }
        if (target is null || target.Kind != definition.Kind || target.LaunchByHost != definition.LaunchByHost ||
            target.WaitSeconds != (definition.Android?.WaitSeconds ?? definition.WaitSeconds) || target.ForceCloseAtEnd != definition.ForceCloseAtEnd) throw Invalid();
        if (definition.Pc is { } pc)
        {
            if (target.Pc is not { } frozen || target.Android is not null || frozen.ReadinessMode != pc.ReadinessMode) throw Invalid();
            var source = ExecutionLaunchInputs.Resolve(pc.LaunchExecutable, roots);
            var expected = ExecutionLaunchInputs.PcLaunch(source, pc.Arguments);
            var launch = frozen.Launch;
            if (launch.LaunchKind != expected.LaunchKind || launch.SourcePath != expected.SourcePath ||
                launch.CommandPath != expected.CommandPath || launch.WorkingDirectory != expected.WorkingDirectory ||
                !launch.Arguments.SequenceEqual(expected.Arguments) || !launch.SourceArguments.SequenceEqual(expected.SourceArguments) ||
                frozen.ReadyExecutable != ExecutionLaunchInputs.Resolve(pc.ReadyExecutable, roots)) throw Invalid();
        }
        else if (definition.Android is { } android)
        {
            if (target.Android is not { } frozen || target.Pc is not null || frozen.Driver != "genericAdb" ||
                frozen.EmulatorInstanceId != android.EmulatorInstanceId || frozen.Mapping is not null || frozen.ScreenshotTool is not null ||
                frozen.Package != (string.IsNullOrEmpty(android.Package) ? null : android.Package) ||
                !frozen.StartArguments.SequenceEqual(StartArguments(frozen.Package)) ||
                !instances.TryGetValue(android.EmulatorInstanceId, out var instance) || !groups.TryGetValue(instance.GroupId, out var group)) throw Invalid();
            ExecutionLaunchInputs.RequireImage(frozen.Tool);
            var source = instance.Identification;
            if (source.Endpoint is not null && frozen.Endpoint != ExecutionAndroidCommands.Endpoint(source.Endpoint)) throw Invalid();
            if (group.Vendor == EmulatorCatalogPolicy.Vendor(EmulatorVendor.Adb))
            {
                if (frozen.Emulator is not null || source.AdbPath is not null &&
                    !StringComparer.OrdinalIgnoreCase.Equals(frozen.Tool.Path, PhysicalPathPolicy.NormalizeSyntax(source.AdbPath))) throw Invalid();
            }
            else if (frozen.Emulator is not { } vendor || vendor.Selection.EmulatorInstanceId != instance.Id ||
                vendor.Selection.Vendor != group.Vendor || vendor.Selection.TargetId != source.TargetId ||
                vendor.Selection.Generation != source.Generation || vendor.ExtensionId != source.ExtensionId || vendor.ProviderId != source.ProviderId)
                throw Invalid();
            _ = ExecutionAndroidCommands.Generic(frozen.Endpoint, frozen.Package is not null && target.LaunchByHost ?
                ExecutionAndroidAction.StartApplication : ExecutionAndroidAction.DeviceState, frozen.StartArguments, frozen.Package);
        }
        else throw Invalid();
    }

    internal static IEnumerable<ExecutionValuesInterpreterImage> Images(ExecutionPlanStep step)
    {
        if (step.Target?.Android is { } android) return new[] { android.Tool, android.ScreenshotTool, android.Emulator?.Control }.OfType<ExecutionValuesInterpreterImage>();
        return [];
    }

    internal static IEnumerable<(string Path, long Size, string Sha256, ExecutionValuesPhysicalIdentity Identity, ExecutionValuesPhysicalIdentity Parent)> Files(ExecutionPlanStep step)
    {
        foreach (var image in Images(step))
        {
            yield return (image.Path, image.SizeBytes, image.Sha256, image.Identity, image.ParentIdentity);
            foreach (var file in image.RuntimeFiles)
                yield return (Path.GetFullPath(Path.Combine(Path.GetDirectoryName(image.Path)!, file.RelativePath)),
                    file.SizeBytes, file.Sha256, file.Identity, file.ParentIdentity);
        }
    }

    internal static IReadOnlyList<BlobReference> MappingReferences(ExecutionPlan plan, RuntimePayloadStore blobs, bool verifyContent)
    {
        var result = new List<BlobReference>();
        foreach (var android in plan.Steps.Select(step => step.Target?.Android).OfType<ExecutionTargetAndroid>())
        {
            if (android.Emulator is { } emulator)
                result.AddRange(NexusPipeline.Platform.Emulation.EmulatorTargetProof.Require(emulator, android, blobs, verifyContent));
            if (android.Driver == "genericAdb")
            {
                if (android.Mapping is not null) throw Invalid();
                continue;
            }
            if (android.Driver != "mumu") throw Invalid();
            var mapping = android.Mapping ?? throw Invalid();
            var reference = new BlobReference(mapping.InfoEvidence.RelativePath, mapping.InfoEvidence.SizeBytes, mapping.InfoEvidence.Sha256);
            using var verified = MuMuDiscoveryEvidence.VerifiedMuMuDiscovery.Open(blobs, reference);
            if (verified.InstanceId.ToString("D") != plan.InstanceId || !verified.BindsMapping(android.Endpoint, android.Tool, mapping.Index) ||
                mapping.ManagerImageSha256 != android.Tool.Sha256 ||
                mapping.EndpointPort != new Uri("http://" + android.Endpoint).Port) throw Invalid();
            if (verifyContent)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                verified.RequireOutputMapping();
            }
            result.AddRange(verified.References());
        }
        return result.Distinct().ToArray();
    }

    private static IOException Invalid() => new("execution_target_source_unbound");
}
