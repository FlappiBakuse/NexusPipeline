using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Emulation;
using NexusPipeline.Platform.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class EmulatorRuntimeFixture : IDisposable
{
    private const string Vendor = "ldplayer";
    internal AndroidRuntimeFixture Runtime { get; }
    internal InstallRuntimeFixture Installed { get; }
    internal SpecializedPackageInputs Package { get; }
    internal EmulatorTargetService Emulators { get; }
    internal ExecutionAdmissionService Admission { get; }
    internal string VmDirectory { get; }
    internal string Adb { get; }
    internal DiscoveredEmulatorView Selected { get; }
    internal ManagedEmulatorInstance Managed { get; }
    internal AttemptAcceptanceResult? Accepted { get; private set; }
    internal AttemptWriterState State => AttemptWriterState.Read(Runtime.Source.Instance, Runtime.Source.Database, new(), Accepted!.JournalId);
    private readonly ExtensionCatalogFixture _catalog;
    private readonly Guid _rootId;

    internal EmulatorRuntimeFixture(bool close = true, bool mainWait = false)
    {
        Runtime = new(forceClose: close, accept: false, capture: true, mainWait: mainWait);
        _catalog = Runtime.Base.CreateCatalog();
        Package = new("emulator-support", "NEXUS_FORMAL_EMULATOR_PACKAGE_RECEIPT", "managed-code");
        Installed = new(originalManifest: Package.Manifest, originalManifestBytes: Package.ManifestBytes, packageArchive: Package.Archive, catalog: _catalog);
        _ = Installed.Session().ApplyAsync(Installed.Prepared, default).GetAwaiter().GetResult();
        Installed.Prepared.Dispose(); Installed.Verified.Dispose(); Installed.Root.Dispose();
        var source = Runtime.Source;
        _rootId = source.Definitions.Read().Roots.Single(root => root.Path == Runtime.Directory).Id;
        var fixture = EmulatorInventoryFixture.ReadFixture(Vendor);
        var control = fixture.GetProperty("control").GetString()!;
        var adb = fixture.GetProperty("adb").GetString()!;
        var runtime = fixture.GetProperty("runtime");
        Alias(Runtime.ToolImage, Path.Combine(Runtime.Directory, control));
        File.Copy(Path.ChangeExtension(Runtime.ToolImage, ".dll"), Path.Combine(Runtime.Directory, "dnplayer.exe"));
        Adb = Path.Combine(Runtime.Directory, adb); Alias(Runtime.ToolImage, Adb);
        VmDirectory = Path.Combine(Runtime.Directory, runtime.GetProperty("vmDirectory").GetString()!);
        Directory.CreateDirectory(VmDirectory);
        File.WriteAllBytes(Path.Combine(Runtime.Directory, "fixture-vendor.json"), JsonSerializer.SerializeToUtf8Bytes(new { nonce = Runtime.Nonce }));
        var port = runtime.GetProperty("port").GetInt32();
        Device(node => { node["online"] = false; node["endpoint"] = "127.0.0.1:" + port; node["port"] = port; });
        var shared = Path.Combine(source.Root, "shared-emulator-data"); Directory.CreateDirectory(shared);
        Emulators = new(source.Instance, source.Database, new(), source.Lease, Runtime.Base.Resources, Installed.Roots, Installed.Activator,
            () => [Runtime.Directory], shared, null, (layout, root, path) =>
                layout.Vendor == "LdPlayer" && root == Runtime.Directory && path == Path.Combine(root, control));
        var catalog = source.Definitions.Read();
        var found = Emulators.DiscoverAsync(catalog.Revision, [_rootId], () => { }, default).AsTask().GetAwaiter().GetResult();
        var options = found.Vendors.Single(group => group.Vendor == Vendor).Instances;
        Assert.True(options.Any(target => target.Port == port), JsonSerializer.Serialize(found));
        Selected = Assert.Single(options, target => target.Port == port);
        var group = new EmulatorGroup(Guid.NewGuid(), 0, EmulatorVendor.LdPlayer, "LDPlayer", "", 0);
        Managed = new(Guid.NewGuid(), group.Id, 0, Selected.DisplayName, "", 0, Selected.Identification);
        var script = catalog.Scripts.Single(script => script.Id == source.ScriptId);
        var target = script.Target! with { Android = script.Target.Android! with { EmulatorInstanceId = Managed.Id } };
        var changes = new AutomationChanges(catalog.Revision, [], [script with { Target = target }], [], [], [], [], [])
            { EmulatorGroups = [group], EmulatorInstances = [Managed] };
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "emulator-fixture", changes), changes, DateTimeOffset.UtcNow);
        Admission = new(source.Instance, source.Database, new(), source.Lease, Runtime.Base.Resources, Runtime.Base.Index,
            Runtime.Base.Inbox, new(60, 6, 7), payloadRoots: Installed.Roots,
            judgementRuntime: new(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!, null), observer: null, providers: null);
        Admission.ConfigureEmulators(Emulators);
    }

    internal void Device(Action<JsonObject> change)
    {
        var path = Path.Combine(Runtime.Directory, "fixture-device.json"); var node = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject(); change(node);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(node));
    }

    internal AttemptAcceptanceResult Start() => Accepted = Admission.Start(Guid.NewGuid(), "emulator-fixture",
        Runtime.Source.Request(new BindingTarget(Runtime.Source.BindingA)), DateTimeOffset.UtcNow);

    internal void Cancel()
    {
        var state = State;
        new ExecutionCancellationStore(Runtime.Source.Instance, Runtime.Source.Database, new(), Runtime.Source.Lease, null).Cancel(
            ExecutionCancellationStore.Identity(Guid.NewGuid(), "emulator-fixture", Accepted!.JournalId, state.Journal.OperationId,
                Guid.Parse(state.Attempt.RunId), Guid.Parse(state.Attempt.AttemptId)), Accepted.JournalId, DateTimeOffset.UtcNow);
    }

    private static void Alias(string original, string target)
    {
        var before = Path.GetFileNameWithoutExtension(original); var after = Path.GetFileNameWithoutExtension(target);
        var bytes = File.ReadAllBytes(original); var marker = Encoding.UTF8.GetBytes(before + ".dll\0");
        var offset = bytes.AsSpan().IndexOf(marker); var replacement = Encoding.UTF8.GetBytes(after + ".dll\0");
        if (offset < 0 || replacement.Length > marker.Length) throw new IOException("fixture_apphost_alias_invalid");
        bytes.AsSpan(offset, marker.Length).Clear(); replacement.CopyTo(bytes.AsSpan(offset)); File.WriteAllBytes(target, bytes);
        foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            File.Copy(Path.ChangeExtension(original, suffix), Path.ChangeExtension(target, suffix));
    }

    public void Dispose()
    {
        File.WriteAllText(Path.Combine(Runtime.Directory, "fixture-vm-stop"), Runtime.Nonce);
        var marker = Path.Combine(Runtime.Directory, "fixture-vm.json");
        if (File.Exists(marker))
        {
            using var saved = JsonDocument.Parse(File.ReadAllBytes(marker));
            var pid = saved.RootElement.GetProperty("processId").GetInt32();
            try { using var process = Process.GetProcessById(pid); if (process.StartTime.ToUniversalTime() == saved.RootElement.GetProperty("createdAt").GetDateTime()) process.WaitForExit(10000); }
            catch (ArgumentException) { }
        }
        Installed.Activator.StopAllAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        Emulators.Dispose();
        Installed.Dispose(); Package.VerifyUnchanged(); Package.Dispose(); _catalog.Dispose(); Runtime.Dispose();
    }
}
