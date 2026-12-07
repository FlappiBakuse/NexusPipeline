using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class WorkScopeTests
{
    [Theory(DisplayName = "Cleanup Rejects Unknown Journal Entries And Changed Operation Rows")]
    [InlineData("unknown-sibling")]
    [InlineData("operation-sql")]
    public async Task RechecksCleanupInputs(string change)
    {
        await using var fixture = await WorkCleanupFixture.CreateAsync();
        var owner = fixture.Original.Package.Catalog;
        var plan = fixture.DirectPage(Guid.NewGuid());
        var steps = plan.ExtensionWork!.Page.Indices.Select((_, index) => $"remove-{index:000}").ToArray();
        Assert.NotEmpty(steps);
        using var root = owner.Resources.TryAcquire(plan.OperationId, FileCleanupItems.Claims(plan)).Lease!;
        Assert.NotNull(root);
        using var prepared = await PreparedWorkCleanup.PrepareAsync(owner.Instance, owner.Database, owner.Lease,
            owner.Contracts, fixture.Original.Roots, owner.Resources, fixture.Original.Activator, root, plan, "local", true, default);
        var accepted = new FileCleanupAcceptance(owner.Instance, owner.Contracts, owner.Database, payloadRoots: fixture.Original.Roots, observer: null)
            .AcceptPrepared(prepared.Identity, prepared, DateTimeOffset.UtcNow);
        var archive = new FileTreeScanner(SnapshotBudget.Default);
        var before = archive.Capture(fixture.Workspace, default);
        var unknown = Path.Combine(owner.Instance.RuntimeRoot, "journals", fixture.Producer.Plan.JournalId.ToString("D"), "unknown.bin");
        byte[] unknownBytes = [8, 6, 4];
        if (change == "unknown-sibling")
            File.WriteAllBytes(unknown, unknownBytes);
        else
        {
            using var connection = DatabaseConnections.Open(owner.Database.DatabasePath, false, true);
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE main.operations SET status='accepted' WHERE operation_id=$operation;";
            command.Parameters.AddWithValue("$operation", fixture.Producer.Plan.OperationId.ToString("D"));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.ThrowsAny<IOException>(() => prepared.Execution.Require(plan));
        var after = archive.Capture(fixture.Workspace, default);
        Assert.Equal(before.Shape, after.Shape);
        Assert.Equal(before.Entries, after.Entries);
        if (change == "unknown-sibling") Assert.Equal(unknownBytes, File.ReadAllBytes(unknown));
        else
        {
            using var connection = DatabaseConnections.Open(owner.Database.DatabasePath, readOnly: true, allowPooling: true);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT status FROM main.operations WHERE operation_id=$operation;";
            command.Parameters.AddWithValue("$operation", fixture.Producer.Plan.OperationId.ToString("D"));
            Assert.Equal("accepted", command.ExecuteScalar());
        }
        var effects = new FileEffectOutbox(owner.Database).Read(plan.JournalId);
        Assert.Equal(steps, effects.Select(item => item.StepId).Order(StringComparer.Ordinal));
        Assert.All(effects, item => Assert.Equal(
            new FileEffect(plan.JournalId, item.StepId, FileEffectAction.RemoveOwned, FileEffectState.Pending, accepted.Plan.Sha256, null), item));
    }
}
