using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Host.Control.Configuration;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Installation;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class InstallerRetainedTests
{
    [Fact]
    public async Task ReinstalledSpecializedBindingDiscoversTwiceAndCompilesItsImportedBytes()
    {
        using var fixture = new InstallerRetainedFixture();
        var product = fixture.Product;
        var runtime = fixture.Runtime;
        var layout = new RuntimeLayout(runtime);
        var original = JsonSerializer.SerializeToUtf8Bytes(new { account = "retained-" + Guid.NewGuid().ToString("N") });
        var digest = Convert.ToHexStringLower(SHA256.HashData(original));
        var payload = RuntimePayloadStore.FilePath(runtime, BlobReference.Content(digest, original.Length));
        var bindingId = Guid.NewGuid();
        var scriptId = Guid.NewGuid();
        var source = Path.Combine(product.Root, "specialized-script");
        var upstream = Path.Combine(source, "account.json");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(upstream, original);
        var executable = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        File.Copy(executable, Path.Combine(source, "run.exe"));
        using var guard = InstallerRuntimeGate.Acquire(product.Application);
        using (var lease = InstanceLease.AcquireInstaller(runtime, new(), InstallerRetainedFixture.Parent()))
        {
            var database = RuntimeStorage.Initialize(runtime, lease);
            using var catalog = Catalog(database, lease);
            var root = new AutomationRoot(Guid.NewGuid(), 0, "Specialized root", AutomationRootKind.Script, source);
            var user = new AutomationUser(Guid.NewGuid(), 0, "Retained account", 0);
            var script = new AutomationScript(scriptId, 0, "Retained specialized script", AutomationKind.Specialized, root.Id, "fixture-plugin",
                new(root.Id, "run.exe"), [], [new(root.Id, "account.json")], [], new(1, 0, 0),
                new(AutomationJudgementLanguage.Keywords, [], [], null))
            { AdapterResources = [new("account", 0, "", 1, ConfigurationSyntax.Json, new([], [], []))] };
            var changes = new AutomationChanges(0, [root], [script], [user], [new(bindingId, 0, user.Id, scriptId, true, 0)], [], [], []);
            new AutomationDefinitionStore(database).Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", changes), changes, DateTimeOffset.UtcNow);
            var service = new ConfigurationImportService(runtime, database, catalog.Contracts, lease, catalog.Resources, null, null);
            _ = service.Import("fixture", new(Guid.NewGuid(), bindingId, 1, 1, [new("account", 0)]), DateTimeOffset.UtcNow, default, false, null, null);
        }
        Assert.True(File.Exists(payload));
        File.WriteAllText(upstream, "{\"currentUpstream\":true}");
        using (var lease = InstanceLease.AcquireInstaller(runtime, new(), InstallerRetainedFixture.Parent()))
        {
            InstallerRuntimeRemoval.RemoveVolatile(runtime, lease, fixture.Identity);
            Assert.False(Directory.Exists(layout.Temp));
        }
        OwnedDirectoryTree.DeleteDirectory(layout.State);
        fixture.Begin();
        product.InstallPayload();
        Assert.Equal(runtime.InstanceId, product.Owner.Register(product.Application, fixture.Transaction, null).RuntimeId);

        using var reopened = InstanceLease.AcquireInstaller(runtime, new(), InstallerRetainedFixture.Parent());
        var state = RuntimeStorage.Initialize(runtime, reopened);
        using var owner = Catalog(state, reopened);
        Assert.False(File.Exists(payload));
        using var package = new BoundPackageFixture("data-specialized", catalog: owner);
        var manifest = JsonNode.Parse(package.ManifestBytes)!.AsObject();
        manifest["capabilities"] = new JsonArray("task.adapt");
        using var plugin = new InstallRuntimeFixture(catalog: owner, originalManifest: manifest, managedPayloadEdit: directory =>
        {
            Directory.CreateDirectory(Path.Combine(directory, "adapter"));
            var expected = JsonSerializer.Serialize(Encoding.UTF8.GetString(original));
            File.WriteAllText(Path.Combine(directory, "adapter", "main.js"), $$"""
                globalThis.nexusTaskAdapter = input => {
                    if (input.resources.length !== 1 || input.resources[0].content !== {{expected}})
                        throw new Error("fixture_imported_bytes_changed");
                    return { format: input.format, version: input.version, direction: "response", phase: input.phase,
                        extensionId: input.extensionId, operationId: input.operationId, diagnostics: [],
                        tasks: [{ taskId: "retained", title: "Retained profile", isSelected: true, isEnabled: true,
                            dependencies: [], retrySafety: "safe" }] };
                };
                """);
        }, payloadRoots: new(product.Application, Path.Combine(runtime.RuntimeRoot, "extensions")));
        try
        {
            _ = await plugin.Session().ApplyAsync(plugin.Prepared, default);
            plugin.Prepared.Dispose(); plugin.Verified.Dispose(); plugin.Root.Dispose();
            ExtensionProjectionPublication.PublishIfDirty(runtime, state, reopened, owner.Contracts, plugin.Roots, owner.Resources, owner.Index);
            var adapters = new TaskAdapterService(runtime, state, reopened, owner.Resources, owner.Contracts, plugin.Roots,
                plugin.Activator, new(runtime, state, reopened, owner.Resources));
            var installed = new ExtensionInstalledEvidence(runtime, state, owner.Contracts, plugin.Roots).ReadCurrent("fixture-plugin")!;
            var settings = new HostSettingsStore(state);
            var web = WebApplication.CreateSlimBuilder();
            web.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            await using var app = web.Build();
            var authority = new ControlAuthentication(runtime.InstanceId, false, null, settings.Read, null!, TimeProvider.System, null, default);
            app.Use(ControlExceptionBoundary.InvokeAsync);
            app.Use(authority.InvokeAsync);
            new AdapterControl(authority, new AdapterUseCases(adapters), owner.Contracts).Map(app);
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(address) };
            for (var index = 0; index < 2; index++)
            {
                using var response = await client.PostAsJsonAsync("/control/v1/adapters/discover", new
                {
                    format = "nexus.control.adapter-command", version = 1, action = "discover",
                    selection = new { operationId = Guid.NewGuid(), bindingId, expectedBindingRevision = 1,
                        extensionId = "fixture-plugin", expectedInstalledRevision = installed.Metadata.Revision,
                        resources = new[] { new { resourceId = "account", expectedRevision = 1, relativePath = "" } } }
                });
                response.EnsureSuccessStatusCode();
                using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                Assert.Equal("retained", Assert.Single(result.RootElement.GetProperty("tasks").EnumerateArray()).GetProperty("taskId").GetString());
                Assert.False(File.Exists(payload));
            }
            var definitions = new AutomationDefinitionStore(state).Read();
            var builder = new ExecutionPlanBuilder(runtime, state, owner.Contracts, reopened, new(5, 6, 7), null);
            builder.ConfigureTaskAdapters(adapters);
            using var plan = builder.Prepare(new(new BindingTarget(bindingId), definitions.Revision, settings.Read().Revision), DateTimeOffset.UtcNow);
            Assert.NotNull(plan.PlanDigest);
            Assert.Equal("{\"currentUpstream\":true}", File.ReadAllText(upstream));
        }
        finally { await plugin.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }

        ExtensionCatalogFixture Catalog(NexusStateDatabase database, InstanceLease lease)
        {
            var index = new RecoveryIndex();
            index.PublishVerified(0, 1, []);
            var lifecycle = new HostLifecycle(index, TimeProvider.System);
            return new(runtime, database, lease, index, new(lifecycle), lifecycle);
        }
    }

    [Theory(DisplayName = "Retained Reinstall Rebuilds WAL State With The Original Instance And Decryptable Credentials")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReinstallsRetainedRuntime(bool initialized)
    {
        using var fixture = new InstallerRetainedFixture(initialized);
        var product = fixture.Product;
        var layout = new RuntimeLayout(fixture.Runtime);
        var identityPath = Path.Combine(fixture.Runtime.RuntimeRoot, "instance.json");
        var identityBytes = File.ReadAllBytes(identityPath);
        var key = new SecretFieldKey("fixture-extension", Guid.NewGuid(), "credential");
        using var value = new SecretValue("synthetic password");
        using var guard = InstallerRuntimeGate.Acquire(product.Application);
        (string Name, PhysicalObjectIdentity Identity, string Bytes)[] userFiles;
        using (var lease = InstanceLease.AcquireInstaller(fixture.Runtime, new(), InstallerRetainedFixture.Parent()))
        {
            var state = RuntimeStorage.Initialize(fixture.Runtime, lease);
            _ = await new SecretFieldStore(fixture.Runtime, state, null).ApplyAsync(Guid.NewGuid(), key, 0, SecretDisposition.Set, value, default);
            userFiles = Files(layout.Data);
            InstallerRuntimeRemoval.RemoveVolatile(fixture.Runtime, lease, fixture.Identity);
        }
        OwnedDirectoryTree.DeleteDirectory(layout.State);
        Assert.False(Directory.Exists(layout.State));
        fixture.Begin(); fixture.Begin(); product.InstallPayload();
        var installed = product.Owner.Register(product.Application, fixture.Transaction, null);
        Assert.Equal(fixture.Identity.InstallationId, installed.InstallationId);
        Assert.Equal(fixture.Identity.CreatedAt, installed.CreatedAt);
        Assert.Equal(fixture.Identity.RuntimeId, installed.RuntimeId);
        Assert.Equal(fixture.Identity.RuntimeIdentity, installed.RuntimeIdentity);
        Assert.Equal("active", installed.State);
        Assert.True(File.Exists(layout.Database));
        Assert.Equal(userFiles, Files(layout.Data));
        Assert.Equal(identityBytes, File.ReadAllBytes(identityPath));
        var opened = new InstanceRoot(new()).OpenExisting(fixture.Runtime.RuntimeRoot);
        using (var lease = InstanceLease.AcquireInstaller(opened, new(), InstallerRetainedFixture.Parent()))
        {
            var database = RuntimeStorage.Initialize(opened, lease);
            Assert.Equal("database_missing", database.Recovery.Reason);
            Assert.True(database.Recovery.RequiresConfirmation);
            using var secret = await new SecretFieldStore(opened, database, null).ReadAsync(key, default);
            secret.Use(chars => Assert.True(chars.SequenceEqual("synthetic password")));
        }
        Assert.Equal(installed, product.Owner.Register(product.Application, fixture.Transaction, null));
        Assert.False(File.Exists(product.Pending));
        Assert.Equal(installed, new InstallationAnchor(product.Paths.ManagerRoot, product.Paths.RegistryKey).Read(product.Application));
    }

    [Fact(DisplayName = "Cancelling A Prepared Retained Reinstall Restores Original Metadata And Keeps Runtime Bytes")]
    public void CancelsRetainedPreparation()
    {
        using var fixture = new InstallerRetainedFixture();
        var product = fixture.Product;
        var before = File.ReadAllBytes(Path.Combine(product.Paths.ManagerRoot, InstallationAnchor.IdentityFile));
        var runtime = Files(fixture.Runtime.RuntimeRoot);
        using var guard = InstallerRuntimeGate.Acquire(product.Application);
        fixture.Begin(); product.Owner.CancelPrepared(product.Application, fixture.Transaction);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(product.Paths.ManagerRoot, InstallationAnchor.IdentityFile)));
        Assert.Equal(runtime, Files(fixture.Runtime.RuntimeRoot));
        Assert.Equal(fixture.Identity, new InstallationAnchor(product.Paths.ManagerRoot, product.Paths.RegistryKey).Read(product.Application));
        Assert.False(File.Exists(product.Pending));
    }

    [Theory(DisplayName = "Retained Reinstall Rejects Unsafe Inputs Before Preparing Native Metadata Or Changing User Bytes")]
    [InlineData("guard")]
    [InlineData("lease")]
    [InlineData("database")]
    [InlineData("manager")]
    [InlineData("ownership")]
    [InlineData("application")]
    [InlineData("native")]
    [InlineData("inspection")]
    public void PreservesUnsafeRetained(string fault)
    {
        using var fixture = new InstallerRetainedFixture();
        var product = fixture.Product;
        var database = Path.Combine(fixture.Runtime.RuntimeRoot, "state/nexus.db");
        var manager = Path.Combine(product.Paths.ManagerRoot, "foreign.txt");
        var entry = Path.Combine(product.Application, ApplicationTree.HostEntry);
        if (fault == "database") File.WriteAllText(database, "Retained unknown database");
        if (fault == "manager") File.WriteAllText(manager, "Retained unknown manager");
        if (fault == "ownership")
        {
            using var key = Registry.CurrentUser.OpenSubKey(product.Paths.RegistryKey, writable: true);
            key!.SetValue("Unknown", "Retained foreign value");
        }
        if (fault == "application") File.WriteAllText(entry, "Retained application");
        if (fault == "native")
        {
            using var key = Registry.CurrentUser.CreateSubKey(product.Paths.UninstallRegistryKey);
            key.SetValue("Foreign", "Retained native registration");
        }
        using var lease = fault == "lease" ? InstanceLease.Acquire(fixture.Runtime, new()) : null;
        using var guard = fault == "guard" ? null : InstallerRuntimeGate.Acquire(product.Application);
        var runtime = File.ReadAllBytes(fixture.Marker);
        var identity = File.ReadAllBytes(Path.Combine(product.Paths.ManagerRoot, InstallationAnchor.IdentityFile));
        var evidence = RuntimeFingerprint.CaptureFileEvidence(database, manager, entry);
        var ownership = InstallerRegistrationFixture.RegistryEvidence(product.Paths.RegistryKey);
        var native = InstallerRegistrationFixture.RegistryEvidence(product.Paths.UninstallRegistryKey);
        Assert.ThrowsAny<IOException>(() => product.Owner.Begin(product.Application, fixture.Transaction, product.Target,
            InstallerRetainedFixture.Parent(), fault == "inspection" ? null : fixture.WorkRoot));
        Assert.Equal(runtime, File.ReadAllBytes(fixture.Marker));
        Assert.Equal(identity, File.ReadAllBytes(Path.Combine(product.Paths.ManagerRoot, InstallationAnchor.IdentityFile)));
        Assert.Equal(evidence, RuntimeFingerprint.CaptureFileEvidence(database, manager, entry));
        Assert.Equal(ownership, InstallerRegistrationFixture.RegistryEvidence(product.Paths.RegistryKey));
        Assert.Equal(native, InstallerRegistrationFixture.RegistryEvidence(product.Paths.UninstallRegistryKey));
        Assert.False(File.Exists(product.Pending));
    }

    [Fact(DisplayName = "The Published Installer Worker Reinstalls Its Retained Runtime Through Actual Parent Bound Commands")]
    public async Task ReinstallsThroughEntry()
    {
        using var fixture = new InstallerRetainedFixture(); var product = fixture.Product;
        InstallerRegistrationFixture.Checkpoint(fixture.Runtime);
        var before = Files(fixture.Runtime.RuntimeRoot)
            .Where(file => !InstallerRegistrationFixture.IsSqliteSidecar(file.Name)).ToArray();
        Assert.Equal(10, (await product.Execute("installer-state", "check-new", "--root", product.Application)).ExitCode);
        Assert.Equal(0, (await product.Execute("installer-state", "check-install", "--root", product.Application)).ExitCode);
        using var guard = InstallerRuntimeGate.Acquire(product.Application);
        var arguments = new[] { "installer-state", "begin", "--root", product.Application, "--transaction", fixture.Transaction.ToString("D"),
            "--manifest", product.Digest, "--manifest-file", product.TargetPath, "--work-root", fixture.WorkRoot };
        Assert.Equal(0, (await product.Execute(arguments)).ExitCode);
        Assert.Equal(0, (await product.Execute(arguments)).ExitCode);
        product.InstallPayload();
        var registered = await product.Execute("installer-state", "register", "--root", product.Application,
            "--transaction", fixture.Transaction.ToString("D"));
        Assert.Equal(0, registered.ExitCode);
        using var document = JsonDocument.Parse(registered.Output);
        Assert.Equal(fixture.Identity.InstallationId, document.RootElement.GetProperty("installationId").GetGuid());
        Assert.Equal(fixture.Runtime.InstanceId, document.RootElement.GetProperty("runtimeId").GetGuid());
        InstallerRegistrationFixture.Checkpoint(fixture.Runtime);
        Assert.Equal(before, Files(fixture.Runtime.RuntimeRoot)
            .Where(file => !InstallerRegistrationFixture.IsSqliteSidecar(file.Name)).ToArray());
        Assert.False(File.Exists(product.Pending));
    }

    [Fact(DisplayName = "The Published Installer Worker Cancels Retained Preparation With Exact Original Metadata And Data")]
    public async Task CancelsThroughEntry()
    {
        using var fixture = new InstallerRetainedFixture(); var product = fixture.Product;
        var before = File.ReadAllBytes(Path.Combine(product.Paths.ManagerRoot, InstallationAnchor.IdentityFile));
        var runtime = Files(fixture.Runtime.RuntimeRoot);
        using var guard = InstallerRuntimeGate.Acquire(product.Application);
        Assert.Equal(0, (await product.Execute("installer-state", "begin", "--root", product.Application,
            "--transaction", fixture.Transaction.ToString("D"), "--manifest", product.Digest, "--manifest-file", product.TargetPath,
            "--work-root", fixture.WorkRoot)).ExitCode);
        Assert.Equal(0, (await product.Execute("installer-state", "cancel-prepared", "--root", product.Application,
            "--transaction", fixture.Transaction.ToString("D"))).ExitCode);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(product.Paths.ManagerRoot, InstallationAnchor.IdentityFile)));
        Assert.Equal(runtime, Files(fixture.Runtime.RuntimeRoot));
        Assert.False(File.Exists(product.Pending));
    }

    private static (string Name, PhysicalObjectIdentity Identity, string Bytes)[] Files(string root)
        => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => (Path.GetRelativePath(root, path), PhysicalObjectIdentity.Read(path), Convert.ToBase64String(File.ReadAllBytes(path)))).ToArray();
}
