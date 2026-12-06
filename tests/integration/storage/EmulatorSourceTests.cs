using System.Net;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Emulation;
using NexusPipeline.Platform.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class EmulatorSourceTests
{
    [Theory(DisplayName = "Desktop 16 Captures Only Registered Guest Configuration In The Current User Directory")]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturesBlueStacksDesktopGuest(bool split)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "desktop16-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "Program Files", "BlueStacks_polar");
        var engine = Path.Combine(root, split ? "Separate drive" : "ProgramData", "BlueStacks_polar", "Engine");
        var guests = Path.Combine(root, "LocalAppData", "BlueStacks_polar", "instances");
        var desktop = new BlueStacksDesktopInstallation(install, engine, guests);
        var machine = Path.Combine(guests, "Baklava64_u1", "Baklava64_u1.bstk");
        var sharedImage = Path.Combine(engine, "Baklava64", "Baklava64.bstk");
        var index = Path.Combine(engine, "Manager", "BstkGlobal.xml");
        foreach (var path in new[] { machine, sharedImage, index }) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        foreach (var path in new[] { machine, sharedImage }) File.WriteAllText(path, "machine");
        File.WriteAllText(index, "<VirtualBox><MachineRegistry><MachineEntry src=\"" + System.Security.SecurityElement.Escape(sharedImage) +
            "\"/><MachineEntry src=\"" + System.Security.SecurityElement.Escape(machine) + "\"/></MachineRegistry></VirtualBox>");
        const string body = "bst.instance.Baklava64_u1.adb_port=\"6610\"\nbst.instance.Baklava64_u1.status.adb_port=\"6610\"\n";
        File.WriteAllText(Path.Combine(guests, "Baklava64_u1.conf"), body);
        File.WriteAllText(Path.Combine(guests, "unregistered.conf"), "bst.instance.unregistered.adb_port=\"6611\"\n");
        using (var source = new EmulatorSourceLease())
        {
            var selected = Assert.Single(desktop.Guests(source));
            Assert.Equal("Baklava64_u1.conf", selected.RelativePath);
            Assert.Equal(body, Encoding.UTF8.GetString(selected.Bytes.Span));
        }
        var second = Path.Combine(guests, "Baklava64_u2", "Baklava64_u2.bstk");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllText(second, "second machine");
        File.WriteAllText(index, "<MachineRegistry><MachineEntry src=\"" + System.Security.SecurityElement.Escape(machine) +
            "\"/><MachineEntry src=\"" + System.Security.SecurityElement.Escape(second) + "\"/></MachineRegistry>");
        using var ambiguous = new EmulatorSourceLease();
        Assert.Equal("bluestacks_instance_ambiguous", Assert.Throws<EmulatorException>(() => desktop.Guests(ambiguous)).Code);
    }

    [Fact(DisplayName = "BlueStacks Attach Requires A Live Listener Owned By The Selected Image")]
    public void RequiresDesktopListenerOwner()
    {
        var image = Environment.ProcessPath!;
        var installation = new EmulatorInstallation("install", "BlueStacks", Path.GetDirectoryName(image)!, "root",
            new("player", image, "image", new string('a', 64), 1), null, []);
        var guest = new EmulatorInstance("Baklava64_u1", "guest", null, null, null, [], []);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var target = new EmulatorTarget("target", installation, guest, listener.LocalEndpoint.ToString()!, "fingerprint");
        Assert.Equal(Environment.ProcessId, BlueStacksDesktopAttachment.Read(target)!.ProcessId);
        var wrong = target with { Installation = installation with { Control = installation.Control with { Path = image + ".other" } } };
        Assert.Equal("emulator_desktop_listener_unbound", Assert.Throws<IOException>(() => BlueStacksDesktopAttachment.Read(wrong)).Message);
        listener.Stop();
        Assert.Equal("emulator_desktop_not_running", Assert.Throws<IOException>(() => BlueStacksDesktopAttachment.Read(target)).Message);
    }

    [Fact(DisplayName = "Declared Windows Code Pages Decode Native Enumeration Without Relaxing Other Layouts")]
    public void DecodesDeclaredEnumerationCodePage()
    {
        var ansi = CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetBytes("0,雷电模拟器,0,0,0,-1,-1,1280,720,240");
        Assert.Equal("0,雷电模拟器,0,0,0,-1,-1,1280,720,240", EmulatorInventoryScope.Decode(ansi, 936));
        Assert.Equal("emulator_cli_encoding_invalid", Assert.Throws<EmulatorException>(() => EmulatorInventoryScope.Decode(ansi, null)).Code);
        Assert.Equal("雷电模拟器", EmulatorInventoryScope.Decode("雷电模拟器"u8.ToArray(), 936));
        Assert.Equal("emulator_cli_encoding_invalid", Assert.Throws<EmulatorException>(() => EmulatorInventoryScope.Decode([0x81], 936)).Code);
    }

    [Fact(DisplayName = "A Declared Registered Display Icon Identifies Its Existing Installation Directory")]
    public void ResolvesRegisteredDisplayIcon()
    {
        var directory = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "registered, player");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "dnplayer.exe");
        File.WriteAllBytes(path, []);
        Assert.Equal(directory, EmulatorRoots.DisplayIconRoot(path, ["dnplayer.exe"]));
        Assert.Equal(directory, EmulatorRoots.DisplayIconRoot($"\"{path}\",-1", ["DNPlayer.exe"]));
        Assert.Null(EmulatorRoots.DisplayIconRoot(path, ["other.exe"]));
        Assert.Null(EmulatorRoots.DisplayIconRoot("dnplayer.exe,0", ["dnplayer.exe"]));
        Assert.Null(EmulatorRoots.DisplayIconRoot($"\"{path}\" --ignored", ["dnplayer.exe"]));
    }

    [Fact(DisplayName = "LDPlayer 14 Discovery Requires The Nearby Player Image Product Version Before Capturing A Console")]
    public async Task RequiresFourteenthPlayerImage()
    {
        using var owner = new ExtensionCatalogFixture();
        var directory = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "ld14-" + Guid.NewGuid().ToString("N"));
        var legacy = Path.Combine(directory, "legacy");
        var unstamped = Path.Combine(directory, "unstamped");
        var current = Path.Combine(directory, "current");
        var tool = Environment.GetEnvironmentVariable("NEXUS_ANDROID_TOOL_FIXTURE_EXE")!;
        var toolName = Path.GetFileName(tool);
        foreach (var root in new[] { legacy, unstamped, current })
        {
            Directory.CreateDirectory(root);
            if (root != current) File.WriteAllBytes(Path.Combine(root, toolName), []);
        }
        File.Copy(typeof(EmulatorSourceTests).Assembly.Location, Path.Combine(legacy, "dnplayer.exe"));
        File.Copy(Path.ChangeExtension(tool, ".dll"), Path.Combine(current, "dnplayer.exe"));
        foreach (var relative in JudgementInterpreterLease.Inspect(tool).RuntimeFiles.Select(item => item.RelativePath).Append(toolName))
        {
            var destination = Path.Combine(current, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(Path.GetDirectoryName(tool)!, relative), destination);
        }
        await using var inventory = EmulatorInventoryScope.Prepare(owner.Instance, owner.Lease, owner.Resources, [legacy, unstamped, current],
            () => { }, TimeSpan.FromSeconds(30), null, null, verifyFixture: (_, root, _) =>
            {
                var player = Path.Combine(root, "dnplayer.exe");
                return File.Exists(player) && FileVersionInfo.GetVersionInfo(player).ProductMajorPart == 14;
            });
        var layout = new EmulatorLayout("LdPlayer", "Controlled LDPlayer", [], [toolName], [], [], [], []);
        var captured = Assert.Single(await inventory.DiscoverAsync(layout, default));
        Assert.Equal(current, captured.RootPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsUnverifiedMuMuManager(bool registered)
    {
        using var owner = new ExtensionCatalogFixture();
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "spoof-mumu-" + Guid.NewGuid().ToString("N"));
        var binaries = Directory.CreateDirectory(Path.Combine(root, "nx_main")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "vms"));
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        File.Copy(fixture, Path.Combine(binaries, "MuMuManager.exe"));
        File.Copy(fixture, Path.Combine(binaries, "MuMuNxMain.exe"));
        await using var inventory = EmulatorInventoryScope.Prepare(owner.Instance, owner.Lease, owner.Resources, [root],
            () => { }, TimeSpan.FromSeconds(30), null, null, registered ? [root] : []);
        var layout = new EmulatorLayout("MuMu", "MuMu", [], ["nx_main/MuMuManager.exe"], [], ["vms"], [], [])
            { ControlParentDirectories = ["nx_main"], EnumerationArguments = ["info", "-v", "all"] };
        Assert.Empty(await inventory.DiscoverAsync(layout, default));
        Assert.Empty(inventory.ReadEvidence());
        Assert.False(File.Exists(Path.Combine(binaries, "emulator-command-started.json")));
    }

    [Fact(DisplayName = "Frozen Emulator Evidence Requires The Current Provider And Commands Without Rewriting Older Bytes")]
    public void RequiresCurrentFrozenProof()
    {
        using var owner = new ExtensionCatalogFixture();
        var blobs = new RuntimePayloadStore(owner.Instance, new());
        var executable = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        var tool = ExecutionHookImages.Capture(executable, runtime: false, inputs: null);
        var directory = Path.GetDirectoryName(executable)!;
        var physical = PhysicalObjectIdentity.Read(directory);
        var identity = new ExecutionValuesPhysicalIdentity { VolumeSerial = physical.VolumeSerial, FileId = physical.FileId };
        const string endpoint = "127.0.0.1:5555";
        var generation = EmulatorSourceLease.Hash("vendor\ninstall\ninstance\n0\nvm\n" + EmulatorSourceLease.Identity(physical));
        var selection = new EmulatorTargetSelection { Vendor = "vendor", EmulatorInstanceId = Guid.NewGuid().ToString("D"),
            TargetId = new string('a', 64), Generation = generation, ExtensionId = "emulator-support", ProviderId = "devices" };
        var manifest = blobs.PersistPlan("{}"u8.ToArray());
        var proof = new EmulatorSourceProof(EmulatorTargetProof.Format, EmulatorTargetProof.Version, selection, "install",
            "instance", "vm", 0, directory, identity, tool, tool, endpoint,
            new() { RelativePath = manifest.RelativePath, SizeBytes = manifest.SizeBytes, Sha256 = manifest.Sha256 },
            new() { ExtensionId = selection.ExtensionId, PackageVersion = "0.5.0", SdkVersion = "0.1.0",
                ContractFingerprint = new string('b', 64), ManifestSha256 = manifest.Sha256, PackageSha256 = new string('c', 64) },
            Guid.NewGuid().ToString("D"), 1, [])
        {
            ProviderId = selection.ProviderId, Launch = new() { Arguments = ["launch"], Detached = true },
            Quit = new() { Arguments = ["quit"], Detached = false }
        };
        var current = EmulatorTargetProof.Freeze(proof, blobs);
        var android = new ExecutionTargetAndroid { Driver = "genericAdb", Tool = tool, Endpoint = endpoint,
            Package = "test.game", StartArguments = [], Emulator = current };
        Assert.Equal(manifest, EmulatorTargetProof.Require(current, android, blobs, current: false)[1]);

        using var input = blobs.OpenVerified(new(current.SourceEvidence.RelativePath, current.SourceEvidence.SizeBytes, current.SourceEvidence.Sha256));
        var saved = JsonNode.Parse(input)!.AsObject();
        Assert.Equal(1, saved["version"]!.GetValue<int>());
        var v2 = saved.DeepClone().AsObject();
        v2["version"] = 2;
        var obsolete = WithSource(v2);
        Assert.Throws<IOException>(() => EmulatorTargetProof.Read(obsolete, android, blobs));
        Assert.Throws<IOException>(() => EmulatorTargetProof.Require(obsolete, android, blobs, current: false));
        var earlyV1 = saved.DeepClone().AsObject();
        earlyV1.Remove("providerId"); earlyV1.Remove("launch"); earlyV1.Remove("quit");
        earlyV1["selection"]!.AsObject().Remove("extensionId"); earlyV1["selection"]!.AsObject().Remove("providerId");
        Assert.Throws<IOException>(() => EmulatorTargetProof.Read(WithSource(earlyV1), android, blobs));
        Assert.Throws<IOException>(() => EmulatorTargetProof.Read(current with { ProviderId = "other" }, android, blobs));
        Assert.Throws<IOException>(() => EmulatorTargetProof.Read(current with { Quit = null }, android, blobs));
        var launch = Assert.IsType<EmulatorTargetCommand>(current.Launch);
        Assert.Throws<IOException>(() => EmulatorTargetProof.Read(current with { Launch = launch with { Arguments = ["other"] } }, android, blobs));
        foreach (var field in new[] { "providerId", "launch" })
        {
            var incomplete = saved.DeepClone().AsObject();
            incomplete.Remove(field);
            var candidate = WithSource(incomplete);
            Assert.Throws<IOException>(() => EmulatorTargetProof.Read(candidate, android, blobs));
        }

        using var original = blobs.OpenVerified(new(obsolete.SourceEvidence.RelativePath, obsolete.SourceEvidence.SizeBytes, obsolete.SourceEvidence.Sha256));
        using var document = JsonDocument.Parse(original);
        Assert.Equal(2, document.RootElement.GetProperty("version").GetInt32());

        EmulatorTargetFrozen WithSource(JsonObject document)
        {
            var reference = blobs.PersistPlan(JsonSerializer.SerializeToUtf8Bytes(document));
            return current with { SourceEvidence = new() { RelativePath = reference.RelativePath,
                SizeBytes = reference.SizeBytes, Sha256 = reference.Sha256 } };
        }
    }

    [Theory(DisplayName = "The Host Captures Real Scoped Tool And Configuration Bytes And Stops Its Actual Controlled CLI Family Before Returning Any Enumeration")]
    [InlineData("normal")]
    [InlineData("exit")]
    [InlineData("timeout")]
    public async Task RunsScopedInventory(string mode)
    {
        using var owner = new ExtensionCatalogFixture();
        var directory = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "emulator 中文 inventory " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var worker = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        foreach (var file in JudgementInterpreterLease.Inspect(worker).RuntimeFiles.Select(item => item.RelativePath).Append(Path.GetFileName(worker)))
        {
            var target = Path.Combine(directory, file); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(Path.GetDirectoryName(worker)!, file), target);
        }
        var config = Path.Combine(directory, "emulator-command-fixture.json");
        File.WriteAllBytes(config, JsonSerializer.SerializeToUtf8Bytes(new { mode }));
        var authorized = true;
        await using var inventory = EmulatorInventoryScope.Prepare(owner.Instance, owner.Lease, owner.Resources, [directory],
            () => { if (!authorized) throw new UnauthorizedAccessException("fixture_emulator_revoked"); }, TimeSpan.FromSeconds(mode == "timeout" ? 2 : 30), null, null,
            verifyFixture: (_, root, path) => root == directory && path == Path.Combine(directory, Path.GetFileName(worker)));
        var layout = new EmulatorLayout("arbitrary-engine", "Controlled fixture", [], [Path.GetFileName(worker)],
            [Path.GetFileName(worker)], [Path.GetFileName(config)], [], []) { EnumerationArguments = ["list2"] };
        var found = Assert.Single(await inventory.DiscoverAsync(layout, default));
        Assert.Equal(directory, found.RootPath); Assert.NotNull(found.Adb);
        Assert.Equal(EmulatorSourceLease.Identity(PhysicalObjectIdentity.Read(directory)), found.RootPhysicalId);
        var captured = Assert.Single(found.Configurations); Assert.Equal(File.ReadAllBytes(config), captured.Bytes.ToArray());
        Assert.Throws<IOException>(() => { using var denied = new FileStream(config, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite); });
        var command = new EmulatorCommand(found.Control.Id, ["list2"]);
        var refused = await Assert.ThrowsAsync<EmulatorException>(() => inventory.EnumerateAsync(found, command with { Arguments = ["quit"] }, default).AsTask());
        Assert.Equal("emulator_enumeration_unbound", refused.Code);
        var result = await inventory.EnumerateAsync(found, command, default);
        Assert.Equal(mode == "timeout" ? "timeout" : "completed", result.State);
        Assert.Equal(mode == "timeout" ? null : mode == "exit" ? 17 : 0, result.ExitCode);
        if (mode == "normal") Assert.Contains("controlled fixture", result.StandardOutput);
        if (mode == "exit") Assert.Contains("controlled-cli-exit", result.StandardError);
        var marker = Path.Combine(directory, "emulator-command-started.json");
        using var started = JsonDocument.Parse(File.ReadAllBytes(marker));
        var pid = started.RootElement.GetProperty("processId").GetInt32();
        var created = started.RootElement.GetProperty("createdAt").GetDateTime();
        Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(new(pid, created, found.Control.Path, found.Control.Sha256, "", false)));
        var native = inventory.ReadEvidence(); Assert.Equal(mode == "timeout" ? 0 : 1, native.Count);
        foreach (var evidence in native)
        {
            Assert.Equal(found.Control.Sha256, evidence.Image.Sha256); Assert.Equal(0U, evidence.Stopped.ActiveProcesses);
            Assert.Empty(evidence.Stopped.LivingFamily); Assert.Contains(evidence.Stopped.AllFamily, process => process.ProcessId == pid);
        }
        authorized = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.DiscoverAsync(layout, default).AsTask());
        await inventory.DisposeAsync();
        using var writable = new FileStream(config, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(captured.Bytes.Length, writable.Length);
    }
}
