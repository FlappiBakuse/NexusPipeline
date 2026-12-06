using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class AndroidAuthorityTests
{
    [Fact(DisplayName = "An Already Started BlueStacks Desktop Allows ADB App Control But Rejects Device Power Even With Frozen Commands")]
    public void RejectsBlueStacksDevicePower()
    {
        const string endpoint = "127.0.0.1:6610", package = "test.game", provider = "devices", extension = "emulator-support";
        var digest = new string('a', 64);
        var physical = new ExecutionValuesPhysicalIdentity { VolumeSerial = "00000001", FileId = new string('b', 32) };
        var tool = new ExecutionValuesInterpreterImage { Path = @"C:\BlueStacks_polar\HD-Adb.exe", SizeBytes = 1, Sha256 = digest,
            Identity = physical, ParentIdentity = physical, RuntimeFiles = [] };
        var target = new ExecutionTargetAndroid { Driver = "genericAdb", Endpoint = endpoint, Tool = tool, Package = package,
            StartArguments = ["-p", package], Emulator = new() {
                Selection = new() { Vendor = "bluestacks", EmulatorInstanceId = Guid.NewGuid().ToString("D"), TargetId = digest, Generation = digest,
                    ExtensionId = extension, ProviderId = provider },
                ExtensionId = extension, ProviderId = provider, InstalledRevision = 1, PackageSha256 = digest,
                ActivationId = Guid.NewGuid().ToString("D"), InstallationId = "install:" + digest,
                InstanceDirectory = @"C:\guest\Baklava64_u1", InstancePhysicalId = physical, Control = tool,
                Launch = new() { Arguments = ["--instance", "Baklava64_u1"], Detached = true },
                Quit = new() { Arguments = ["--quit"], Detached = false },
                AdbServerPort = 56000,
                SourceEvidence = new() { RelativePath = "plan/fixture.json", Sha256 = digest, SizeBytes = 1 }
            } };
        Assert.Equal((AndroidCommandPurpose.Startup, ExecutionAndroidAction.Connect), AndroidControlSequence.Next(target, [])!.Value);
        Assert.Equal(new[] { "-H", "127.0.0.1", "-P", "56000", "connect", endpoint },
            ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.Connect).Arguments.ToArray());
        Assert.Equal(new[] { "-H", "127.0.0.1", "-P", "56000", "-s", endpoint, "shell", "am", "force-stop", package },
            ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.StopApplication).Arguments.ToArray());
        Assert.Equal(new[] { "-H", "127.0.0.1", "-P", "56000", "-s", endpoint, "exec-out", "screencap", "-p" },
            ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.Screenshot).Arguments.ToArray());
        foreach (var action in new[] { ExecutionAndroidAction.LaunchDevice, ExecutionAndroidAction.Shutdown, ExecutionAndroidAction.OfflineProbe })
            Assert.Equal("execution_emulator_power_control_unavailable", Assert.Throws<IOException>(() => ExecutionAndroidCommands.DeriveFrozen(target, action)).Message);
        var emulator = Assert.IsType<EmulatorTargetFrozen>(target.Emulator);
        var attached = target with { Emulator = emulator with { Launch = null, Quit = null } };
        Assert.Equal((AndroidCommandPurpose.Startup, ExecutionAndroidAction.Connect), AndroidControlSequence.Next(attached, [])!.Value);
        Assert.Equal("execution_emulator_power_control_unavailable", Assert.Throws<IOException>(() => ExecutionAndroidCommands.DeriveFrozen(
            attached, ExecutionAndroidAction.Shutdown)).Message);
        foreach (var refused in new int?[] { null, 5037 })
        {
            var invalidTransport = target with { Emulator = emulator with { AdbServerPort = refused } };
            Assert.Equal("execution_emulator_adb_server_unbound", Assert.Throws<IOException>(() => ExecutionAndroidCommands.DeriveFrozen(
                invalidTransport, ExecutionAndroidAction.Connect)).Message);
            Assert.Equal("execution_emulator_power_control_unavailable", Assert.Throws<IOException>(() => ExecutionAndroidCommands.DeriveFrozen(
                invalidTransport, ExecutionAndroidAction.LaunchDevice)).Message);
        }
        var ld = target with { Emulator = emulator with { Selection = emulator.Selection with { Vendor = "ldplayer" } } };
        Assert.Equal((AndroidCommandPurpose.InitialReadiness, ExecutionAndroidAction.DeviceState), AndroidControlSequence.Next(ld, [])!.Value);
        Assert.Equal(new[] { "--instance", "Baklava64_u1" }, ExecutionAndroidCommands.DeriveFrozen(ld, ExecutionAndroidAction.LaunchDevice).Arguments.ToArray());
    }

    [Fact(DisplayName = "A Disposed Actual Preparation Cannot Issue Any Command Store Or Root")]
    public void RejectsDisposedPreparation()
    {
        var fixture = new AndroidRuntimeFixture();
        using var accepted = fixture.Base.Take(fixture.Accepted.Acceptance.OperationId);
        try
        {
            accepted.Prepared.Dispose();
            Assert.Throws<ObjectDisposedException>(() => AndroidControlStore.ForAccepted(fixture.Source.Instance,
                fixture.Source.Database, new(), fixture.Source.Lease, fixture.Base.Resources, accepted,
                "binding-" + fixture.Source.BindingA.ToString("D"), null));
            Assert.Equal(0, fixture.Base.Count("execution_target_command_jobs"));
            Assert.Equal(0, fixture.Base.Count("execution_target_job_roots"));
            Assert.False(Directory.Exists(Path.Combine(fixture.Directory, "observed")));
        }
        finally { fixture.Dispose(); }
    }

    [Fact(DisplayName = "Caller Constructed Copies Of A Real Command Cannot Acquire Its Issued Native Or Collection Authority")]
    public async Task RejectsCopiedAuthority()
    {
        var fixture = new AndroidRuntimeFixture(forceClose: false);
        await fixture.ExecuteAsync(async () =>
        {
            var accepted = fixture.Base.Take(fixture.Accepted.Acceptance.OperationId);
            using var session = new AttemptRuntimeSession(fixture.Source.Instance, fixture.Source.Database, new(),
                fixture.Source.Lease, fixture.Base.Resources, fixture.Base.Index, accepted, null, null, null, null, null, null);
            session.PrepareConfigurationGroups(); var stepId = Assert.Single(session.StepIds);
            session.PrepareNextStep(stepId); session.EnterEffect(stepId);
            var total = accepted.Prepared.Total.Plan.ReadWire();
            using var store = AndroidControlStore.ForAccepted(fixture.Source.Instance, fixture.Source.Database, new(),
                fixture.Source.Lease, fixture.Base.Resources, accepted, stepId, null);
            var raw = new BindingRawAllowance(AndroidControlCapacity.MaximumBindingRawBytes, 0);
            using var command = new AndroidControlProcess(store, raw,
                new(AndroidControlCapacity.Derive(Assert.Single(total.Steps))));
            command.Register(0, AndroidCommandPurpose.Startup, ExecutionAndroidAction.Connect, null);
            using var foreign = new OwnedWorkerJob();
            var invoked = false;
            var invented = new PreparedAndroidAuthority(store, foreign, command.Request);
            var authorityFailure = Record.Exception(() => invented.Use(foreign, _ => { invoked = true; return true; }));
            var collected = await command.CollectAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            var copiedObservation = new PreparedAndroidObservation(command, collected.Observation.Document with { });
            var observationFailure = Record.Exception(() => copiedObservation.Use(_ => { invoked = true; return true; }));
            var copiedCollection = new PreparedAndroidCollection(command, collected.Observation, collected.Inventory);
            var collectionFailure = Record.Exception(() => copiedCollection.Use((_, _) => { invoked = true; return true; }));
            fixture.Cancel(); session.FreezeDispatch(ExecutionStopReason.Cancelled);
            await session.CollectStepAsync(stepId);
            store.RecordCollected(collected); store.RecordObserved(collected.Observation);
            store.PublishStartup(TargetExecutionOutcome.StoppedByRequest, DispatchIntentCodec.Reason);
            store.PublishCollected(new(TargetCleanupOutcome.NotRequired, "execution_android_cleanup_not_required"));
            command.Dispose(); store.Dispose();
            session.CloseUndispatched(); session.MarkApplied();
            await session.RestoreRemainingAsync(ExecutionStopReason.Cancelled);
            var receipt = session.Commit(ExecutionStopReason.Cancelled);
            Assert.Equal(LifecycleOutcome.Cancelled, receipt.Facts.Lifecycle);
            Assert.Equal(EngineOutcome.NotStarted, receipt.Facts.Engine);
            Assert.IsType<IOException>(authorityFailure); Assert.IsType<IOException>(observationFailure); Assert.IsType<IOException>(collectionFailure);
            Assert.False(invoked); Assert.Equal(0U, foreign.GetAccounting().TotalProcesses);
            Assert.Equal(0, fixture.Base.Count("execution_target_job_roots"));
            Assert.False(Directory.Exists(Path.Combine(fixture.Directory, "observed")));
        });
    }
}
