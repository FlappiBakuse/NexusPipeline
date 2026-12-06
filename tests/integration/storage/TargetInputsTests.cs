using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using Xunit;
using WireTarget = NexusPipeline.Platform.Serialization.Protocol.ExecutionTarget;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class TargetInputsTests
{
    [Fact(DisplayName = "A PC Preview And Start Freeze The Executable Path Without Reading Or Holding The Image")]
    public void FreezesPcImagePath()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        const int size = 64 * 1024 * 1024;
        var path = Path.Combine(Path.GetDirectoryName(source.Image)!, "game.exe");
        using (var file = File.Create(path)) file.SetLength(size);
        var catalog = source.Definitions.Read();
        var script = catalog.Scripts.Single(item => item.Id == source.ScriptId);
        var image = new AutomationPath(script.RootId, Path.GetFileName(path));
        var target = new NexusPipeline.Core.Automation.AutomationTarget(AutomationTargetKind.Pc, false, 15, false,
            new(image, [], image, AutomationPcReadiness.Process), null);
        var changes = new AutomationChanges(catalog.Revision, [], [script with { Target = target }], [], [], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "pc-image-fixture", changes),
            changes, PlanBuilderFixture.CreatedAt);

        var request = source.Request(new BindingTarget(source.BindingA));
        var before = ReadBytes();
        using var draft = fixture.Service.DryRun(request, PlanBuilderFixture.CreatedAt);
        var read = ReadBytes() - before;
        var pc = Assert.Single(draft.ReadPlan()!.ReadWire().Steps).Target!.Pc!;
        Assert.Equal(pc.Launch.SourcePath, pc.ReadyExecutable);
        Assert.True(read < (ulong)size, $"Read {read} bytes while preparing the PC target.");
        using (var writable = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None)) writable.WriteByte(1);

        var operation = Guid.NewGuid();
        before = ReadBytes();
        var accepted = fixture.Service.Start(operation, "pc-image-fixture", request, PlanBuilderFixture.CreatedAt);
        read = ReadBytes() - before;
        Assert.True(accepted.Acceptance.IsNew);
        Assert.True(read < (ulong)size, $"Read {read} bytes while preparing the PC target.");
        using (var owner = fixture.Take(operation))
        {
            var ready = Assert.Single(owner.Prepared.Total.Plan.ReadWire().Steps).Target!.Pc!.ReadyExecutable;
            Assert.Equal(pc.ReadyExecutable, ready);
            using var writable = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
        }
        using var released = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
    }

    private static ulong ReadBytes()
    {
        if (!GetProcessIoCounters(new IntPtr(-1), out var counters)) throw new IOException("native_process_io_unavailable");
        return counters.ReadBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [Theory]
    [InlineData(null, "127.0.0.1:5555")]
    [InlineData("", "192.0.2.44:5555")]
    [InlineData("com.nexus.fixture", "192.0.2.44:5555")]
    public void AdmitsRegisteredAdb(string? package, string endpoint)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var catalog = source.Definitions.Read();
        var tool = Environment.GetEnvironmentVariable("NEXUS_ANDROID_TOOL_FIXTURE_EXE") ??
            Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        var (group, instance) = EmulatorRegistrationFixture.Adb(tool, endpoint);
        var script = catalog.Scripts.Single(value => value.Id == source.ScriptId) with
        {
            ConfigurationPaths = [], LogPaths = [],
            Target = new(AutomationTargetKind.Android, true, 0, true, null, new(instance.Id, 15, package))
        };
        var changes = new AutomationChanges(catalog.Revision, [], [script], [], [], [], [], [])
            { EmulatorGroups = [group], EmulatorInstances = [instance] };
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "adb-fixture", changes), changes, PlanBuilderFixture.CreatedAt);
        using var draft = fixture.Service.DryRun(source.Request(new BindingTarget(source.BindingA)), PlanBuilderFixture.CreatedAt);
        var plan = draft.ReadPlan();
        Assert.True(plan is not null, string.Join(", ", draft.Explanation.Items.Select(item => item.ReasonCode)));
        var target = Assert.Single(plan.ReadWire().Steps).Target!.Android!;
        Assert.Equal(instance.Id.ToString("D"), target.EmulatorInstanceId);
        Assert.Equal(endpoint, target.Endpoint);
        Assert.Equal(string.IsNullOrEmpty(package) ? null : package, target.Package);
        Assert.Equal(ExecutionAndroidAction.DeviceState, ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.DeviceState).Action);
        if (target.Package is null)
        {
            Assert.Throws<ArgumentException>(() => ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.StartApplication));
            Assert.Throws<ArgumentException>(() => ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.StopApplication));
        }
        else
        {
            Assert.Equal(package, ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.StartApplication).Arguments[^1]);
            Assert.Equal(package, ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.StopApplication).Arguments[^1]);
        }
    }
}
