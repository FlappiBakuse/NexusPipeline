using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Execution;
using NexusPipeline.Platform.Storage.Journals;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class LogHistoryTests
{
    [Fact(DisplayName = "A File Triggered Busy Worker Is Actually Stopped Before Pending Ipc And File Finalization Are Awaited")]
    public async Task StopsBusyWorkers()
    {
        var name = "file-log-worker-" + Guid.NewGuid().ToString("N") + ".marker";
        var path = Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE"))!, name);
        try
        {
            await using var fixture = new FileLogFixture("wait", script: true,
                judgementScript: "function nexusJudge(input) { nexus.files.writeText('" + name + "','entered'); while(true){} }");
            fixture.Prepare(); await fixture.Start();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(path) && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(10);
            Assert.True(File.Exists(path)); fixture.Cancel();
            var collected = fixture.Collect(); var document = await collected.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(BusinessOutcome.Unverified, document.Business);
            var raw = RawOutputCodec.Read(new(fixture.Source.Instance, new()), fixture.Binding, document.RawOutput!);
            Assert.True(raw.IsComplete); Assert.All(raw.FileSources, source => Assert.NotNull(source.EndOffset));
            RequireClosedJobs(fixture);
            await fixture.Complete(cancelled: true);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Theory(DisplayName = "Actual Script Inputs Select Saved File Bytes And Both Jobs Stop Before The Original Configuration Is Restored")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectsSavedFiles(bool configuration)
    {
        await using var fixture = new FileLogFixture("append", configuration: configuration, script: true, judgementScript: """
            function nexusJudge(input) {
                const actual = input.log.includes('file-failure') && !input.log.includes('old-file-success') && !input.log.includes('pipe-success');
                return {outcome:actual ? 'failed' : 'unverified',reason:'saved file log'};
            }
            """);
        var original = File.ReadAllBytes(fixture.Source.Configuration); var identity = PhysicalObjectIdentity.Read(fixture.Source.Configuration);
        fixture.Prepare(); await fixture.Start(); await fixture.WaitExit(); var document = await fixture.Collect();
        Assert.Equal(BusinessOutcome.Failed, document.Business);
        Assert.Equal("saved file log", RunJudgementStore.Read(fixture.Source.Instance, fixture.Binding)?.Decision?.Reason);
        RequireClosedJobs(fixture);
        await fixture.Complete();
        Assert.Equal(original, File.ReadAllBytes(fixture.Source.Configuration)); Assert.Equal(identity, PhysicalObjectIdentity.Read(fixture.Source.Configuration));
        Directory.Delete(fixture.DirectoryPath, recursive: true);
        var reader = new StepEvidenceReader(fixture.Source.Instance, fixture.Source.Database, new());
        Assert.Equal(BusinessOutcome.Failed, reader.Read(fixture.Binding,
            Assert.Single(StepResultCodec.Read(fixture.State.Latest.Root, fixture.Total)).Latest.Artifact, true).Business);
    }

    private static void RequireClosedJobs(FileLogFixture fixture)
    {
        var state = fixture.State;
        Assert.Equal("process", Assert.Single(state.Jobs).Role);
        var store = new JobClosureStore(fixture.Source.Instance, fixture.Source.Database, new());
        foreach (var job in state.Jobs)
        {
            var closure = Assert.IsType<FrozenJobClosure>(store.ReadForExecutionEvidence(fixture.Binding.ParentJournalId,
                job.WriterId, job.JobName, job.SessionId));
            Assert.True(closure.WasExecuted);
            Assert.Contains(Assert.IsType<ProcessIdentity>(closure.Root), closure.Family);
            Assert.All(closure.Family, member => Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(member)));
        }
    }

    [Theory(DisplayName = "A Rehashed File Epoch Cannot Escape Its Frozen Selector Baseline Or Offsets And Original Evidence Is Preserved")]
    [InlineData("path")]
    [InlineData("declaration")]
    [InlineData("offset")]
    [InlineData("identity")]
    public async Task RejectsRehashedEpochs(string damage)
    {
        await using var fixture = new FileLogFixture("append"); fixture.Prepare(); await fixture.Start(); await fixture.WaitExit();
        var document = await fixture.Collect(); await fixture.Complete();
        var blobs = new RuntimePayloadStore(fixture.Source.Instance, new()); var raw = RawOutputCodec.Read(blobs, fixture.Binding, document.RawOutput!);
        var epoch = Assert.Single(raw.FileSources);
        var changed = damage switch
        {
            "path" => epoch with { Path = Path.Combine(fixture.Source.Root, "outside.log") },
            "declaration" => epoch with { DeclarationIndex = 1 },
            "offset" => epoch with { StartOffset = epoch.StartOffset + 1 },
            "identity" => epoch with { Identity = new(new('f', 16), new('f', 32)) },
            _ => throw new InvalidOperationException()
        };
        var journal = Path.Combine(fixture.Source.Instance.RuntimeRoot, "journals", fixture.Binding.ParentJournalId.ToString("D"));
        var original = Directory.GetFiles(journal).ToDictionary(path => path, File.ReadAllBytes);
        var metadata = RunLogFile.MetadataPath(RunLogFile.PathFor(fixture.Source.Instance, document.RawOutput!.RelativePath));
        var savedMetadata = File.ReadAllBytes(metadata);
        Exception? failure;
        try
        {
            var lines = File.ReadLines(metadata).Select(line =>
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(line)!.AsObject();
                if (node["kind"]!.GetValue<string>() == "file")
                    node["file"] = JsonSerializer.SerializeToNode(changed, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                return node.ToJsonString();
            }).ToArray();
            File.WriteAllText(metadata, string.Join('\n', lines) + '\n');
            var altered = document.RawOutput with { MetadataEnd = new FileInfo(metadata).Length };
            var artifact = StepEvidenceCodec.Write(blobs, document with { RawOutput = altered });
            failure = Record.Exception(() => new StepEvidenceReader(fixture.Source.Instance, fixture.Source.Database, new())
                .Read(fixture.Binding, artifact, true));
        }
        finally { File.WriteAllBytes(metadata, savedMetadata); }
        Assert.True(failure is IOException or JsonException, failure?.ToString());
        foreach (var item in original) Assert.Equal(item.Value, File.ReadAllBytes(item.Key));
        Assert.Equal(BusinessOutcome.Failed, new StepEvidenceReader(fixture.Source.Instance, fixture.Source.Database, new()).Read(fixture.Binding,
            Assert.Single(StepResultCodec.Read(fixture.State.Latest.Root, fixture.Total)).Latest.Artifact, true).Business);
    }

    [Fact(DisplayName = "A Registered File Baseline Is Stored With The Direct Log Metadata")]
    public async Task ProtectsRegisteredBaselines()
    {
        await using var fixture = new FileLogFixture("append");
        File.AppendAllText(fixture.LogPath, "baseline-only-unique\n");
        var instance = fixture.Source.Instance;
        FileLogBaselineReference? reference = null;
        fixture.Prepare(() =>
        {
            reference = Assert.Single(fixture.State.Steps).FileLogBaseline;
            var baseline = Read();
            var candidate = Assert.Single(baseline.Candidates, item => item.Path == fixture.LogPath);
            Assert.Contains("baseline-only-unique\n", System.Text.Encoding.UTF8.GetString(candidate.Checkpoint));
        });
        await fixture.Start(); await fixture.WaitExit(); _ = await fixture.Collect(); await fixture.Complete();
        Assert.Contains("baseline-only-unique\n", System.Text.Encoding.UTF8.GetString(
            Assert.Single(Read().Candidates, item => item.Path == fixture.LogPath).Checkpoint));

        FileLogBaseline Read() => LogBaselineCodec.Read(instance, Assert.IsType<FileLogBaselineReference>(reference),
            fixture.Binding.ParentJournalId, fixture.Binding.StepId, fixture.Binding.JobName,
            Assert.Single(fixture.Total.Steps).LogTargets);
    }
}
