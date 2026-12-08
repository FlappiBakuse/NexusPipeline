using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ExecutionHooksTests
{
    [Theory(DisplayName = "Real Pre Main And Post Jobs Keep Hook Bytes Out Of Main Business And Restore Only After Post")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdersHookJobs(bool configuration)
    {
        using var fixture = new ExecutionHooksFixture(configuration);
        var bytes = File.ReadAllBytes(fixture.Source.Configuration); var original = PhysicalObjectIdentity.Read(fixture.Source.Configuration);
        var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
        Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle); Assert.Equal(EngineOutcome.Succeeded, receipt.Facts.Engine);
        Assert.Equal(BusinessOutcome.Succeeded, receipt.Facts.Business);
        Assert.Equal(new[] { "preHook", "process", "postHook" }, fixture.State.Jobs.Select(job => job.Role));
        Assert.Equal(3, fixture.State.Jobs.Length); Assert.Single(fixture.State.Steps);
        Assert.True(File.Exists(fixture.Marker + ".pre")); Assert.True(File.Exists(fixture.Marker + ".main")); Assert.True(File.Exists(fixture.Marker + ".post"));
        Assert.Equal(bytes, File.ReadAllBytes(fixture.Source.Configuration)); Assert.Equal(original, PhysicalObjectIdentity.Read(fixture.Source.Configuration));
        AssertStoppedHistory(fixture);
        if (configuration) AssertSavedStage(fixture, 2, "post");
    }

    private static void AssertStoppedHistory(ExecutionHooksFixture fixture)
    {
        var state = fixture.State; var source = fixture.Source;
        var store = new JobClosureStore(source.Instance, source.Database, new());
        foreach (var job in state.Jobs)
        {
            var closure = Assert.IsType<FrozenJobClosure>(store.ReadForExecutionEvidence(state.Journal.JournalId, job.WriterId, job.JobName, job.SessionId, null));
            Assert.Equal(job.ClosedElapsedMilliseconds, closure.RunElapsedMilliseconds);
            Assert.All(closure.Family, member => Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(member)));
            Assert.Equal(closure.Family.Length, closure.Family.DistinctBy(member => (member.ProcessId, member.CreatedAtUtc)).Count());
        }
        Assert.All(state.Coverage, item => Assert.Equal(StepCompletionKind.Collected, item.Kind));
        Assert.Empty(new OperationRecoveryStore(fixture.Source.Database).ReadActiveSnapshot().Isolations); Assert.True(fixture.Base.Index.Current.IsReady);
        var budget = JournalCapacityPolicy.Measure(state.Total);
        var history = new OperationStateStore(source.Instance, new()).ReadAllRevisions(state.Journal.JournalId);
        Assert.True(history.Count <= budget.Revisions); Assert.True(history.Sum(item => item.Export().LongLength) <= budget.HistoryBytes);
        Assert.All(history, item => Assert.True(item.Export().LongLength <= budget.MaximumDocumentBytes));
    }

    private static void AssertSavedStage(ExecutionHooksFixture fixture, long revision, string? stage)
    {
        var path = fixture.Source.Definitions.Read().Scripts.Single(script => script.Id == fixture.Source.ScriptId).ConfigurationPaths.Single();
        var saved = new ProfileSnapshotService.Revisions(fixture.Source.Instance, fixture.Source.Database, new())
            .Read(new(fixture.Source.BindingA, GenericConfigurationPolicy.ResourceId(path)))!;
        Assert.Equal(revision, saved.Revision);
        var file = saved.Tree.Entries.Single(entry => entry.Kind == FileObjectKind.File);
        using var content = new RuntimePayloadStore(fixture.Source.Instance, new())
            .OpenVerified(new($"blobs/content/{file.Sha256}.bin", file.SizeBytes, file.Sha256!));
        using var document = JsonDocument.Parse(content);
        if (stage is null) Assert.True(document.RootElement.GetProperty("fixture").GetBoolean());
        else Assert.Equal(stage, document.RootElement.GetProperty("stage").GetString());
    }
}
