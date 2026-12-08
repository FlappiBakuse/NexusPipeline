using ExecutionTarget = NexusPipeline.Core.Execution.ExecutionTarget;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class StartSourceTests
{
    [Theory(DisplayName = "The Original Host Retry Approval And Backoff Round Trip Through The Existing Revisioned Settings Owner")]
    [InlineData(false)]
    [InlineData(true)]
    public void PersistsRetryApproval(bool approved)
    {
        using var fixture = new ExecutionAdmissionFixture(); var source = fixture.Source;
        var before = source.Settings.Read();
        Assert.False(before.Values.AutomaticRetry.Enabled);
        var change = new HostSettingsChange(before.Revision, before.Values with { AutomaticRetry = new(approved, 7) });
        var result = source.Settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "retry-settings", change), change, DateTimeOffset.UtcNow);
        Assert.Equal(new AutomaticRetryPreferences(approved, 7), result.Saved.Values.AutomaticRetry);
        using var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        Assert.Equal(HostSettings.Default.AutomaticRetry, HostSettingsRows.Read(connection, transaction, before.Revision).Values.AutomaticRetry);
    }

    [Theory(DisplayName = "The Actual Accept Transaction Binds Every Original Target To Its Immutable Attempt Request")]
    [InlineData("binding")]
    [InlineData("script")]
    [InlineData("script-user")]
    [InlineData("queue")]
    public void BindsTargetSources(string kind)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        ExecutionTarget target = kind switch
        {
            "binding" => new BindingTarget(source.OtherBinding),
            "script" => new ScriptTarget(source.OtherScriptId),
            "script-user" => new ScriptUserTarget(source.OtherScriptId, source.UserB),
            _ => new QueueTarget(source.QueueId)
        };
        var request = source.Request(target); var operation = Guid.NewGuid(); const string subject = "start-source-fixture";
        var accepted = fixture.Service.Start(operation, subject, request, DateTimeOffset.UtcNow);
        using var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var frozen = ExecutionStartStore.Read(connection, transaction, operation);
        Assert.Equal(request, frozen.Request); Assert.Equal(subject, frozen.Identity.SubjectId);
        Assert.Equal(accepted.JournalId, frozen.JournalId);
        var attempt = new AttemptPlanCodec(source.Instance, new(), new(source.Instance, new())).Read(accepted.Plan).ReadWire();
        ExecutionStartStore.RequireAttempt(frozen, attempt);
        Assert.Equal(attempt.RunId, frozen.RunId.ToString("D"));
        var count = fixture.Count("operations");
        Assert.False(fixture.Service.Start(operation, subject, request, DateTimeOffset.UtcNow).Acceptance.IsNew);
        Assert.Equal(count, fixture.Count("operations"));
        ExecutionStartStore.VerifyInventory(source.Instance, source.Database, new());
    }

    [Fact(DisplayName = "A Real Sql Source Failure Rolls Back The Original Start And Cannot Leave An Accepted Operation Without Its Source")]
    public void RevertsSourceFailure()
    {
        using var fixture = new ExecutionAdmissionFixture(); var source = fixture.Source;
        var operation = Guid.NewGuid(); var before = fixture.Counts();
        fixture.Execute("CREATE TRIGGER main.fail_start_source BEFORE UPDATE OF execution_request_json ON operations BEGIN SELECT RAISE(ABORT,'source-fixture'); END;");
        try
        {
            Assert.Throws<SqliteException>(() => fixture.Service.Start(operation, "source-rollback",
                source.Request(new BindingTarget(source.OtherBinding)), DateTimeOffset.UtcNow));
            Assert.Equal(before, fixture.Counts()); Assert.Equal(0, fixture.Count("operations WHERE execution_run_id IS NOT NULL"));
            Assert.Equal(0, fixture.Count("journal_writer_job_roots"));
        }
        finally { fixture.Execute("DROP TRIGGER main.fail_start_source;"); }
        var actual = fixture.Service.Start(operation, "source-rollback", source.Request(new BindingTarget(source.OtherBinding)), DateTimeOffset.UtcNow);
        Assert.True(actual.Acceptance.IsNew); Assert.Equal(1, fixture.Count("operations WHERE execution_run_id IS NOT NULL"));
    }

    [Theory(DisplayName = "Read Only Startup Rejects Orphaned Or Changed Source Metadata Without Repairing The Original Database")]
    [InlineData("source")]
    [InlineData("run")]
    [InlineData("digest")]
    public async Task PreservesChangedSources(string field)
    {
        using var fixture = new ExecutionAdmissionFixture(); var source = fixture.Source;
        var accepted = fixture.Service.Start(Guid.NewGuid(), "source-diagnostic",
            source.Request(new BindingTarget(source.OtherBinding)), DateTimeOffset.UtcNow);
        var consumer = new ExecutionRunner(source.Instance, source.Database, new(), source.Lease,
            fixture.Resources, fixture.Index, fixture.Inbox, null, null, null);
        var receipt = Assert.IsType<AttemptReceipt>(await consumer.RunNextAsync(default));
        Assert.Equal(accepted.JournalId, receipt.JournalId);
        source.Lease.Dispose();
        var admission = new DomainDatabaseInspection(source.Instance, new());
        var verified = NexusStateDatabase.OpenExisting(source.Instance, Path.Combine(source.Root, "valid-source-copy"), admission, null);
        Assert.Equal(source.Database.DatabasePath, verified.DatabasePath);
        using (var connection = DatabaseConnections.Open(verified.DatabasePath, readOnly: true, allowPooling: true))
        using (var read = DatabaseConnections.BeginRead(connection))
            Assert.Equal(accepted.JournalId, ExecutionStartStore.Read(connection, read, accepted.Acceptance.OperationId).JournalId);
        fixture.Execute(field switch
        {
            "source" => "UPDATE main.operations SET execution_request_json=NULL WHERE operation_kind='execution.start';",
            "run" => $"UPDATE main.operations SET execution_run_id='{Guid.NewGuid():D}' WHERE operation_kind='execution.start';",
            _ => "UPDATE main.operations SET request_digest='" + new string('a', 64) + "' WHERE operation_kind='execution.start';"
        });
        var before = RuntimeFingerprint.CaptureDatabaseFiles(source.Database.DatabasePath, DatabaseDomain.All, includeTransientWalMetadata: false);
        Assert.NotEmpty(before);
        Assert.Equal("execution_start_source_unbound", Assert.Throws<IOException>(() =>
            NexusStateDatabase.OpenExisting(source.Instance, Path.Combine(source.Root, "source-diagnostic-copy"), admission, null)).Message);
        Assert.Equal(before, RuntimeFingerprint.CaptureDatabaseFiles(source.Database.DatabasePath, DatabaseDomain.All, includeTransientWalMetadata: false));
    }

    [Theory(DisplayName = "The Existing Identity Owner Rejects Unknown Source Request Syntax")]
    [InlineData("kind")]
    [InlineData("id")]
    [InlineData("revision")]
    [InlineData("extra")]
    public void RejectsUnknownSyntax(string damage)
    {
        var request = new ExecutionSelectionRequest(new BindingTarget(Guid.NewGuid()), 7, 9);
        var bytes = ExecutionStartIdentity.Encode(request);
        var node = System.Text.Json.Nodes.JsonNode.Parse(bytes)!.AsObject();
        switch (damage)
        {
            case "kind": node["targetKind"] = "user"; break;
            case "id": node["ids"]![0] = Guid.Empty.ToString("D"); break;
            case "revision": node["expectedCatalogRevision"] = -1; break;
            default: node["unknown"] = true; break;
        }
        var changed = JsonSerializer.SerializeToUtf8Bytes(node);
        if (damage == "revision")
            Assert.Equal("execution_selection_request_invalid", Assert.Throws<ExecutionSelectionException>(() => ExecutionStartIdentity.Decode(changed)).Message);
        else
            Assert.Equal("execution_start_source_unbound", Assert.Throws<IOException>(() => ExecutionStartIdentity.Decode(changed)).Message);
    }
}
