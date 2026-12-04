using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Storage.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class JudgementBoundaryTests
{
    [Fact(DisplayName = "Periodic Script Evaluation Leaves Plans, Journal And Final Judgement Index Untouched")]
    public async Task DoesNotArchivePeriodicJudgements()
    {
        using var fixture = new JudgementIntegrationFixture(AutomationJudgementLanguage.JavaScript, """
            function nexusJudge(input) {
                if (input.isFinal) return {outcome:'succeeded',reason:'actual final'};
                nexus.probes.processes({});
                return {outcome:'unverified',reason:''};
            }
            """, "wait");
        var entered = new TaskCompletionSource<JudgementProbeRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<JudgementProbeReply> Observe(JudgementProbeRequest request, CancellationToken cancellation)
        {
            entered.TrySetResult(request);
            await release.Task.WaitAsync(cancellation);
            return JudgementProbeProtocol.Success(request, JsonSerializer.SerializeToElement(new { processes = Array.Empty<object>(), truncated = false }));
        }

        await using var step = new JudgementOwnedStep(fixture, Observe);
        step.Prepare();
        step.Start();
        await fixture.Ready();
        step.Collector.TryRequestStop();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var journal = fixture.State.Latest.Revision;
        var directory = Path.Combine(fixture.Source.Instance.RuntimeRoot, "blobs", "plans");
        var before = Directory.GetFiles(directory).Order(StringComparer.Ordinal).ToArray();
        release.SetResult();
        await step.Worker!.WhenIdle.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(journal, fixture.State.Latest.Revision);
        Assert.Equal(before, Directory.GetFiles(directory).Order(StringComparer.Ordinal));
        Assert.Null(RunJudgementStore.Read(fixture.Source.Instance, step.Binding));

        await step.Collect();
        await step.Complete();
        var final = Assert.IsType<RunJudgement>(RunJudgementStore.Read(fixture.Source.Instance, step.Binding));
        Assert.Equal(BusinessOutcome.Succeeded, final.Decision?.Outcome);
        Assert.Equal("actual final", final.Decision?.Reason);
    }
}
