using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class FileLogTests
{
    [Theory(DisplayName = "Real File Selectors Skip Their Own Baselines And Use File Judgement While Preserving Pipe Bytes")]
    [InlineData("append", "logs/events.log", "file")]
    [InlineData("invalid-pipe", "logs/events.log", "file")]
    [InlineData("latest", "logs/*.log", "latestMatchingFile")]
    [InlineData("latest", "logs", "latestFile")]
    [InlineData("date", "logs/{YYYY-MM-DD}/run*.log", "latestMatchingFile")]
    [InlineData("date-tree", "logs/{YYYY/MM/DD}/run*.log", "latestMatchingFile")]
    [InlineData("split", "logs/events.log", "file")]
    public async Task HonorsFileSelectors(string mode, string declaration, string selector)
    {
        await using var fixture = new FileLogFixture(mode, declaration);
        Assert.Equal(selector, Assert.Single(Assert.Single(fixture.Total.Steps).LogTargets).Selector);
        File.AppendAllText(fixture.LogPath, "old-file-success\n");
        fixture.Prepare(); await fixture.Start(); await fixture.WaitExit(); var document = await fixture.Collect();
        Assert.Equal(BusinessOutcome.Failed, document.Business); Assert.Equal(EngineOutcome.Failed, document.Engine); Assert.Equal(37, document.ExitCode);
        var blobs = new RuntimePayloadStore(fixture.Source.Instance, new());
        var raw = RawOutputCodec.Read(blobs, fixture.Binding, document.RawOutput!);
        Assert.True(raw.IsComplete); Assert.NotEmpty(raw.FileSources); Assert.True(raw.ReadsFiles);
        var lines = new List<string>(); Assert.True(RawOutputReplay.Read(blobs, raw, lines.Add, false, null));
        Assert.DoesNotContain("old-file-success", lines); Assert.DoesNotContain("pipe-success", lines);
        var expectedFileLine = mode == "split" ? "file-中文🙂-failure" : "file-failure";
        Assert.Contains(expectedFileLine, lines);
        if (mode == "split") Assert.Contains("final-tail", lines);
        var adapterEvents = new List<TaskLogEvent>();
        Assert.True(AdapterLogReader.Read(blobs, raw, (batch, _) => adapterEvents.AddRange(batch)));
        if (mode == "invalid-pipe")
            Assert.Contains(adapterEvents, item => item.SourceId == "stdout" && item.Epoch == 1 && item.Sequence == 1 && item.Text == "");
        else
            Assert.Contains(adapterEvents, item => item.SourceId == "stdout" && item.Text == "pipe-success");
        Assert.Contains(adapterEvents, item => item.SourceId == "file:0" && item.Text == expectedFileLine);
        Assert.DoesNotContain(adapterEvents, item => item.Text == "old-file-success");
        var pipe = raw.Parts.Where(part => part.FileSourceId is null).SelectMany(part => Read(blobs, part.Content)).ToArray();
        Assert.Contains("pipe-success", System.Text.Encoding.UTF8.GetString(pipe));
        await fixture.Complete();
        var history = new OperationStateStore(fixture.Source.Instance, new()).ReadAllRevisions(fixture.Binding.ParentJournalId);
        var capacity = JournalCapacityPolicy.Measure(fixture.Total);
        Assert.True(history.Count <= capacity.Revisions); Assert.True(history.Sum(item => (long)item.Export().Length) <= capacity.HistoryBytes);
        Assert.All(history, item => Assert.True(item.Export().LongLength <= capacity.MaximumDocumentBytes));
    }

    private static byte[] Read(RuntimePayloadStore blobs, RunLogSliceFile content) => RunLogFile.Read(blobs.Instance, content, default);
}
