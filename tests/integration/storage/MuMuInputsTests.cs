using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using Xunit;
using Target = NexusPipeline.Core.Automation.AutomationTarget;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class MuMuInputsTests
{
    [Theory(DisplayName = "The Saved Mu Mu Definition And Public Bundle Round Trip The Explicit Pairing Without Starting Either Tool")]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTripsPairing(bool configured)
    {
        using var fixture = new MuMuDiscoveryFixture();
        var (root, target) = Definition(fixture, configured);
        var source = fixture.Base.Source; var catalog = source.Definitions.Read();
        var changes = new AutomationChanges(catalog.Revision, [root],
            [catalog.Scripts.Single(script => script.Id == source.ScriptId) with { Target = target }], [], [], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "mumu-paired-input", changes),
            changes, PlanBuilderFixture.CreatedAt);
        var saved = new AutomationDefinitionStore(source.Database).Read().Scripts.Single(script => script.Id == source.ScriptId).Target!;
        Assert.Equal(target.Android!.ScreenshotTool, saved.Android!.ScreenshotTool);
        var wire = AutomationTargetCodec.ToWire(saved)!;
        using var valid = new ContractReader().Read(JsonSerializer.SerializeToUtf8Bytes(wire), "automation-target.schema.json");
        Assert.Equal(saved.Android.ScreenshotTool, AutomationTargetCodec.FromWire(wire)!.Android!.ScreenshotTool);
        using var scripts = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(new RuntimeLayout(source.Instance).Config, "scripts.json")));
        var persisted = scripts.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == source.ScriptId)
            .GetProperty("target").GetProperty("android").GetProperty("screenshotTool");
        if (configured)
            Assert.Equal(saved.Android.ScreenshotTool!.RelativePath, persisted.GetProperty("relativePath").GetString());
        else
            Assert.Equal(JsonValueKind.Null, persisted.ValueKind);
        Assert.False(File.Exists(fixture.Marker + ".started"));
        var before = fixture.Base.Counts();
        Assert.Throws<IOException>(() => ExecutionTargetInputs.Capture(target,
            new Dictionary<Guid, AutomationRoot> { [root.Id] = root }, new(source.Instance, new()), source.Instance.InstanceId, null, null, null));
        Assert.Equal(before, fixture.Base.Counts());
        Assert.False(File.Exists(fixture.Marker + ".started"));
    }

    [Fact(DisplayName = "An Explicit Stopped Discovery Freezes And Holds Every Paired Image Asset And Rejects Source Rebinding")]
    public async Task FreezesDiscoveredAssets()
    {
        using var fixture = new MuMuDiscoveryFixture();
        var managerDirectory = Path.GetDirectoryName(fixture.Manager)!;
        var managerFiles = Directory.GetFiles(managerDirectory, "*", SearchOption.AllDirectories)
            .Where(path => path != Path.Combine(managerDirectory, "mumu-discovery-fixture.json")).ToArray();
        using var discovery = fixture.Prepare();
        await discovery.DiscoverAsync(TimeSpan.FromSeconds(15), default);
        var (root, definition) = Definition(fixture, configured: true);
        var source = fixture.Base.Source;
        var frozen = ExecutionTargetInputs.Capture(definition, new Dictionary<Guid, AutomationRoot> { [root.Id] = root },
            new(source.Instance, new()), source.Instance.InstanceId, discovery, null, null)!;
        var paired = Assert.IsType<ExecutionValuesInterpreterImage>(frozen.Android!.ScreenshotTool);
        Assert.NotEqual(fixture.Manager, paired.Path); Assert.NotEmpty(paired.RuntimeFiles);
        Assert.NotEqual(PhysicalObjectIdentity.Read(fixture.Manager), PhysicalObjectIdentity.Read(paired.Path));
        Assert.Equal(frozen.Android.Tool.Sha256, paired.Sha256);
        var physical = PhysicalObjectIdentity.Read(root.Path);
        var rootBinding = new ExecutionPlanRootBindingsItem { RootId = root.Id.ToString("D"), Path = root.Path,
            Identity = new() { VolumeSerial = physical.VolumeSerial, FileId = physical.FileId } };
        var roots = new Dictionary<string, ExecutionPlanRootBindingsItem> { [rootBinding.RootId] = rootBinding };
        ExecutionTargetInputs.Require(frozen, AutomationTargetCodec.ToWire(definition), roots);
        Assert.Throws<IOException>(() => ExecutionTargetInputs.Require(
            frozen with { Android = frozen.Android with { ScreenshotTool = null } }, AutomationTargetCodec.ToWire(definition), roots));
        using var draft = source.Prepare(new BindingTarget(source.OtherBinding));
        var original = Assert.IsType<FrozenExecutionPlan>(draft.ReadPlan()).ReadWire();
        var plan = original with { Steps = [original.Steps.Single() with { Target = frozen }],
            RootBindings = original.RootBindings.Append(rootBinding).ToArray() };
        plan = plan with { PhysicalClaims = ExecutionPlanResources.Capture(plan) };
        var claims = ExecutionPlanResources.Claims(plan);
        var pairedDirectory = Path.GetDirectoryName(paired.Path)!;
        var expectedPaths = managerFiles.Concat(managerFiles.Select(path => Path.Combine(pairedDirectory,
            Path.GetRelativePath(managerDirectory, path)))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actualPaths = ExecutionTargetInputs.Files(plan.Steps.Single()).Select(file => file.Path).ToArray();
        Assert.Equal(expectedPaths.Count, actualPaths.Length);
        Assert.True(expectedPaths.SetEquals(actualPaths));
        var name = Path.GetFileNameWithoutExtension(fixture.Manager);
        var runtimeNames = new[] { name + ".dll", name + ".runtimeconfig.json", name + ".deps.json", "Microsoft.Windows.SDK.NET.dll" };
        Assert.All(runtimeNames, artifact => Assert.Contains(Path.Combine(managerDirectory, artifact), expectedPaths));
        foreach (var assetPath in expectedPaths)
            Assert.All(PhysicalResourceAdmission.Read(assetPath, ResourceClaimMode.Reference, true), claim => Assert.Contains(claim, claims));
        discovery.Dispose();
        var held = new List<IDisposable>();
        try
        {
            PlanInputLease.Acquire(plan, held);
            foreach (var file in expectedPaths)
                Assert.ThrowsAny<IOException>(() => new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        }
        finally { for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose(); }
        var runtime = paired.RuntimeFiles.First(file => file.RelativePath.EndsWith(".runtimeconfig.json", StringComparison.Ordinal));
        var path = Path.Combine(Path.GetDirectoryName(paired.Path)!, runtime.RelativePath);
        var originalManagerRuntime = Path.Combine(Path.GetDirectoryName(fixture.Manager)!, runtime.RelativePath);
        Assert.NotEqual(originalManagerRuntime, path);
        var managerBytes = File.ReadAllBytes(originalManagerRuntime);
        File.WriteAllText(path, "changed-paired-runtime");
        held.Clear();
        try { Assert.ThrowsAny<IOException>(() => PlanInputLease.Acquire(plan, held)); }
        finally { for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose(); }
        Assert.Equal("changed-paired-runtime", File.ReadAllText(path));
        Assert.Equal(managerBytes, File.ReadAllBytes(originalManagerRuntime));
        var mapping = frozen.Android.Mapping!.InfoEvidence;
        var actual = ExecutionTargetInputs.MappingReferences(plan, new(source.Instance, new()), verifyContent: true);
        var plans = actual.Where(reference => reference.RelativePath.StartsWith("blobs/plans/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, plans.Length);
        var artifact = new BlobReference(mapping.RelativePath, mapping.SizeBytes, mapping.Sha256);
        Assert.Contains(artifact, plans);
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source.Instance.RuntimeRoot, artifact.RelativePath)));
        Assert.Equal(Assert.Single(plans, reference => reference != artifact).Sha256,
            document.RootElement.GetProperty("start").GetProperty("sha256").GetString());
        var output = actual.Except(plans).Select(reference =>
            File.ReadAllText(Path.Combine(source.Instance.RuntimeRoot, reference.RelativePath))).ToArray();
        var port = new Uri("http://" + frozen.Android.Endpoint).Port;
        Assert.Equal(new[] { "{\"3\":{\"adb_port\":" + port + "}}", "readonly-info\n" }, output.OrderDescending(StringComparer.Ordinal));
    }

    [Fact(DisplayName = "Both Public Schemas Reject A Paired Tool On Generic Adb Without Changing The Original Definitions")]
    public async Task RejectsGenericPairing()
    {
        using var fixture = new MuMuDiscoveryFixture();
        using var discovery = fixture.Prepare();
        await discovery.DiscoverAsync(TimeSpan.FromSeconds(15), default);
        var (root, definition) = Definition(fixture, configured: true);
        var wire = AutomationTargetCodec.ToWire(definition)!;
        wire = wire with { Android = wire.Android! with { Driver = "genericAdb" } };
        var reader = new ContractReader();
        Assert.Throws<JsonException>(() => reader.Read(JsonSerializer.SerializeToUtf8Bytes(wire), "automation-target.schema.json"));
        var source = fixture.Base.Source;
        var frozen = ExecutionTargetInputs.Capture(definition, new Dictionary<Guid, AutomationRoot> { [root.Id] = root },
            new(source.Instance, new()), source.Instance.InstanceId, discovery, null, null)!;
        frozen = frozen with { Android = frozen.Android! with { Driver = "genericAdb", Mapping = null } };
        Assert.Throws<JsonException>(() => reader.Read(JsonSerializer.SerializeToUtf8Bytes(frozen), "execution-target.schema.json"));
        Assert.NotNull(definition.Android!.ScreenshotTool);
    }

    private static (AutomationRoot Root, Target Target) Definition(MuMuDiscoveryFixture fixture, bool configured)
    {
        var root = new AutomationRoot(Guid.NewGuid(), 0, "Explicit paired tool", AutomationRootKind.External, Path.GetDirectoryName(fixture.Manager)!);
        string? screenshot = null;
        if (configured)
        {
            var image = ExecutionHookImages.Capture(fixture.Manager, runtime: true, inputs: null);
            var directory = Path.Combine(root.Path, "paired screenshot 独立");
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, Path.GetFileName(fixture.Manager));
            File.Copy(fixture.Manager, target);
            foreach (var runtime in image.RuntimeFiles)
            {
                var destination = Path.Combine(directory, runtime.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(root.Path, runtime.RelativePath), destination);
            }
            screenshot = "paired screenshot 独立/" + Path.GetFileName(fixture.Manager);
        }
        var android = new AutomationAndroidTarget(AutomationAndroidDriver.Mumu, new(root.Id, Path.GetFileName(fixture.Manager)),
            "127.0.0.1:16384", "com.nexus.fixture", ["-n", "com.nexus.fixture/.Main"])
        { ScreenshotTool = screenshot is null ? null : new(root.Id, screenshot) };
        return (root, new(AutomationTargetKind.Android, true, 15, false, null, android));
    }
}
