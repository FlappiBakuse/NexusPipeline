using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Xml.Linq;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Emulation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Processes;
using Xunit;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class EmulatorRuntimeTests
{
    [Fact(DisplayName = "Three Bound Emulator Steps Share A Real Package Manifest And Still Reject Another Provider Id")]
    public void UsesSharedFrozenManifest()
    {
        using var fixture = new EmulatorRuntimeFixture(close: false);
        var source = fixture.Runtime.Source;
        var saved = source.Definitions.Read();
        var bindings = saved.Bindings.Where(value => value.ScriptId == source.ScriptId)
            .Select(value => value with { IsEnabled = true }).ToImmutableArray();
        Assert.Equal(3, bindings.Length);
        var script = saved.Scripts.Single(value => value.Id == source.ScriptId);
        var edits = new AutomationChanges(saved.Revision, [],
            [script with { Target = script.Target! with { LaunchByHost = false, WaitSeconds = 0 } }], [], bindings,
            [saved.Queues.Single() with { ScriptIds = [source.ScriptId], CompletionAction = AutomationCompletionAction.None }], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "emulator-shared-manifest", edits), edits, DateTimeOffset.UtcNow);
        var request = source.Request(new QueueTarget(source.QueueId));
        using var draft = fixture.Admission.DryRun(request, DateTimeOffset.UtcNow);
        Assert.True(draft.ReadPlan() is not null, draft.Explanation.ReasonCode + ": " + string.Join(", ", draft.Explanation.Items.Select(item => item.Source.Ordinal + ":" + item.ReasonCode)));
        var preview = Assert.IsType<FrozenExecutionPlan>(draft.ReadPlan()).ReadWire();
        Assert.Equal(3, preview.Steps.Count);
        Assert.All(preview.Steps, step => Assert.NotNull(step.Target?.Android?.Emulator));
        var operation = Guid.NewGuid();
        _ = fixture.Admission.Start(operation, "emulator-shared-manifest", request, DateTimeOffset.UtcNow);
        using var accepted = fixture.Runtime.Base.Take(operation);
        var contracts = new ContractReader();
        var blobs = new RuntimePayloadStore(source.Instance, contracts);
        var codec = new ExecutionPlanCodec(source.Instance, contracts, blobs);
        var actual = codec.Read(accepted.Prepared.Total.Reference).ReadWire();
        Assert.Equal(preview.Steps.Select(step => step.BindingId), actual.Steps.Select(step => step.BindingId));
        var proof = actual.Steps.Select(step => step.Target!.Android!)
            .Select(android => EmulatorTargetProof.Read(android.Emulator!, android, blobs)).ToArray();
        Assert.Single(proof.Select(value => value.Manifest).Distinct());
        var last = actual.Steps[^1];
        var changed = EmulatorTargetProof.Freeze(proof[^1] with { ProviderId = "unknown",
            Selection = proof[^1].Selection with { ProviderId = "unknown" } }, blobs);
        var rejectedStep = last with { Target = last.Target! with { Android = last.Target.Android! with { Emulator = changed } } };
        var invalid = actual with { Steps = [actual.Steps[0], actual.Steps[1], rejectedStep] };
        Assert.Equal("execution_target_source_unbound", Assert.Throws<IOException>(() => codec.Freeze(invalid).Dispose()).Message);
        var held = new List<IDisposable>();
        try
        {
            Assert.Equal("emulator_manifest_unbound", Assert.Throws<IOException>(() => EmulatorPlanBinding.Require(invalid, blobs, contracts, held)).Message);
        }
        finally { foreach (var item in held) item.Dispose(); }

        Assert.False(File.Exists(Path.Combine(fixture.Runtime.Directory, "fixture-vm.json")));
    }

    [Fact(DisplayName = "The Original Emulator Provider Selects A Physical LDPlayer Instance And Actual Host Commands Launch Capture And Shut It Down")]
    public async Task RunsVendorStage()
    {
        using var fixture = new EmulatorRuntimeFixture();
        fixture.Device(node => node["bootPolls"] = 3);
        _ = fixture.Start(); var receipt = await fixture.Runtime.RunAsync();
        Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle); Assert.Equal(BusinessOutcome.Succeeded, receipt.Facts.Business);
        var state = fixture.State; var reader = new AndroidControlEvidence(fixture.Runtime.Source.Instance, fixture.Runtime.Source.Database, new(), null);
        var registrations = AndroidControlCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256);
        var launch = Assert.Single(registrations, value => value.Action == ExecutionAndroidAction.LaunchDevice);
        var intent = Assert.Single(AndroidCollectedCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
        var collected = reader.Read<AndroidCollectedDocument>(intent.Artifact);
        Assert.Equal(TargetCleanupVerification.DeviceOffline, collected.Cleanup.Verification);
        var launchCollection = reader.Collection(state, launch, collected.Commands.Single(value => value.Binding == launch.Binding).Collection, true);
        var native = reader.Observation(state, launch, launchCollection.Observation, true);
        Assert.Null(launchCollection.Retention); Assert.Equal(0U, launchCollection.Inventory.ActiveProcesses);
        Assert.NotEmpty(launchCollection.Inventory.AllFamily);
        Assert.Equal(AndroidResponseCompletion.NaturalRootExitAndEofBeforeStop, native.Completion);
        var capture = Assert.Single(ExecutionCaptureCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
        Assert.NotNull(capture.Result);
        new AndroidControlEvidence(fixture.Runtime.Source.Instance, fixture.Runtime.Source.Database, new(), null)
            .RequireStopped(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256, launch.Binding.StepId);
    }

    [Fact(DisplayName = "An LDPlayer Launch Job Transfers Its Living Family After Main Collection Without Terminating The Retained VM")]
    public async Task RetainsOwnedVm()
    {
        using var fixture = new EmulatorRuntimeFixture(close: false, mainWait: true);
        fixture.Start(); var running = fixture.Runtime.Consumer.RunNextAsync(default);
        try
        {
            await fixture.Runtime.MainReadyAsync();
            Assert.False(running.IsCompleted);
            File.WriteAllText(fixture.Runtime.Marker + ".main.release", "release");
            var receipt = Assert.IsType<AttemptReceipt>(await running.WaitAsync(TimeSpan.FromSeconds(90)));
            Assert.Equal(BusinessOutcome.Succeeded, receipt.Facts.Business);
            var state = fixture.State; var reader = new AndroidControlEvidence(fixture.Runtime.Source.Instance, fixture.Runtime.Source.Database, new(), null);
            var launch = Assert.Single(AndroidControlCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256), value => value.Action == ExecutionAndroidAction.LaunchDevice);
            var result = reader.Read<AndroidCollectedDocument>(Assert.Single(AndroidCollectedCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256)).Artifact);
            var collection = reader.Collection(state, launch, result.Commands.Single(value => value.Binding == launch.Binding).Collection, true);
            Assert.NotNull(collection.Retention); Assert.True(collection.Inventory.ActiveProcesses > 0); Assert.Equal(0U, collection.Inventory.LimitFlags);
            Assert.All(collection.Inventory.LivingFamily, process => Assert.Equal(WriterState.Running, WriterStopEvidence.ObserveProcess(process)));
            reader.RequireStopped(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256, launch.Binding.StepId);
        }
        finally { File.WriteAllText(fixture.Runtime.Marker + ".main.release", "release"); await running.WaitAsync(TimeSpan.FromSeconds(90)); }
    }

    [Fact(DisplayName = "Cancellation Stops The Actual Hanging Readonly Vendor Enumeration Family Before Any VM Launch And Preserves The Existing Unverified Refusal Path")]
    public async Task CancelsSourceRead()
    {
        using var fixture = new EmulatorRuntimeFixture(close: false);
        var source = fixture.Runtime.Source; var catalog = source.Definitions.Read(); var script = catalog.Scripts.Single(value => value.Id == source.ScriptId);
        var changes = new NexusPipeline.Core.Automation.AutomationChanges(catalog.Revision, [],
            [script with { Limits = script.Limits with { TotalTimeoutSeconds = 0 } }], [], [], [], [], []);
        source.Definitions.Commit(NexusPipeline.Platform.Automation.AutomationDefinitionStore.Identity(Guid.NewGuid(), "emulator-fixture", changes), changes, DateTimeOffset.UtcNow);
        fixture.Start(); File.WriteAllText(Path.Combine(fixture.Runtime.Directory, "fixture-enumeration-delay"), fixture.Runtime.Nonce);
        var running = fixture.Runtime.Consumer.RunNextAsync(default);
        var marker = Path.Combine(fixture.Runtime.Directory, "fixture-enumeration-wait.json");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!File.Exists(marker)) { if (running.IsCompleted) await running; await Task.Delay(20, deadline.Token); }
            fixture.Cancel();
            var receipt = Assert.IsType<AttemptReceipt>(await running.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal(LifecycleOutcome.Cancelled, receipt.Facts.Lifecycle);
            Assert.False(File.Exists(Path.Combine(fixture.Runtime.Directory, "fixture-vm.json")));
            using var saved = JsonDocument.Parse(File.ReadAllBytes(marker));
            Assert.Equal(fixture.Runtime.Nonce, saved.RootElement.GetProperty("nonce").GetString());
            var control = Assert.Single(fixture.State.Total.Steps).Target!.Android!.Emulator!.Control;
            Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(new(saved.RootElement.GetProperty("processId").GetInt32(),
                saved.RootElement.GetProperty("createdAt").GetDateTime(), control.Path, control.Sha256, "", false)));
        }
        finally { if (!running.IsCompleted) fixture.Cancel(); await running.WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact(DisplayName = "A Published Emulator Provider Checks A Disabled Preference During The Same Discovery")]
    public async Task RejectsDisabledDuringDiscovery()
    {
        using var fixture = new EmulatorRuntimeFixture();
        var source = fixture.Runtime.Source;
        var catalog = source.Definitions.Read();
        var root = catalog.Roots.Single(value => value.Path == fixture.Runtime.Directory);
        var checks = 0;
        var error = await Assert.ThrowsAsync<IOException>(() => fixture.Emulators.DiscoverAsync(
            catalog.Revision, [root.Id], () =>
            {
                if (Interlocked.Increment(ref checks) != 2) return;
                using var settingsLease = Assert.IsType<ResourceOperationLease>(fixture.Runtime.Base.Resources.TryAcquire(Guid.NewGuid(),
                    [new("settings:host", ResourceClaimMode.Mutation)]).Lease);
                var store = source.Settings;
                var before = store.Read();
                var change = new HostSettingsChange(before.Revision, before.Values with
                {
                    Extensions = [.. before.Values.Extensions.Select(item => item.ExtensionId == "emulator-support"
                        ? item with { Enabled = false } : item)]
                });
                store.Commit(HostSettingsStore.Identity(settingsLease.OperationId, "emulator-fixture", change), change, DateTimeOffset.UtcNow);
            }, default).AsTask());
        Assert.Equal("emulator_extension_disabled", error.Message);
        Assert.True(checks >= 2);
        Assert.Contains(source.Settings.Read().Values.Extensions, item => item.ExtensionId == "emulator-support" && !item.Enabled);
        Assert.Contains(fixture.Installed.Activator.Emulators.List(), owner => owner.ExtensionId == "emulator-support");
        Assert.False(File.Exists(Path.Combine(fixture.Runtime.Directory, "fixture-vm.json")));
    }

    [Fact(DisplayName = "Discovering A Live Vendor Rejects New Members In The Already Held Installed Package")]
    public async Task RejectsChangedPackageNamespaceDuringDiscovery()
    {
        using var fixture = new EmulatorRuntimeFixture();
        var source = fixture.Runtime.Source;
        var catalog = source.Definitions.Read();
        var root = catalog.Roots.Single(value => value.Path == fixture.Runtime.Directory);
        var installed = new NexusPipeline.Platform.Extensions.ExtensionInstallations(source.Database, new(), fixture.Installed.Roots)
            .ReadCurrent("emulator-support")!;
        var extra = Path.Combine(fixture.Installed.Target, "fixture-extra-unlisted.txt");
        var checks = 0;
        try
        {
            var error = await Assert.ThrowsAsync<IOException>(() => fixture.Emulators.DiscoverAsync(
                catalog.Revision, [root.Id], () =>
                {
                    if (Interlocked.Increment(ref checks) == 2) File.WriteAllText(extra, "unexpected member");
                }, default).AsTask());
            Assert.StartsWith("file_tree_lease_", error.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(extra));
            Assert.False(File.Exists(Path.Combine(fixture.Runtime.Directory, "fixture-vm.json")));
        }
        finally { File.Delete(extra); }
    }

    [Fact(DisplayName = "A Recreated LDPlayer VM Directory Or A Port Outside Its Vendor Mapping Is Refused")]
    public void RequiresPhysicalGeneration()
    {
        using var fixture = new EmulatorRuntimeFixture();
        var source = fixture.Runtime.Source; var script = source.Definitions.Read().Scripts.Single(value => value.Id == source.ScriptId);
        var captured = fixture.Emulators.Capture(script, fixture.Managed, EmulatorVendor.LdPlayer);
        fixture.Emulators.RequireRuntime(new() { Driver = "genericAdb", Tool = ExecutionHookImages.Capture(fixture.Adb, true, null),
            Endpoint = fixture.Selected.Identification.Endpoint!, Package = AndroidRuntimeFixture.Package, StartArguments = [], Emulator = captured.Target }, source.ScriptId);
        Directory.Move(fixture.VmDirectory, fixture.VmDirectory + "-retired"); Directory.CreateDirectory(fixture.VmDirectory);
        Assert.Throws<IOException>(() => fixture.Emulators.RequireCurrent(captured.Target!, script));
        Directory.Delete(fixture.VmDirectory); Directory.Move(fixture.VmDirectory + "-retired", fixture.VmDirectory);
        var changed = fixture.Managed with { Identification = fixture.Managed.Identification with { Endpoint = "127.0.0.1:16385" } };
        var refused = Assert.ThrowsAny<NexusPipeline.Extensibility.Emulation.EmulatorException>(() => fixture.Emulators.Capture(script, changed, EmulatorVendor.LdPlayer));
        Assert.Equal("emulator_endpoint_mismatch", refused.Code);
    }

    [Fact(DisplayName = "The Installed Provider Rejects A BlueStacks Filename With A Non-Desktop Product Image And Valid Guest Metadata")]
    public async Task RejectsNonDesktopPlayer()
    {
        using var fixture = new EmulatorRuntimeFixture();
        var source = fixture.Runtime.Source;
        var install = Directory.CreateDirectory(Path.Combine(source.Root, "BlueStacks_polar")).FullName;
        var manager = Directory.CreateDirectory(Path.Combine(source.Root, "vendor-data", "Engine", "Manager"));
        var guest = Directory.CreateDirectory(Path.Combine(source.Root, "user-data", "instances", "Baklava64_u1"));
        var player = Path.Combine(install, "HD-Player.exe");
        var fixtureImage = Path.ChangeExtension(fixture.Runtime.ToolImage, ".dll");
        File.Copy(fixtureImage, player);
        File.Copy(fixtureImage, Path.Combine(install, "HD-Adb.exe"));
        Assert.Equal(14, FileVersionInfo.GetVersionInfo(player).ProductMajorPart);

        var machine = Path.Combine(guest.FullName, "Baklava64_u1.bstk");
        File.WriteAllText(machine, "<VirtualBox/>");
        File.WriteAllText(Path.Combine(guest.Parent!.FullName, "Baklava64_u1.conf"),
            "bst.instance.Baklava64_u1.adb_port=\"6610\"\nbst.instance.Baklava64_u1.status.adb_port=\"6610\"\n");
        new XElement("MachineRegistry", new XElement("MachineEntry", new XAttribute("src", machine)))
            .Save(Path.Combine(manager.FullName, "BstkGlobal.xml"));
        using var emulators = new EmulatorTargetService(source.Instance, source.Database, new(), source.Lease,
            fixture.Runtime.Base.Resources, fixture.Installed.Roots, fixture.Installed.Activator, () => [fixture.Runtime.Directory],
            source.Root, () => new(install, manager.Parent!.FullName, guest.Parent.FullName),
            (layout, root, path) => layout.Vendor == "LdPlayer" && root == fixture.Runtime.Directory &&
                path == Path.Combine(root, "ldconsole.exe"));
        var catalog = source.Definitions.Read();
        var found = await emulators.DiscoverAsync( catalog.Revision, [], () => { }, default);
        Assert.NotEmpty(found.Vendors.Single(group => group.Vendor == "ldplayer").Instances);
        Assert.Empty(found.Vendors.Single(group => group.Vendor == "bluestacks").Instances);
        Assert.Contains(found.Vendors.Single(group => group.Vendor == "bluestacks").Diagnostics, value => value.Code == "emulator_vendor_not_installed");
    }
}
