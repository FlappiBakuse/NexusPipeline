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
        backups.Preserve(owner, [new(plan.JournalId, plan.TargetPath, plan.Before.Snapshot.Shape)]);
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

    [Fact(DisplayName = "Recording A Stop Again Keeps The First Fingerprint When External Bytes Change At The Same Length")]
    public void KeepsFirstStoppedFingerprint()
    {
        var fixture = Create("file", "file");
        var instance = new InstanceRoot(new()).OpenExisting(fixture.RuntimeRoot);
        using var lease = InstanceLease.Acquire(instance, new());
        var backups = new ActiveRunBackups(instance, lease);
        var owner = Guid.NewGuid();
        var plan = fixture.Plan;
        Directory.CreateDirectory(new RuntimeLayout(instance).Backups);
        backups.Preserve(owner, [new(plan.JournalId, plan.TargetPath, plan.Before.Snapshot.Shape)]);
        File.WriteAllBytes(plan.TargetPath, [7, 8, 9]);
        backups.RecordStoppedScene(owner, [plan.JournalId]);
        backups.RecordStoppedScene(owner, [plan.JournalId]);
        File.WriteAllBytes(plan.TargetPath, [9, 8, 7]);
        Assert.Equal("configuration_backup_scene_changed",
            Assert.Throws<IOException>(() => backups.RecordStoppedScene(owner, [plan.JournalId])).Message);
        Assert.Equal("configuration_backup_scene_changed",
            Assert.Throws<IOException>(() => backups.ResumeWriting(owner, [plan.JournalId])).Message);
        Assert.False(backups.MatchesStoppedScene(plan.JournalId, plan.TargetPath));
        Assert.Equal(new byte[] { 9, 8, 7 }, File.ReadAllBytes(plan.TargetPath));
        var backup = Path.Combine(new RuntimeLayout(instance).Backups, "active_" + owner.ToString("N")[..8], "files", plan.JournalId.ToString("N"));
        Assert.Equal(new byte[] { 0, 1, 255 }, File.ReadAllBytes(backup));
    }

    [Fact(DisplayName = "A Stopped Configuration Restores Its Durable Original After The Adjacent Copy Disappears")]
    public void ResumesStagedBackup()
    {
        var fixture = Create("file", "file");
        var instance = new InstanceRoot(new()).OpenExisting(fixture.RuntimeRoot);
        using var lease = InstanceLease.Acquire(instance, new());
        var backups = new ActiveRunBackups(instance, lease);
        var plan = fixture.Plan;
        var owner = Guid.NewGuid();
        Directory.CreateDirectory(new RuntimeLayout(instance).Backups);
        backups.Preserve(owner, [new(plan.JournalId, plan.TargetPath, plan.Before.Snapshot.Shape)]);
        var prepared = fixture.Swap.Prepare(plan, fixture.Stopped, default);
        fixture.Swap.PreserveOriginal(prepared, fixture.Stopped);
        fixture.Swap.InstallCandidate(prepared, fixture.Stopped);
        backups.RecordStoppedScene(owner, [plan.JournalId]);
        File.Delete(Path.Combine(prepared.WorkPath, "before"));

        void CopyBackup(string destination) => backups.StageOriginal(plan.JournalId, plan.TargetPath, destination);

        fixture.Swap.PrepareRestoration(prepared, fixture.Stopped, CopyBackup);
        var restarted = new ScriptConfigSwapService(fixture.Scanner, fixture.Archive);
        restarted.PrepareRestoration(prepared, fixture.Stopped, CopyBackup);
        restarted.RetireCandidate(prepared, fixture.Stopped);
        restarted.RestoreOriginal(prepared, fixture.Stopped);
        restarted.VerifyRestored(prepared, fixture.Stopped);
        backups.ReleaseRestored(plan.JournalId, plan.TargetPath);
        Assert.Equal(new byte[] { 0, 1, 255 }, File.ReadAllBytes(plan.TargetPath));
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
        FileTreeScanner Scanner, RuntimeTreeTransfer Archive, ScriptConfigSwapService Swap, ConfigurationPlanCodec Plans)
    {
        internal BlobReference PersistPlan()
        {
            using var frozen = Plans.Freeze(Plan);
            return frozen.Reference;
        }
    }
}
