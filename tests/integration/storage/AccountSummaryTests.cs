using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Records;
using NexusPipeline.Host.Control.Automation;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Records;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class AccountSummaryTests
{
    [Theory]
    [InlineData("bad", "warn")]
    [InlineData("bad", "ok")]
    [InlineData("warn", "ok")]
    public void RanksBindingHistory(string olderTone, string newerTone)
    {
        using var fixture = new ExecutionAdmissionFixture(); var source = fixture.Source;
        var bindings = Specialized(fixture);
        var older = RecordStoreFixture.Record(101, source.QueueId);
        var newer = RecordStoreFixture.Record(201, source.QueueId);
        AddBinding(source.Lease.OpenState(), older, bindings[0], olderTone);
        AddBinding(source.Lease.OpenState(), newer, bindings[1], newerTone);
        var result = Read(fixture).GetProperty("items").EnumerateArray().Single(item => item.GetProperty("userId").GetGuid() == source.UserB);
        Assert.Equal(olderTone, result.GetProperty("summaryTone").GetString());
        Assert.Equal(older.FinalAttempt.RunId, result.GetProperty("runId").GetGuid());
        Assert.Equal(2, result.GetProperty("bindings").GetArrayLength());
        Assert.Equal(0, result.GetProperty("activeCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("nextRunAt").ValueKind);
    }

    [Fact]
    public void PrefersCompletedBindingOverUnrun()
    {
        using var fixture = new ExecutionAdmissionFixture(); var source = fixture.Source;
        var bindings = Specialized(fixture);
        var completed = RecordStoreFixture.Record(101, source.QueueId);
        AddBinding(source.Lease.OpenState(), completed, bindings[0], "ok");
        var account = Read(fixture).GetProperty("items").EnumerateArray().Single(item => item.GetProperty("userId").GetGuid() == source.UserB);
        Assert.Equal("ok", account.GetProperty("summaryTone").GetString());
        Assert.Equal("latest", account.GetProperty("summaryReason").GetString());
        Assert.Equal(completed.FinalAttempt.RunId, account.GetProperty("runId").GetGuid());
        var reports = account.GetProperty("bindings").EnumerateArray().ToArray();
        Assert.Equal(2, reports.Length);
        var unrun = reports.Single(item => item.GetProperty("bindingId").GetGuid() == bindings[1].Id);
        Assert.Equal(JsonValueKind.Null, unrun.GetProperty("runId").ValueKind);
    }

    [Fact(DisplayName = "Account Summary Distinguishes No Report From Disabled Effective Bindings And Preserves All Accounts")]
    public void DistinguishesAbsentReports()
    {
        using var fixture = new ExecutionAdmissionFixture(); var source = fixture.Source; Specialized(fixture);
        var first = Read(fixture).GetProperty("items");
        Assert.Equal(3, first.GetArrayLength());
        Assert.All(first.EnumerateArray(), item => Assert.Equal("not_run", item.GetProperty("summaryReason").GetString()));
        var catalog = source.Definitions.Read();
        var changes = new AutomationChanges(catalog.Revision, [], [], [],
            [.. catalog.Bindings.Select(binding => binding with { IsEnabled = false })], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "summary-fixture", changes), changes, DateTimeOffset.UtcNow);
        Assert.All(Read(fixture).GetProperty("items").EnumerateArray(), item =>
        {
            Assert.Equal("no_bindings", item.GetProperty("summaryReason").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("runId").ValueKind);
        });
    }

    [Fact(DisplayName = "Summary Access Is Rechecked Before Returning And A Revoked Mcp Reader Does Not Receive An Empty Success")]
    public void RechecksSummaryAuthority()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var allowed = true;
        var caller = new AuthenticatedControlRequest(ControlOrigin.Mcp, "summary-reader", null,
            () => new(allowed, false));
        var baseline = JsonSerializer.SerializeToElement(Service(fixture).Read(caller), JsonSerializerOptions.Web);
        Assert.Equal(3, baseline.GetProperty("items").GetArrayLength());
        var revoked = Service(fixture, clock: new SummaryClock(() => allowed = false));
        Assert.Throws<UnauthorizedAccessException>(() => revoked.Read(caller));
        Assert.False(allowed);
    }

    [Fact(DisplayName = "Generic Native Work Does Not Add An Account Task Report Activity Badge")]
    public async Task IgnoresGenericActivity()
    {
        using var fixture = new ExecutionRuntimeFixture(mode: "child-wait");
        var running = fixture.Consumer.RunNextAsync(default);
        try
        {
            await fixture.Ready(".child.output-ready");
            Assert.Contains(Assert.Single(fixture.Consumer.ReadActive(ExecutionSequentialFixture.Subject)).Steps,
                step => step.Phase == "running");
            Assert.All(Read(fixture.Base, fixture.Consumer).GetProperty("items").EnumerateArray(),
                item => Assert.Equal(0, item.GetProperty("activeCount").GetInt32()));
        }
        finally { fixture.Cancel(); await running.WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact(DisplayName = "One Actual Specialized Provider Contributes One Active Account Task Report")]
    public async Task CountsProviderActivity()
    {
        await using var fixture = await ProviderRuntimeFixture.CreateAsync("wait");
        var running = fixture.RunAsync();
        try
        {
            await fixture.ReadyAsync();
            var items = Read(fixture.Base, fixture.Consumer).GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(1, items.Single(item => item.GetProperty("userId").GetGuid() == fixture.Source.UserB)
                .GetProperty("activeCount").GetInt32());
            Assert.Equal(1, items.Sum(item => item.GetProperty("activeCount").GetInt32()));
        }
        finally { fixture.Cancel(); await running.WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    private static AutomationBinding[] Specialized(ExecutionAdmissionFixture fixture)
    {
        var source = fixture.Source; var catalog = source.Definitions.Read();
        var scripts = catalog.Scripts.ToDictionary(script => script.Id, script => script with
            { Id = Guid.NewGuid(), Revision = 0, Kind = AutomationKind.Specialized, ExtensionId = "fixture-extension" });
        var bindings = catalog.Bindings.Select(binding => binding with
            { Id = Guid.NewGuid(), Revision = 0, ScriptId = scripts[binding.ScriptId].Id }).ToArray();
        var changes = new AutomationChanges(catalog.Revision, [], [.. scripts.Values], [], [.. bindings], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "summary-fixture", changes), changes, DateTimeOffset.UtcNow);
        return bindings.Where(binding => binding.UserId == source.UserB).ToArray();
    }
    private sealed class SummaryClock(Action read) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() { read(); return PlanBuilderFixture.CreatedAt; }
    }

    private static AccountSummaries Service(ExecutionAdmissionFixture fixture, ExecutionRuntimeConsumer? active = null, TimeProvider? clock = null)
    {
        var source = fixture.Source;
        var definitions = new AutomationDefinitionService(source.Instance, new(), source.Database, source.Lease, fixture.Resources, fixture.Index, null);
        var execution = active ?? new ExecutionRuntimeConsumer(source.Instance, source.Database, new(), source.Lease, fixture.Resources, fixture.Index, fixture.Inbox, null, null, null);
        return new(definitions, new(source.Database, null), execution, clock ?? TimeProvider.System, null);
    }
    private static JsonElement Read(ExecutionAdmissionFixture fixture, ExecutionRuntimeConsumer? active = null) => JsonSerializer.SerializeToElement(
        Service(fixture, active).Read(new(ControlOrigin.Local, "summary-reader", null, () => new(true, true))), JsonSerializerOptions.Web);
    private static void AddBinding(NexusStateDatabase state, CompletedRunRecord record, AutomationBinding binding, string tone)
    {
        state.Write((connection, transaction) =>
        {
            var run = record.FinalAttempt.RunId.ToString("D");
            RunRecordStore.PublishInside(connection, transaction, record);
            using (var history = DatabaseConnections.Command(connection, transaction,
                "INSERT INTO history_runs VALUES($0,$1,$2,$3,$4);", run, record.EndedAt.ToString("O"), run + "/run.json",
                record.FinalAttempt.Business.ToString(), JsonSerializer.Serialize(record))) history.ExecuteNonQuery();
            using var latest = DatabaseConnections.Command(connection, transaction,
                "INSERT INTO binding_latest_results VALUES($0,$1,$2,$3,$4,$5,'latest');",
                binding.Id.ToString("D"), binding.UserId.ToString("D"), binding.ScriptId.ToString("D"), run, record.EndedAt.UtcTicks, tone);
            return latest.ExecuteNonQuery();
        }, false);
    }
}
