using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class MaintenancePendingTests
{
    [Fact(DisplayName = "Maintenance diagnostics retain the original stage and cleanup fault without sensitive exception text")]
    public void RecordsPrimaryAndCleanup()
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "maintenance-log-" + Guid.NewGuid().ToString("N"));
        var instance = new InstanceRoot(new()).OpenOrCreate(root);
        var operation = Guid.NewGuid();
        const string privateContent = "private_configuration_or_token";
        var error = new IOException("maintenance_helper_exited_before_ready", new InvalidOperationException(privateContent));
        MaintenanceDiagnostic.Record(instance, operation, "controller", "helper-ready", error,
            new UnauthorizedAccessException(privateContent), 23);
        MaintenanceDiagnostic.Record(instance, operation, "controller", "helper-ready", error, null, default);
        var directory = Path.Combine(instance.RuntimeRoot, "data", "logs", "host");
        var file = Assert.Single(Directory.EnumerateFiles(directory, "maintenance-????-??-??.log"));
        var text = File.ReadAllText(file);
        var lines = File.ReadAllLines(file);
        Assert.Equal(2, lines.Length);
        using var document = JsonDocument.Parse(lines[0]);
        var record = document.RootElement;
        Assert.Equal(operation, record.GetProperty("operationId").GetGuid());
        Assert.Equal("controller", record.GetProperty("component").GetString());
        Assert.Equal("helper-ready", record.GetProperty("stage").GetString());
        Assert.Equal(23, record.GetProperty("exitCode").GetInt32());
        Assert.Equal(nameof(IOException), record.GetProperty("errorType").GetString());
        Assert.Contains(nameof(InvalidOperationException), record.GetProperty("causes").GetRawText());
        Assert.Contains(nameof(UnauthorizedAccessException), record.GetProperty("cleanup").GetRawText());
        Assert.DoesNotContain(privateContent, text);
    }

    [Theory(DisplayName = "Maintenance Metadata Queries And Generic Operation Queries Respect Subjects Without An Initial Journal")]
    [InlineData(false)]
    [InlineData(true)]
    public void BindsMaintenanceSubjects(bool cancel)
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        var row = Seed(fixture);
        using var lease = InstanceLease.Acquire(fixture.Instance, new());
        var store = Store(fixture, lease);
        if (cancel) Assert.Equal(HostUpdateState.Cancelled, store.Cancel(row.Identity.OperationId, row.Identity.SubjectId)!.State);
        var operations = new OperationQueryService(fixture.Instance, lease, fixture.Database);
        var generic = operations.Read(row.Identity.OperationId, row.Identity.SubjectId)!;
        Assert.Null(generic.InitialJournalId);
        Assert.Equal(cancel ? "completed" : "accepted", generic.Status);
        Assert.Null(operations.Read(row.Identity.OperationId, "another-subject"));
        Assert.Null(store.Read(row.Identity.OperationId, "another-subject"));
        Assert.Equal(cancel ? HostUpdateState.Cancelled : HostUpdateState.Pending, store.Read(row.Identity.OperationId, row.Identity.SubjectId)!.State);
        Assert.Empty(new OperationRecoveryStore(fixture.Database).ReadSnapshot().Journals);
        MaintenancePendingInventory.VerifyReadOnly(fixture.Instance, fixture.Database, new(), fixture.Roots);
    }

    [Fact(DisplayName = "Cancelling An Unhanded Pending Update Is Idempotent And Creates No Journal Effect Or File Change")]
    public void CancelsUnhandedUpdates()
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        var row = Seed(fixture);
        using var lease = InstanceLease.Acquire(fixture.Instance, new()); var store = Store(fixture, lease);
        var first = store.Cancel(row.Identity.OperationId, row.Identity.SubjectId);
        Assert.Equal(first, store.Cancel(row.Identity.OperationId, row.Identity.SubjectId));
        var registry = new OperationRecoveryStore(fixture.Database).ReadSnapshot();
        Assert.Empty(registry.Journals); Assert.Empty(registry.Isolations); Assert.Empty(registry.FileEffects);
        Assert.Equal(fixture.Plan.Before.Snapshot.Entries, fixture.Scanner.Capture(fixture.Plan.TargetPath, default).Entries);
        Assert.Equal(fixture.Plan.Before.OriginalObjects, PhysicalTreeIdentity.Capture(fixture.Plan.TargetPath,
            fixture.Scanner.Capture(fixture.Plan.TargetPath, default)));
    }

    [Fact(DisplayName = "A Registered Starting Update Cannot Be Cancelled Or Rewritten As An Unattempted Pending Update")]
    public void RejectsStartedCancellation()
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        var row = Seed(fixture); var handoff = Guid.NewGuid();
        fixture.Database.Write((connection, transaction) =>
        {
            MaintenanceOperationRows.MarkStarting(connection, transaction, row, handoff);
            var plan = fixture.Plan;
            OperationRecoveryStore.RegisterInside(connection, transaction,
                new(plan.JournalId, plan.OperationId, JournalKind.UpdateApply, JournalPhase.Prepared, 1, row.Plan.RelativePath, row.Plan.Sha256, plan.ResourceKeys),
                PayloadFileIntents.Create(plan, row.Plan.Sha256), JournalWriterRegistration.CurrentWriter, default);
            return true;
        }, false);
        using var lease = InstanceLease.Acquire(fixture.Instance, new()); var store = Store(fixture, lease);
        Assert.Throws<IOException>(() => store.Cancel(row.Identity.OperationId, row.Identity.SubjectId));
        var actual = store.Read(row.Identity.OperationId, row.Identity.SubjectId)!;
        Assert.Equal(HostUpdateState.Starting, actual.State); Assert.Equal(fixture.Plan.JournalId, actual.JournalId);
        using var connection = DatabaseConnections.Open(fixture.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        Assert.Equal(handoff, MaintenanceOperationRows.ReadOwned(connection, transaction, row.Identity.OperationId, row.Identity.SubjectId)!.HandoffId);
        transaction.Commit();
    }

    [Fact(DisplayName = "A Failed Pending Metadata Insert Rolls Back Its Accepted Operation And Does Not Create An Effect Journal")]
    public void RevertsPendingFailure()
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        using var frozen = fixture.Codec.Freeze(fixture.Plan);
        var source = new UpdateSourceCodec(fixture.Instance, new()).ReadMetadata(fixture.Plan.MaintenanceSource!, null);
        var identity = UpdateRequestIdentity.FromSource(source, "local");
        Assert.Throws<IOException>(() => fixture.Database.Write<bool>((connection, transaction) =>
        {
            OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow);
            MaintenanceOperationRows.InsertPending(connection, transaction, identity, frozen.Reference, fixture.Plan.MaintenanceSource!);
            throw new IOException("controlled-pending-failure");
        }, false));
        using var connection = DatabaseConnections.Open(fixture.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        Assert.Null(OperationRows.ReadOwned(connection, transaction, identity.OperationId, identity.SubjectId));
        Assert.Empty(MaintenanceOperationRows.ReadAll(connection, transaction)); transaction.Commit();
        Assert.Empty(new OperationRecoveryStore(fixture.Database).ReadSnapshot().Journals);
    }

    [Fact(DisplayName = "Pending Startup Inventory Rejects An Accepted Maintenance Operation Without Its Only Owner Metadata")]
    public void RequiresOwnerMetadata()
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        var source = new UpdateSourceCodec(fixture.Instance, new()).ReadMetadata(fixture.Plan.MaintenanceSource!, null);
        fixture.Database.Accept(UpdateRequestIdentity.FromSource(source, "local"), DateTimeOffset.UtcNow);
        Assert.Throws<IOException>(() => MaintenancePendingInventory.VerifyReadOnly(fixture.Instance, fixture.Database, new(), fixture.Roots));
    }

    [Theory(DisplayName = "Actual Prepared Recovery Projects Maintenance Terminal State Together With Its Original Journal")]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectsTerminalRecovery(bool unknownWriter)
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        var row = Seed(fixture);
        fixture.Database.Write((connection, transaction) =>
        {
            MaintenanceOperationRows.MarkStarting(connection, transaction, row, Guid.NewGuid());
            var plan = fixture.Plan;
            OperationRecoveryStore.RegisterInside(connection, transaction,
                new(plan.JournalId, plan.OperationId, JournalKind.UpdateApply, JournalPhase.Prepared, 1, row.Plan.RelativePath, row.Plan.Sha256, plan.ResourceKeys),
                PayloadFileIntents.Create(plan, row.Plan.Sha256), JournalWriterRegistration.CurrentWriter, default);
            return true;
        }, false);
        var result = unknownWriter ? fixture.Recover(id => new(fixture.Instance.InstanceId, id, false, NexusPipeline.Core.Execution.WriterState.Unknown)) : fixture.Recover();
        Assert.Equal(unknownWriter ? JournalRecoveryResult.Quarantined : JournalRecoveryResult.NotExecuted, result);
        using var lease = InstanceLease.Acquire(fixture.Instance, new()); var store = Store(fixture, lease);
        Assert.Equal(unknownWriter ? HostUpdateState.Quarantined : HostUpdateState.Completed, store.Read(row.Identity.OperationId, row.Identity.SubjectId)!.State);
        Assert.Equal<HostUpdateOutcome?>(unknownWriter ? null : HostUpdateOutcome.NotExecuted, store.Read(row.Identity.OperationId, row.Identity.SubjectId)!.Outcome);
        Assert.Equal(unknownWriter ? "accepted" : "completed", new OperationQueryService(fixture.Instance, lease, fixture.Database)
            .Read(row.Identity.OperationId, row.Identity.SubjectId)!.Status);
        MaintenancePendingInventory.VerifyReadOnly(fixture.Instance, fixture.Database, new(), fixture.Roots);
        Assert.Equal(fixture.Plan.Before.Snapshot.Entries, fixture.Scanner.Capture(fixture.Plan.TargetPath, default).Entries);
    }

    [Fact(DisplayName = "Actual Content Cleanup Retains An Unhanded Pending Archive And Both Trees Without An Effect Journal")]
    public void ProtectsPendingContent()
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        _ = Seed(fixture);
        var blobs = new RuntimePayloadStore(fixture.Instance, new());
        var source = new UpdateSourceCodec(fixture.Instance, new()).ReadMetadata(fixture.Plan.MaintenanceSource!, null);
        foreach (var content in fixture.Plan.Before.Contents.Concat(fixture.Plan.Candidate.Contents).Append(source.Archive))
            blobs.Verify(content);
        Assert.Empty(new OperationRecoveryStore(fixture.Database).ReadSnapshot().Journals);
    }

    private static MaintenancePendingStore Store(PayloadTestFixture fixture, InstanceLease lease)
    {
        var recovery = new RecoveryIndex(); recovery.PublishVerified(0, 1, []);
        var resources = new ResourceLeaseManager(new(recovery, TimeProvider.System));
        return new(fixture.Instance, fixture.Database, lease, resources, new(), fixture.Roots, UpdateSourceSeed.Verifier(new()));
    }

    private static MaintenanceOperationRow Seed(PayloadTestFixture fixture)
    {
        using var frozen = fixture.Codec.Freeze(fixture.Plan);
        var source = new UpdateSourceCodec(fixture.Instance, new()).ReadMetadata(fixture.Plan.MaintenanceSource!, null);
        var identity = UpdateRequestIdentity.FromSource(source, "local");
        return fixture.Database.Write((connection, transaction) =>
        {
            OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow);
            MaintenanceOperationRows.InsertPending(connection, transaction, identity, frozen.Reference, fixture.Plan.MaintenanceSource!);
            return MaintenanceOperationRows.ReadOwned(connection, transaction, identity.OperationId, identity.SubjectId)!;
        }, false);
    }
}
