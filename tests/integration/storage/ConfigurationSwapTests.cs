using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.StorageTests;

public sealed partial class ConfigurationSwapTests
{
    [Theory(DisplayName = "A Reopened Plan Drives Real Same Volume Swap And Restores Original Bytes And Physical Objects")]
    [InlineData("missing", "missing")]
    [InlineData("missing", "file")]
    [InlineData("missing", "directory")]
    [InlineData("file", "missing")]
    [InlineData("file", "file")]
    [InlineData("file", "directory")]
    [InlineData("directory", "missing")]
    [InlineData("directory", "file")]
    [InlineData("directory", "directory")]
    public void RestoresPhysicalObjects(string before, string candidate)
    {
        var fixture = Create(before, candidate);
        var reference = fixture.PersistPlan();
        var plan = fixture.Plans.Read(reference);
        var instance = new InstanceRoot(new()).OpenExisting(fixture.RuntimeRoot);
        using var lease = InstanceLease.Acquire(instance, new());
        Directory.CreateDirectory(new RuntimeLayout(instance).Backups);
        var backups = new ActiveRunBackups(instance, lease);
        var owner = Guid.NewGuid();
        backups.Preserve(owner, [new(new(Guid.NewGuid(), "fixture"), plan, reference)]);
        var prepared = fixture.Swap.Prepare(plan, fixture.Stopped, CancellationToken.None);
        fixture.Swap.PreserveOriginal(prepared, fixture.Stopped);
        fixture.Swap.PreserveOriginal(prepared, fixture.Stopped);
        Assert.Equal(FileObjectKind.Missing, fixture.Scanner.Capture(fixture.Plan.TargetPath, CancellationToken.None).Shape);
        fixture.Swap.InstallCandidate(prepared, fixture.Stopped);
        fixture.Swap.InstallCandidate(prepared, fixture.Stopped);
        var installed = fixture.Scanner.Capture(fixture.Plan.TargetPath, CancellationToken.None);
        Assert.Equal(fixture.Plan.Candidate.Snapshot.Shape, installed.Shape);
        Assert.Equal(fixture.Plan.Candidate.Snapshot.Entries, installed.Entries);
        backups.RecordStoppedScene(owner, [plan.JournalId]);
        Assert.True(backups.MatchesStoppedScene(plan.JournalId, plan.TargetPath));
        fixture.Swap.RetireCandidate(prepared, fixture.Stopped);
        fixture.Swap.RetireCandidate(prepared, fixture.Stopped);
        fixture.Swap.RestoreOriginal(prepared, fixture.Stopped);
        fixture.Swap.RestoreOriginal(prepared, fixture.Stopped);
        backups.ReleaseRestored(plan.JournalId, plan.TargetPath);
        using (fixture.Swap.HoldRestored(prepared, fixture.Stopped, false))
        {
            AssertOriginal(fixture);
            var original = plan.Before.Snapshot.Entries.FirstOrDefault(entry => entry.Kind == FileObjectKind.File);
            if (original is not null)
            {
                var path = Path.Combine(plan.TargetPath, original.RelativePath);
                Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read));
            }
        }
        if (plan.Before.Snapshot.Shape != FileObjectKind.Missing)
        {
            File.WriteAllText(Path.Combine(prepared.WorkPath, "before"), "unexpected backup");
            Assert.Throws<IOException>(() => fixture.Swap.HoldRestored(prepared, fixture.Stopped, false));
        }
    }

    [Fact(DisplayName = "A Held Configuration Plan Binds To The SQLite State")]
    public void ReusesHeldPlan()
    {
        var fixture = Create("file", "file");
        var plan = fixture.Plan;
        var contracts = new ContractReader();
        var instance = new InstanceRoot(contracts).OpenExisting(fixture.RuntimeRoot);
        if (!OperatingSystem.IsWindows()) return;
        using var lease = InstanceLease.Acquire(instance, contracts);
        var database = NexusStateDatabase.OpenOrCreate(instance, lease);
        var store = new OperationStateStore(instance, contracts);
        var reference = fixture.PersistPlan();
        var operation = new NexusPipeline.Core.Operations.OperationIdentity(plan.OperationId, "fixture:configuration", reference.Sha256, "configuration.exchange");
        new OperationRecoveryStore(database).AcceptPrepared(operation,
            new(plan.JournalId, plan.OperationId, plan.Kind, JournalPhase.Prepared, 1,
                reference.RelativePath, reference.Sha256, ["fixture:configuration"]), [], DateTimeOffset.UtcNow, null);
        store.Create(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "nexus.execution.journal", version = 1, instanceId = plan.InstanceId, journalId = plan.JournalId,
            operationId = plan.OperationId, operationKind = "configExchange", phase = "prepared", revision = 1,
            updatedAt = "2026-11-18T00:00:00Z", planPath = reference.RelativePath, planDigest = reference.Sha256,
            resourceKeys = new[] { "fixture:configuration" }, participants = Array.Empty<object>(), receipts = Array.Empty<object>()
        }));
        var path = Path.Combine(instance.RuntimeRoot, reference.RelativePath);
        using (var opened = fixture.Plans.OpenStructure(reference))
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            locked.Lock(0, locked.Length);
            var physical = store.Read(plan.JournalId, opened);
            Assert.Equal(plan.JournalId, opened.ReadContents(instance, physical).JournalId);
        }
        Assert.False(Directory.Exists(Path.Combine(instance.RuntimeRoot, "journals")));
        File.WriteAllText(path, "changed after release");
        Assert.Throws<IOException>(() => fixture.Plans.OpenStructure(reference));
    }

    [Theory(DisplayName = "A New Effect Adapter Can Restore From The Persisted Plan At Every Completed Physical Boundary")]
    [InlineData("before-preserve")]
    [InlineData("after-preserve")]
    [InlineData("after-install")]
    [InlineData("after-retire")]
    public void ResumesCompletedEffects(string boundary)
    {
        var fixture = Create("directory", "file");
        var reference = fixture.PersistPlan();
        var prepared = fixture.Swap.Prepare(fixture.Plan, fixture.Stopped, CancellationToken.None);
        if (boundary != "before-preserve") fixture.Swap.PreserveOriginal(prepared, fixture.Stopped);
        if (boundary is "after-install" or "after-retire") fixture.Swap.InstallCandidate(prepared, fixture.Stopped);
        if (boundary == "after-retire") fixture.Swap.RetireCandidate(prepared, fixture.Stopped);
        var restarted = new ConfigurationSwap(fixture.Scanner, fixture.Archive);
        var codec = new ConfigurationWorkspaceCodec();
        var identity = codec.Encode(prepared, reference.Sha256);
        prepared = codec.Decode(identity, fixture.Plans.Read(reference), reference.Sha256);
        restarted.RetireCandidate(prepared, fixture.Stopped);
        restarted.RestoreOriginal(prepared, fixture.Stopped);
        restarted.VerifyRestored(prepared, fixture.Stopped);
        AssertOriginal(fixture);
    }

    [Theory(DisplayName = "Missing Or Unbound Writer Stop Evidence Prevents Preparation And Every Physical Mutation")]
    [InlineData("running")]
    [InlineData("unknown")]
    [InlineData("incomplete")]
    [InlineData("foreign-instance")]
    [InlineData("foreign-journal")]
    public void RequiresStoppedWriters(string fault)
    {
        var fixture = Create("file", "directory");
        var writers = fault switch
        {
            "running" => fixture.Stopped with { State = WriterState.Running },
            "unknown" => fixture.Stopped with { State = WriterState.Unknown },
            "incomplete" => fixture.Stopped with { IsComplete = false },
            "foreign-instance" => fixture.Stopped with { InstanceId = Guid.NewGuid() },
            _ => fixture.Stopped with { JournalId = Guid.NewGuid() }
        };
        RejectWithoutChangingSite(() => fixture.Swap.Prepare(fixture.Plan, writers, CancellationToken.None));
        var prepared = fixture.Swap.Prepare(fixture.Plan, fixture.Stopped, CancellationToken.None);
        RejectWithoutChangingSite(() => fixture.Swap.PreserveOriginal(prepared, writers));
        fixture.Swap.PreserveOriginal(prepared, fixture.Stopped);
        RejectWithoutChangingSite(() => fixture.Swap.InstallCandidate(prepared, writers));
        fixture.Swap.InstallCandidate(prepared, fixture.Stopped);
        RejectWithoutChangingSite(() => fixture.Swap.RetireCandidate(prepared, writers));
        fixture.Swap.RetireCandidate(prepared, fixture.Stopped);
        RejectWithoutChangingSite(() => fixture.Swap.RestoreOriginal(prepared, writers));
        fixture.Swap.RestoreOriginal(prepared, fixture.Stopped);
        AssertOriginal(fixture);

        void RejectWithoutChangingSite(Action action)
        {
            var parent = Path.GetDirectoryName(fixture.Plan.TargetPath)!;
            var before = fixture.Scanner.Capture(parent, CancellationToken.None);
            var identities = PhysicalTreeIdentity.Capture(parent, before);
            Assert.Equal("configuration_writer_stop_unconfirmed", Assert.Throws<IOException>(action).Message);
            var after = fixture.Scanner.Capture(parent, CancellationToken.None);
            Assert.Equal(before.Entries.ToArray(), after.Entries.ToArray());
            Assert.Equal(identities, PhysicalTreeIdentity.Capture(parent, after));
        }
    }

    [Fact(DisplayName = "A Configuration Open Without Delete Sharing Keeps Its Bytes And Can Be Retried After The Editor Exits")]
    public void KeepsConfigurationOnSharingConflict()
    {
        var fixture = Create("file", "file");
        var path = fixture.Plan.TargetPath;
        var original = File.ReadAllBytes(path);
        var prepared = fixture.Swap.Prepare(fixture.Plan, fixture.Stopped, CancellationToken.None);
        using (var editor = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var conflict = Assert.Throws<IOException>(() => fixture.Swap.PreserveOriginal(prepared, fixture.Stopped));
            Assert.Equal("configuration_file_in_use", conflict.Message);
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.False(Path.Exists(Path.Combine(prepared.WorkPath, "before")));
        }

        fixture.Swap.PreserveOriginal(prepared, fixture.Stopped);
        fixture.Swap.InstallCandidate(prepared, fixture.Stopped);
        fixture.Swap.RetireCandidate(prepared, fixture.Stopped);
        fixture.Swap.RestoreOriginal(prepared, fixture.Stopped);
        AssertOriginal(fixture);
    }

    [Theory(DisplayName = "Unexpected Bytes Or Physical Identity Changes Are Preserved Instead Of Moved Or Overwritten")]
    [InlineData("target-bytes")]
    [InlineData("target-identity")]
    [InlineData("child-identity")]
    [InlineData("unknown-work-entry")]
    [InlineData("wrong-parent-identity")]
    public void PreservesUnknownChanges(string fault)
    {
        var fixture = Create(fault == "child-identity" ? "directory" : "file", "directory");
        var targetPath = fixture.Plan.TargetPath;
        var checkedPath = fault == "child-identity" ? Path.Combine(targetPath, "nested", "配置") : targetPath;
        var prepared = fixture.Swap.Prepare(fixture.Plan, fixture.Stopped, CancellationToken.None);
        if (fault == "target-bytes") File.WriteAllText(targetPath, "foreign bytes");
        if (fault is "target-identity" or "child-identity")
        {
            var original = Path.Combine(fixture.Root, "preserved-original");
            File.Move(checkedPath, original);
            File.Copy(original, checkedPath);
        }
        if (fault == "unknown-work-entry") File.WriteAllText(Path.Combine(prepared.WorkPath, "unknown"), "preserve");
        if (fault == "wrong-parent-identity") prepared = prepared with { Plan = prepared.Plan with { ParentIdentity = PhysicalObjectIdentity.Read(fixture.RuntimeRoot) } };
        var target = fixture.Scanner.Capture(targetPath, CancellationToken.None);
        var identity = PhysicalObjectIdentity.Read(checkedPath);
        Assert.Throws<IOException>(() => fixture.Swap.PreserveOriginal(prepared, fixture.Stopped));
        Assert.Equal(target.Entries, fixture.Scanner.Capture(targetPath, CancellationToken.None).Entries);
        Assert.Equal(identity, PhysicalObjectIdentity.Read(checkedPath));
        Assert.False(Path.Exists(Path.Combine(prepared.WorkPath, "before")));
        if (fault == "unknown-work-entry") Assert.Equal("preserve", File.ReadAllText(Path.Combine(prepared.WorkPath, "unknown")));
    }

    [Fact(DisplayName = "An Actual Open Writer Prevents Preparation Before Any Adjacent Work Is Created")]
    public void RejectsOpenWriters()
    {
        var fixture = Create("file", "file");
        using var writer = new FileStream(fixture.Plan.TargetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Assert.Throws<IOException>(() => fixture.Swap.Prepare(fixture.Plan, fixture.Stopped, CancellationToken.None));
        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(fixture.Plan.TargetPath)!));
    }

    [Fact(DisplayName = "Unknown Changes After Installation Cannot Be Discarded During Restoration")]
    public void PreservesUnknownOutput()
    {
        var fixture = Create("directory", "directory");
        var prepared = fixture.Swap.Prepare(fixture.Plan, fixture.Stopped, CancellationToken.None);
        fixture.Swap.PreserveOriginal(prepared, fixture.Stopped);
        fixture.Swap.InstallCandidate(prepared, fixture.Stopped);
        var unknown = Path.Combine(fixture.Plan.TargetPath, "unknown-user-data");
        File.WriteAllText(unknown, "preserve");
        Assert.Throws<IOException>(() => fixture.Swap.RetireCandidate(prepared, fixture.Stopped));
        Assert.Throws<IOException>(() => fixture.Swap.RestoreOriginal(prepared, fixture.Stopped));
        Assert.Equal("preserve", File.ReadAllText(unknown));
        Assert.Equal(fixture.Plan.Before.Snapshot.Entries, fixture.Scanner.Capture(Path.Combine(prepared.WorkPath, "before"), CancellationToken.None).Entries);
    }

    [Theory(DisplayName = "A Workspace Receipt Cannot Authorize An Unrelated Or Incomplete Physical Site")]
    [InlineData("instance")]
    [InlineData("journal")]
    [InlineData("plan")]
    [InlineData("workspace")]
    [InlineData("candidate-inventory")]
    [InlineData("candidate-aliases-original")]
    public void RejectsUnboundReceipts(string fault)
    {
        var fixture = Create("file", "directory");
        var prepared = fixture.Swap.Prepare(fixture.Plan, fixture.Stopped, CancellationToken.None);
        var codec = new ConfigurationWorkspaceCodec();
        var document = JsonNode.Parse(codec.Encode(prepared, new string('a', 64)).GetRawText())!.AsObject();
        if (fault == "instance") document["instanceId"] = Guid.NewGuid().ToString("D");
        if (fault == "journal") document["journalId"] = Guid.NewGuid().ToString("D");
        if (fault == "plan") document["planDigest"] = new string('b', 64);
        if (fault == "workspace") document["workPath"] = fixture.Root;
        if (fault == "candidate-inventory") document["candidateObjects"] = new JsonArray();
        if (fault == "candidate-aliases-original") document["candidateObjects"]![0]!["identity"] =
            JsonSerializer.SerializeToNode(fixture.Plan.Before.OriginalIdentity, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var input = JsonSerializer.SerializeToElement(document);
        Assert.Throws<IOException>(() => codec.Decode(input, fixture.Plan, new string('a', 64)));
        Assert.Equal(fixture.Plan.Before.Snapshot.Entries, fixture.Scanner.Capture(fixture.Plan.TargetPath, CancellationToken.None).Entries);
    }

    private static void AssertOriginal(Fixture fixture)
    {
        var restored = fixture.Scanner.Capture(fixture.Plan.TargetPath, CancellationToken.None);
        Assert.Equal(fixture.Plan.Before.Snapshot.Shape, restored.Shape);
        Assert.Equal(fixture.Plan.Before.Snapshot.Entries, restored.Entries);
        Assert.Equal(fixture.Plan.Before.OriginalObjects, PhysicalTreeIdentity.Capture(fixture.Plan.TargetPath, restored));
    }

    private static Fixture Create(string before, string candidate, Action<RuntimeInstance>? initialize = null)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new InvalidOperationException(), Guid.NewGuid().ToString("N"));
        var contracts = new ContractReader();
        var instance = new InstanceRoot(contracts).OpenOrCreate(Path.Combine(root, "runtime"));
        if (OperatingSystem.IsWindows())
        {
            using var lease = InstanceLease.Acquire(instance, contracts);
            _ = NexusStateDatabase.OpenOrCreate(instance, lease);
        }
        initialize?.Invoke(instance);
        var parent = Path.Combine(root, "configuration");
        Directory.CreateDirectory(parent);
        var target = Path.Combine(parent, "target");
        var input = Path.Combine(root, "input");
        Prepare(target, before, [0, 1, 255]);
        Prepare(input, candidate, [255, 1, 0]);
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var archive = new RuntimeTreeTransfer(scanner, blobs);
        var plan = new FrozenConfigurationExchange(instance.InstanceId, Guid.NewGuid(), Guid.NewGuid(), JournalKind.ConfigExchange,
            target, PhysicalObjectIdentity.Read(parent), archive.Capture(target, CancellationToken.None), archive.Capture(input, CancellationToken.None));
        return new(root, instance.RuntimeRoot, plan, new(instance.InstanceId, plan.JournalId, true, WriterState.Stopped),
            scanner, archive, new(scanner, archive), new(instance, blobs));
    }

    private static void Prepare(string path, string shape, byte[] bytes)
    {
        if (shape == "file") File.WriteAllBytes(path, bytes);
        if (shape != "directory") return;
        Directory.CreateDirectory(Path.Combine(path, "nested", "empty"));
        File.WriteAllBytes(Path.Combine(path, "nested", "配置"), bytes);
    }

    private sealed record Fixture(string Root, string RuntimeRoot, FrozenConfigurationExchange Plan, ConfigurationWriterObservation Stopped,
        FileTreeScanner Scanner, RuntimeTreeTransfer Archive, ConfigurationSwap Swap, ConfigurationPlanCodec Plans)
    {
        internal BlobReference PersistPlan()
        {
            using var frozen = Plans.Freeze(Plan);
            return frozen.Reference;
        }
    }
}
