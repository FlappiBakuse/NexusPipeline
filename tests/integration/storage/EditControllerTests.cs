using NexusPipeline.Platform.Composition;
using System.Diagnostics;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Automation;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class EditControllerTests
{
    [Theory(DisplayName = "The Composed Editor Retains Admission Through Real Writing Restoration And Atomic Save Or Cancel")]
    [InlineData("missing", false)]
    [InlineData("file", false)]
    [InlineData("directory", false)]
    [InlineData("missing", true)]
    [InlineData("file", true)]
    [InlineData("directory", true)]
    public async Task OwnsEditorLifecycle(string shape, bool save)
    {
        await using var fixture = new EditControllerFixture(originalShape: shape, outputShape: shape);
        var pid = await fixture.BeginAsync();
        using var process = Process.GetProcessById(pid); Assert.False(process.HasExited);
        Assert.Throws<InvalidOperationException>(() => fixture.Controller.Dispose());
        var closing = Guid.NewGuid(); Assert.Equal("recovery_pending", fixture.Lifecycle.RequestClose(closing, Guid.NewGuid()).ReasonCode);
        var operation = Guid.NewGuid();
        if (save)
        {
            var saved = await fixture.Controller.SaveAsync(operation, "fixture", fixture.SessionId, 2, DateTimeOffset.UtcNow);
            Assert.True(saved.IsNew); Assert.All(saved.Items, item => Assert.Equal(Enum.Parse<FileObjectKind>(shape, true), item.Saved.Tree.Shape));
            Assert.False((await fixture.Controller.SaveAsync(operation, "fixture", fixture.SessionId, 2, DateTimeOffset.UtcNow)).IsNew);
        }
        else
        {
            Assert.Equal(ConfigurationEditPhase.Cancelled, (await fixture.Controller.CancelAsync(operation, "fixture", fixture.SessionId, 2, DateTimeOffset.UtcNow)).Phase);
            Assert.False((await fixture.Controller.CancelAsync(operation, "fixture", fixture.SessionId, 2, DateTimeOffset.UtcNow)).IsNew);
        }
        Assert.True(process.HasExited); fixture.VerifyOriginals(); Assert.Empty(fixture.Index.Current.ResourceHolds);
        Assert.NotNull(fixture.Lifecycle.RequestClose(closing, Guid.NewGuid()).Permit);
        Assert.All(fixture.Request.Targets, target => Assert.Equal(save ? 2 : 1, fixture.Base.Revisions.Read(target.Address)!.Revision));
        var reopened = NexusStateDatabase.OpenExisting(fixture.Base.Instance, Path.Combine(fixture.Base.Root, "inspect"), new DomainDatabaseInspection(fixture.Base.Instance, new()), null);

    }

    [Theory(DisplayName = "Declared Document Validation Runs Against The Frozen Actual Editor Output")]
    [InlineData(ConfigurationSyntax.Json, "{\"value\":true}")]
    [InlineData(ConfigurationSyntax.JsonWithComments, "{// comment\n\"value\":true}")]
    [InlineData(ConfigurationSyntax.Yaml, "value: true\n")]
    [InlineData(ConfigurationSyntax.Opaque, "binary-is-not-decoded")]
    public async Task ValidatesFrozenOutput(ConfigurationSyntax syntax, string value)
    {
        await using var fixture = new EditControllerFixture(value: value, syntax: syntax);
        await fixture.BeginAsync();
        var saved = await fixture.Controller.SaveAsync(Guid.NewGuid(), "fixture", fixture.SessionId, 2, DateTimeOffset.UtcNow);
        Assert.True(saved.IsNew);
        Assert.Equal(fixture.Request.Targets.Select(item => item.Address.ResourceId).Order(),
            saved.Items.Select(item => item.Saved.Address.ResourceId).Order());
        foreach (var target in fixture.Request.Targets)
        {
            var persisted = fixture.Base.Revisions.Read(target.Address)!;
            Assert.Equal(2, persisted.Revision);
            Assert.Equal(FileObjectKind.File, persisted.Tree.Shape);
            var entry = Assert.Single(persisted.Tree.Entries);
            Assert.Equal("", entry.RelativePath);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(value), File.ReadAllBytes(
                Path.Combine(fixture.Base.Instance.RuntimeRoot, $"blobs/content/{entry.Sha256}.bin")));
        }
        fixture.VerifyOriginals();
    }

    [Theory(DisplayName = "Invalid Declared Content Restores Originals And Keeps Old Snapshots Until An Explicit Cancel")]
    [InlineData(ConfigurationSyntax.Json, "{oops")]
    [InlineData(ConfigurationSyntax.JsonWithComments, "// comment\n{oops")]
    [InlineData(ConfigurationSyntax.Yaml, "value: [unterminated")]
    public async Task RestoresInvalidOutput(ConfigurationSyntax syntax, string value)
    {
        await using var fixture = new EditControllerFixture(value: value, syntax: syntax);
        var pid = await fixture.BeginAsync(); using var process = Process.GetProcessById(pid);
        await Assert.ThrowsAsync<ConfigurationException>(() => fixture.Controller.SaveAsync(Guid.NewGuid(), "fixture", fixture.SessionId, 2, DateTimeOffset.UtcNow));
        Assert.True(process.HasExited); fixture.VerifyOriginals();
        Assert.Equal(ConfigurationEditPhase.Editing, fixture.Controller.Read(fixture.SessionId, "fixture")!.Phase);
        Assert.NotEmpty(fixture.Index.Current.ResourceHolds);
        Assert.All(fixture.Request.Targets, target => Assert.Equal(1, fixture.Base.Revisions.Read(target.Address)!.Revision));
        Assert.Equal(ConfigurationEditPhase.Cancelled, (await fixture.Controller.CancelAsync(Guid.NewGuid(), "fixture", fixture.SessionId, 2, DateTimeOffset.UtcNow)).Phase);
        Assert.Empty(fixture.Index.Current.ResourceHolds);
    }

    [Theory(DisplayName = "Multiple Hard Linked Original Files Or Descendants Are Rejected Before Accepting Any Edit Or Starting Its Writer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsHardLinks(bool directory)
    {
        await using var fixture = new EditControllerFixture(originalShape: directory ? "directory" : "file",
            outputShape: directory ? "directory" : "file", directorySnapshot: directory);
        var original = fixture.Request.Targets[0].TargetPath;
        if (directory) original = Path.Combine(original, "original.txt");
        var alias = Path.Combine(fixture.Base.Root, "hard-linked-original.json");
        if (!CreateHardLink(alias, original, IntPtr.Zero)) throw new IOException("fixture_hard_link_failed", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        var before = File.ReadAllBytes(alias);
        Assert.Equal("configuration_multiple_links_rejected", (await Assert.ThrowsAsync<IOException>(() => fixture.Controller.BeginAsync(
            fixture.SessionId, "fixture", fixture.Request, DateTimeOffset.UtcNow))).Message);
        Assert.Equal(before, File.ReadAllBytes(alias)); Assert.Null(fixture.Controller.Read(fixture.SessionId, "fixture"));
        Assert.False(File.Exists(fixture.ReportPath)); fixture.VerifyOriginals();
    }

    [Fact(DisplayName = "Case Insensitive Target Requests Preserve The Exact Original Directory Entry Spelling Through Installation And Restoration")]
    public async Task PreservesEntrySpelling()
    {
        await using var fixture = new EditControllerFixture();
        var targets = fixture.Request.Targets.Select(target =>
        {
            var actual = Path.Combine(fixture.Base.Root, "MiXeD-" + target.Address.ResourceId + ".Json");
            File.Move(target.TargetPath, actual);
            var original = fixture.Originals[target.TargetPath]; fixture.Originals.Remove(target.TargetPath); fixture.Originals.Add(actual, original);
            return target with { TargetPath = Path.Combine(fixture.Base.Root, Path.GetFileName(actual).ToUpperInvariant()) };
        }).ToImmutableArray();
        var request = fixture.WithCommand(fixture.SessionId, fixture.Request with { Targets = targets }, "file", "{\"edited\":true}");
        await fixture.BeginAsync(request: request);
        var installed = Directory.EnumerateFileSystemEntries(fixture.Base.Root).Select(Path.GetFileName).ToArray();
        foreach (var original in fixture.Originals.Keys) Assert.Contains(Path.GetFileName(original), installed);
        await fixture.Controller.CancelAsync(Guid.NewGuid(), "fixture", fixture.SessionId, 2, DateTimeOffset.UtcNow); fixture.VerifyOriginals();
        var restored = Directory.EnumerateFileSystemEntries(fixture.Base.Root).Select(Path.GetFileName).ToArray();
        foreach (var original in fixture.Originals.Keys) Assert.Contains(Path.GetFileName(original), restored);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string filename, string existingFilename, IntPtr reserved);
}

[SupportedOSPlatform("windows")]
internal sealed class EditControllerFixture : IAsyncDisposable
{
    internal ConfigurationBatchFixture Base { get; } = new();
    internal InstanceLease Lease { get; }
    internal RecoveryIndex Index { get; }
    internal HostLifecycle Lifecycle { get; }
    internal ResourceLeaseManager Resources { get; }
    internal NativeConfigEditorSession Controller { get; }
    internal ConfigurationEditRequest Request { get; }
    internal Guid SessionId { get; } = Guid.NewGuid();
    internal string ReportPath => _reports[SessionId];
    internal Dictionary<string, (FileTreeSnapshot Tree, IReadOnlyList<PhysicalTreeObject> Objects)> Originals { get; } = [];
    private readonly List<Guid> _sessions = [];
    private readonly Dictionary<Guid, string> _reports = [];
    private Guid? _independentBinding;

    internal EditControllerFixture(string originalShape = "file", string outputShape = "file", string value = "{\"edited\":true}",
        ConfigurationSyntax? syntax = null, bool directorySnapshot = false, string? targetRoot = null)
    {
        var changes = new[] { "main", "extra" }.Select(id =>
        {
            if (!directorySnapshot) return Base.Capture(id, "{\"saved\":true}");
            var root = Path.Combine(Base.Root, "snapshot-" + id); Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "config.json"), "{\"saved\":true}"); return Base.CaptureTree(id, root);
        }).ToImmutableArray();
        Base.Save(new(changes));
        var policy = new EditWritePolicy([""], [FileObjectKind.Missing, FileObjectKind.File, FileObjectKind.Directory])
            { Documents = syntax is null ? [] : [new("", syntax.Value, true)] };
        var targets = changes.Select(change =>
        {
            var path = Path.Combine(targetRoot ?? Base.Root, "target-" + change.Address.ResourceId);
            if (originalShape == "file") File.WriteAllText(path, "original-" + change.Address.ResourceId);
            if (originalShape == "directory") { Directory.CreateDirectory(path); File.WriteAllText(Path.Combine(path, "original.txt"), "original"); }
            var tree = new FileTreeScanner(SnapshotBudget.Default).Capture(path, default);
            Originals.Add(path, (tree, PhysicalTreeIdentity.Capture(path, tree)));
            return new ConfigurationTarget(change.Address, 1, change.Contract, path) { WritePolicy = policy };
        }).ToImmutableArray();
        Request = WithCommand(SessionId, new(1, targets), outputShape, value);
        Lease = InstanceLease.Acquire(Base.Instance, new());
        Index = RuntimeOperationRecovery.Recover(Base.Instance, new(), Base.Database, Lease, new(Base.Root, Path.Combine(Base.Instance.RuntimeRoot, "extensions")));
        Lifecycle = new(Index, TimeProvider.System); Resources = new(Lifecycle);
        Controller = new(Base.Instance, Base.Database, new(), Lease, Resources, Index, null);
    }

    internal ConfigurationEditRequest WithCommand(Guid sessionId, ConfigurationEditRequest request, string shape, string value)
    {
        _sessions.Add(sessionId);
        var input = Path.Combine(Base.Root, sessionId.ToString("N") + "-input.json"); var report = input + ".ready";
        _reports[sessionId] = report;
        File.WriteAllBytes(input, JsonSerializer.SerializeToUtf8Bytes(new { operations = request.Targets.Select(target => new
            { target = target.TargetPath, kind = shape, value }).ToArray() }));
        var executable = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        return request with { Editor = new(executable, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(executable))),
            ["configuration-editor-writer", input, report], Base.Root) };
    }

    internal async Task<int> BeginAsync(Guid? sessionId = null, ConfigurationEditRequest? request = null)
    {
        var id = sessionId ?? SessionId;
        Assert.Equal(ConfigurationEditPhase.Editing, (await Controller.BeginAsync(id, "fixture", request ?? Request, DateTimeOffset.UtcNow)).Phase);
        return (await OwnedCrashProcess.ReadReportAsync(_reports[id])).GetProperty("processId").GetInt32();
    }

    internal ConfigurationEditRequest IndependentRequest(Guid sessionId, string path)
    {
        var definitions = new AutomationDefinitionStore(Base.Database); var catalog = definitions.Read();
        if (!_independentBinding.HasValue)
        {
            var other = catalog.Bindings.Single(binding => binding.Id == Base.OtherBinding);
            var script = catalog.Scripts[0] with { Id = Guid.NewGuid(), Revision = 0, Name = "Other script" };
            var bindingId = Guid.NewGuid();
            var changes = new AutomationChanges(catalog.Revision, [], [script], [],
                [other with { Id = bindingId, Revision = 0, ScriptId = script.Id, Priority = catalog.Bindings.Max(binding => binding.Priority) + 1 }], [], [], []);
            definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", changes), changes, DateTimeOffset.UtcNow);
            _independentBinding = bindingId;
            var initial = Base.Capture("main", "{\"saved\":true}") with { Address = new(bindingId, "main"), ExpectedBindingRevision = 1 };
            Base.Save(new([initial]));
        }
        var baseline = Base.Revisions.Read(new(_independentBinding.Value, "main"))!;
        return WithCommand(sessionId, new(1, [new(new(_independentBinding.Value, "main"), 1, baseline.Contract, path) { WritePolicy = Request.Targets[0].WritePolicy }]),
            "file", "{\"other\":true}");
    }

    internal void VerifyOriginals()
    {
        foreach (var pair in Originals)
        {
            var tree = new FileTreeScanner(SnapshotBudget.Default).Capture(pair.Key, default);
            Assert.Equal(pair.Value.Tree.Shape, tree.Shape); Assert.Equal(pair.Value.Tree.Entries, tree.Entries);
            Assert.Equal(pair.Value.Objects, PhysicalTreeIdentity.Capture(pair.Key, tree));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _sessions.Distinct())
        {
            var session = Controller.Read(id, "fixture");
            if (session is not null && session.Phase is ConfigurationEditPhase.Prepared or ConfigurationEditPhase.Editing)
                await Controller.CancelAsync(Guid.NewGuid(), "fixture", id, session.Revision, DateTimeOffset.UtcNow);
        }
        Controller.Dispose(); Lease.Dispose();
    }
}
