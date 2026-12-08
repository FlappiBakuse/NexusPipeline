using NexusPipeline.Platform.Execution;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RunControllerTests
{
    private const string Raw = "{\"tasks\":{\"one\":true,\"new\":false},\"count\":41}";
    private const string Normalized = "{\"tasks\":{\"one\":false,\"new\":false},\"count\":41}";
    private const string Initial = "{\"tasks\":{\"one\":false},\"count\":17}";

    [Fact]
    public async Task KeepsTrustedOriginalsUntilRestoredAndIgnoresManifestPaths()
    {
        await using var fixture = new ControllerFixture();
        var runId = Guid.Parse(fixture.Base.Execution.Plan.ReadWire().RunId);
        var instance = fixture.Base.Source.Instance;
        var path = Path.Combine(new RuntimeLayout(instance).Backups, "active_" + runId.ToString("N")[..8]);
        await fixture.StartAsync();
        var directory = Path.Combine(path, "files");
        Assert.Equal(fixture.Base.Request.Resources.Length, Directory.GetFileSystemEntries(directory).Length);
        using (var database = fixture.Base.Lease.OpenState().Open())
        using (var command = DatabaseConnections.Command(database, null, """
            SELECT backup_complete FROM active_backups WHERE run_id=$0;
            """, runId.ToString("D")))
            Assert.Equal(1L, command.ExecuteScalar());

        var unrelated = Path.Combine(fixture.Base.Source.Root, "unrelated.txt");
        File.WriteAllText(unrelated, "keep original");
        File.WriteAllBytes(Path.Combine(path, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(new { target = unrelated }));
        await fixture.FinishAsync(Guid.NewGuid());
        fixture.Base.VerifyOriginal();
        Assert.Equal("keep original", File.ReadAllText(unrelated));
        Assert.False(Directory.Exists(path));
        using var state = fixture.Base.Lease.OpenState().Open();
        using var remaining = DatabaseConnections.Command(state, null, "SELECT count(*) FROM active_backups WHERE run_id=$0;", runId.ToString("D"));
        Assert.Equal(0L, remaining.ExecuteScalar());
    }

    [Fact]
    public async Task IncompleteBackupPreservesBothTheActiveTreeAndItsOriginalCopy()
    {
        await using var fixture = new ControllerFixture();
        var runId = Guid.Parse(fixture.Base.Execution.Plan.ReadWire().RunId);
        await fixture.StartAsync();
        var source = fixture.Base.Source;
        var resource = fixture.Base.Request.Resources[0];
        var target = resource.Target.TargetPath;
        var directory = Path.Combine(new RuntimeLayout(source.Instance).Backups, "active_" + runId.ToString("N")[..8], "files");
        var original = Path.Combine(directory, resource.JournalId.ToString("N"));
        var before = ConfigurationFileTree.Capture(original, default, null, false);
        var active = ConfigurationFileTree.Capture(target, default, null, false);
        Assert.NotEmpty(before);
        Assert.Equal(Raw, File.ReadAllText(Path.Combine(target, "tasks.json")));
        var state = fixture.Base.Lease.OpenState();
        SetComplete(complete: false);
        try
        {
            var backups = new ActiveRunBackups(source.Instance, fixture.Base.Lease);
            Assert.Equal("configuration_backup_incomplete", Assert.Throws<IOException>(() => backups.Verify(resource.JournalId, target)).Message);
            Assert.Equal(before, ConfigurationFileTree.Capture(original, default, null, false));
            Assert.Equal(active, ConfigurationFileTree.Capture(target, default, null, false));
        }
        finally { SetComplete(complete: true); }

        await fixture.FinishAsync(Guid.NewGuid(), interrupted: true);
        fixture.Base.VerifyOriginal();

        void SetComplete(bool complete) => state.Write((connection, transaction) =>
            DatabaseConnections.Execute(connection, transaction, "UPDATE active_backups SET backup_complete=$0 WHERE run_id=$1;", complete, runId),
            durable: true);
    }

    [Fact]
    public async Task DamagedBackupPreservesTheAdjacentOriginalAndActiveConfiguration()
    {
        await using var fixture = new ControllerFixture();
        await fixture.StartAsync();
        var runId = Guid.Parse(fixture.Base.Execution.Plan.ReadWire().RunId);
        var resource = fixture.Base.Request.Resources[0];
        var target = resource.Target.TargetPath;
        var before = Path.Combine(Path.GetDirectoryName(target)!, ".nexus-" + resource.JournalId.ToString("D"), "before");
        var copy = Path.Combine(new RuntimeLayout(fixture.Base.Source.Instance).Backups, "active_" + runId.ToString("N")[..8],
            "files", resource.JournalId.ToString("N"));
        var backup = Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories).First();
        _ = await fixture.Controller.StopWriterAsync(TimeSpan.FromSeconds(20));
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        var adjacent = scanner.Capture(before, default);
        var active = scanner.Capture(target, default);
        var adjacentId = PhysicalObjectIdentity.Read(before);
        var activeId = PhysicalObjectIdentity.Read(target);
        Assert.Equal(FileObjectKind.Directory, adjacent.Shape);
        try
        {
            File.WriteAllText(backup, "damaged backup");
            await Assert.ThrowsAnyAsync<IOException>(() => fixture.FinishAsync(Guid.NewGuid(), interrupted: true));
            Assert.Equal(adjacent.Entries, scanner.Capture(before, default).Entries);
            Assert.Equal(active.Entries, scanner.Capture(target, default).Entries);
            Assert.Equal(adjacentId, PhysicalObjectIdentity.Read(before));
            Assert.Equal(activeId, PhysicalObjectIdentity.Read(target));
        }
        finally { fixture.PreserveStoppedScene(); }
    }

    [Fact]
    public async Task PreservesExternalChangesAfterTheWriterStops()
    {
        await using var fixture = new ControllerFixture();
        await fixture.StartAsync();
        _ = await fixture.Controller.StopWriterAsync(TimeSpan.FromSeconds(20));
        var runId = Guid.Parse(fixture.Base.Execution.Plan.ReadWire().RunId);
        var resource = fixture.Base.Request.Resources[0];
        var active = Path.Combine(resource.Target.TargetPath, "tasks.json");
        var directory = Path.Combine(new RuntimeLayout(fixture.Base.Source.Instance).Backups, "active_" + runId.ToString("N")[..8]);
        var backup = Path.Combine(directory, "files", resource.JournalId.ToString("N"));
        var original = ConfigurationFileTree.Capture(backup, default, null, false);
        var modified = Raw.Replace("41", "42", StringComparison.Ordinal);
        var time = File.GetLastWriteTimeUtc(active);
        File.WriteAllText(active, modified);
        File.SetLastWriteTimeUtc(active, time);
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => fixture.FinishAsync(Guid.NewGuid(), interrupted: true));
            Assert.Equal(modified, File.ReadAllText(active));
            Assert.Equal(original, ConfigurationFileTree.Capture(backup, default, null, false));
        }
        finally { fixture.PreserveStoppedScene(); }
    }

    [Fact(DisplayName = "The Actual Timer Saves Both Normalized Resources While The Live Writer And Borrow Retain Ownership Until Finish")]
    public async Task PublishesSampledResources()
    {
        await using var fixture = new ControllerFixture();
        await fixture.StartAsync(); fixture.Root.Dispose();
        AssertBlocked(fixture); AssertPendingClaims(fixture);
        await Task.Delay(TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => fixture.Revisions().All(item => item.Revision == 2));
        Assert.Null(fixture.Controller.SynchronizationFailureCode);
        AssertSaved(fixture, 2, Normalized); AssertRaw(fixture);
        Assert.True(fixture.Controller.Read().SyncOrdinal >= 1);
        AssertBlocked(fixture);
        var result = await fixture.FinishAsync(Guid.NewGuid());
        Assert.Equal(ConfigurationRunPhase.Completed, result.Session.Phase);
        AssertSaved(fixture, 2, Normalized); fixture.Base.VerifyOriginal();
        Assert.Empty(fixture.Base.Index.Current.ResourceHolds);
        var admitted = fixture.Base.Resources.TryAcquire(Guid.NewGuid(), fixture.Root.Claims);
        using var lease = Assert.IsType<ResourceOperationLease>(admitted.Lease);
        Assert.Equal(ResourceLeaseDenial.None, admitted.Denial);
    }

    [Fact(DisplayName = "A Generic Run With Auto Sync Disabled Keeps Both Snapshots After Real Fifteen Second Execution And Finish")]
    public async Task HonorsDisabledSynchronization()
    {
        await using var fixture = new ControllerFixture(autoSync: false);
        await fixture.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(15));
        AssertSaved(fixture, 1, Initial); AssertRaw(fixture);
        Assert.Equal(0, fixture.Controller.Read().SyncOrdinal);
        var result = await fixture.FinishAsync(Guid.NewGuid());
        Assert.All(result.Items, item => Assert.Equal("configuration_sync_disabled", item.ReasonCode));
        AssertSaved(fixture, 1, Initial); fixture.Base.VerifyOriginal();
        Assert.Null(fixture.Controller.SynchronizationFailureCode);
        Assert.Empty(fixture.Base.Index.Current.ResourceHolds);
    }

    private static void AssertRaw(ControllerFixture fixture) => Assert.All(fixture.Base.Request.Resources,
        resource => Assert.Equal(Raw, File.ReadAllText(Path.Combine(resource.Target.TargetPath, "tasks.json"))));
    private static void AssertSaved(ControllerFixture fixture, long revision, string value) => Assert.All(fixture.Revisions(), saved =>
    { Assert.Equal(revision, saved.Revision); Assert.Equal(value, fixture.Base.Read(saved.Tree)); });
    private static void AssertBlocked(ControllerFixture fixture)
    {
        var admission = fixture.Base.Resources.TryAcquire(Guid.NewGuid(), fixture.Root.Claims);
        using var unexpected = admission.Lease;
        Assert.Null(admission.Lease); Assert.Equal(ResourceLeaseDenial.HostUnavailable, admission.Denial);
    }
    private static void AssertPendingClaims(ControllerFixture fixture)
    {
        var holds = fixture.Base.Index.Current.ResourceHolds.Where(item => item.Owner == RecoveryHoldOwner.ConfigurationOperations).ToArray();
        foreach (var claim in fixture.Root.Claims)
        {
            var hold = Assert.Single(holds, item => item.OperationId == fixture.Base.Owner && item.ResourceKey == claim.ResourceKey);
            Assert.Equal(claim.Mode, hold.Mode);
        }
    }
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition() && deadline.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
        Assert.True(condition(), "The actual run monitor did not reach its expected durable state");
    }

    [SupportedOSPlatform("windows")]
    private sealed class ControllerFixture : IAsyncDisposable
    {
        internal ConfigurationRunFixture Base { get; }
        internal ResourceOperationLease Root { get; }
        internal PreparedConfigurationRun Prepared { get; }
        internal ConfigurationRunController Controller { get; }
        private bool _finished;
        private bool _preserved;

        internal ControllerFixture(bool autoSync = true, bool updateAtFinish = true)
        {
            Base = new(additional: true, nativeWriter: true, updateAtFinish: updateAtFinish);
            var request = Base.Request with { AutoSyncEnabled = autoSync, SyncInitially = autoSync, SyncAtFinish = autoSync && updateAtFinish };
            Root = Base.Acquire(request);
            Prepared = Base.Preparation.Prepare(Root, Base.Owner, Base.Execution.Plan, Base.StepId, request, default);
            var parent = Base.Parent(Prepared); Base.Accept(parent);
            var session = Guid.NewGuid(); var parentId = Guid.Parse(parent.JournalId);
            new ConfigurationRunStore(Base.Source.Instance, Base.Source.Database, new()).Begin(
                ConfigurationRunStore.BeginIdentity(session, ConfigurationRunFixture.Subject, parentId, Base.StepId, Prepared),
                parentId, Base.StepId, Prepared, DateTimeOffset.UtcNow);
            Controller = new(Base.Source.Instance, Base.Source.Database, new(), Base.Lease, Base.Index, session, ConfigurationRunFixture.Subject, Prepared);
        }

        internal async Task StartAsync()
        {
            var identity = Controller.Start(null);
            var report = await OwnedCrashProcess.ReadReportAsync(Base.NativeReport);
            Assert.Equal(identity.ProcessId, report.GetProperty("processId").GetInt32());
        }
        internal ConfigurationRevision[] Revisions()
        {
            var store = new ProfileSnapshotService.Revisions(Base.Source.Instance, Base.Source.Database, new());
            return Base.Request.Resources.Select(resource => store.Read(resource.Target.Address)!).ToArray();
        }
        internal FrozenJobClosure[] ClosedWriters()
        {
            using var connection = NexusPipeline.TestFixtures.DatabaseFixtureConnection.Open(new SqliteConnectionStringBuilder
                { DataSource = Base.Source.Database.DatabasePath, Pooling = false }.ToString());
            connection.Open(); using var command = connection.CreateCommand();
            command.CommandText = "SELECT c.journal_id,c.writer_id,c.job_name,j.session_id FROM main.journal_writer_job_closures c JOIN main.journal_writer_jobs j " +
                "ON j.journal_id=c.journal_id AND j.writer_id=c.writer_id AND j.job_name=c.job_name;";
            var keys = new List<(Guid Journal, Guid Writer, string Job, int Session)>();
            using (var rows = command.ExecuteReader())
                while (rows.Read()) keys.Add((Guid.Parse(rows.GetString(0)), Guid.Parse(rows.GetString(1)), rows.GetString(2), rows.GetInt32(3)));
            var store = new JobClosureStore(Base.Source.Instance, Base.Source.Database, new());
            return keys.Select(key => store.Read(key.Journal, key.Writer, key.Job, key.Session)!).ToArray();
        }
        internal async Task<RunSyncResult> FinishAsync(Guid operation, bool interrupted = false)
        {
            var result = await Controller.FinishAsync(operation, interrupted); _finished = true; return result;
        }
        internal void PreserveStoppedScene()
        {
            _preserved = true;
            Controller.ReleaseStoppedRecovery();
            _finished = true;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_finished) await FinishAsync(Guid.NewGuid(), interrupted: true);
                Controller.Dispose();
            }
            finally { Prepared.Dispose(); Root.Dispose(); Base.Dispose(verifyRestored: !_preserved); }
        }
    }
}
