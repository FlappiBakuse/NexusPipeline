using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Automation;
using NexusPipeline.Platform.Storage.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class JudgementInputsTests
{
    [Fact(DisplayName = "Prepared Input Retains Its Log And Bounds The First And Last Admitted Generations")]
    public void ReservesInputGenerations()
    {
        var primary = new StepEvidenceBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "binding-" + Guid.NewGuid().ToString("D"), "Local\\NexusWorker-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), 1, new string('a', 64));
        var identity = new JudgementWorkerIdentity(primary, Guid.NewGuid());
        JudgementInputDraft draft;
        using (var parsed = JsonDocument.Parse("{\"generation\":4095,\"isFinal\":false,\"log\":\"saved 雪\\n\",\"files\":[\"variable\"],\"locale\":\"zh-CN\",\"screenshots\":[]}"))
            draft = new(identity, parsed.RootElement);
        var first = new JudgementInvocation(primary.AttemptId, 1, false, identity.OwnerId);
        foreach (var call in new[] { first, first with { Generation = 4095 }, first with { Generation = 4095, IsFinal = true } })
        {
            var frame = JudgementWorkerProtocol.Encode(draft.Bind(call) with { ProbeEvidenceAllowance = JudgementProbeProtocol.MaximumEvidenceBytes });
            Assert.True(frame.LongLength <= draft.MaximumEncodedBytes);
            var saved = JudgementWorkerProtocol.Decode<JudgementWorkerInvocation>(frame);
            Assert.Equal((call.Generation, call.IsFinal), (saved.Generation, saved.IsFinal));
            Assert.Equal((call.Generation, call.IsFinal), (saved.Input.GetProperty("generation").GetInt64(), saved.Input.GetProperty("isFinal").GetBoolean()));
            Assert.Equal("saved 雪\n", saved.Input.GetProperty("log").GetString());
        }
        var minimumInput = JsonSerializer.SerializeToElement(new { generation = 1, isFinal = false, log = "saved 雪\n",
            files = Array.Empty<object>(), locale = "", screenshots = Array.Empty<object>() });
        var minimum = new JudgementWorkerInvocation(JudgementWorkerProtocol.InvocationFormat, 1, identity, 1, false,
            minimumInput, JudgementWorkerProtocol.InputHash(minimumInput)) { ProbeEvidenceAllowance = JudgementProbeProtocol.FaultReserveBytes };
        Assert.True(draft.StableMinimumEncodedBytes <= JudgementWorkerProtocol.Encode(minimum).LongLength);
        Assert.Throws<IOException>(() => draft.Bind(first with { OwnerId = Guid.NewGuid() }));
    }

    [Fact(DisplayName = "Javascript Preview Freezes Its Source Without Reading An Interpreter")]
    public void FreezesPreviewAssets()
    {
        using var source = new PlanBuilderFixture(); SetScript(source, AutomationJudgementLanguage.JavaScript);
        var before = source.Snapshot();
        using var preview = Builder(source).Prepare(source.Request(new BindingTarget(source.OtherBinding)), PlanBuilderFixture.CreatedAt);
        var plan = Assert.IsType<FrozenExecutionPlan>(preview.ReadPlan()).ReadWire(); var worker = Assert.Single(plan.Steps).JudgementWorker!;
        Assert.NotNull(worker); Assert.Null(worker.PythonExecutable);
        var scriptBytes = "globalThis.nexusJudge = () => ({outcome:'unverified',reason:''});"u8;
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(scriptBytes)), worker.ScriptSha256);
        var after = source.Snapshot(); Assert.Equal(before.Rows, after.Rows); Assert.Equal(before.Files, after.Files);
        using var same = source.Builder.Prepare(source.Request(new BindingTarget(source.OtherBinding)), PlanBuilderFixture.CreatedAt);
        Assert.Equal(worker.ScriptSha256, Assert.Single(same.ReadPlan()!.ReadWire().Steps).JudgementWorker?.ScriptSha256);
    }

    [Fact(DisplayName = "Python Preview Freezes An Absolute Interpreter Path")]
    public void FreezesPythonPath()
    {
        using var source = new PlanBuilderFixture(); SetScript(source, AutomationJudgementLanguage.Python);
        using var preview = Builder(source).Prepare(source.Request(new BindingTarget(source.OtherBinding)), PlanBuilderFixture.CreatedAt);
        var plan = Assert.IsType<FrozenExecutionPlan>(preview.ReadPlan()).ReadWire();
        Assert.Equal(Environment.GetEnvironmentVariable("NEXUS_TEST_PYTHON_EXE"), Assert.Single(plan.Steps).JudgementWorker?.PythonExecutable);
    }

    [Fact(DisplayName = "Attempt Log Tail Retains Four Mi B And Never Starts Inside A Utf 8 Character")]
    public void BoundsUtf8Tail()
    {
        const int maximumTailBytes = 4 * 1024 * 1024;
        const int sourceLines = 512;
        var tail = new JudgementLogTail(); var line = new string('界', 4095);
        for (var index = 0; index < sourceLines; index++) tail.AppendLine(line);
        tail.AppendLine("结束🙂");
        var text = tail.Text(); Assert.True(tail.IsTruncated); Assert.EndsWith(line + "\n结束🙂\n", text);
        Assert.InRange(Encoding.UTF8.GetByteCount(text), maximumTailBytes - 3, maximumTailBytes);
        Assert.DoesNotContain('\ufffd', text);
    }

    private static ExecutionPlanBuilder Builder(PlanBuilderFixture source, string? broker = null) => new(source.Instance, source.Database, new(), source.Lease,
        new(5, 6, 30), new(broker ?? Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!, Environment.GetEnvironmentVariable("NEXUS_TEST_PYTHON_EXE")));

    private static void SetScript(PlanBuilderFixture source, AutomationJudgementLanguage language)
    {
        var catalog = source.Definitions.Read(); var script = catalog.Scripts.Single(item => item.Id == source.OtherScriptId);
        var changed = script with { Judgement = new(language, [], [], "globalThis.nexusJudge = () => ({outcome:'unverified',reason:''});") };
        var change = new AutomationChanges(catalog.Revision, [], [changed], [], [], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "judgement-input-fixture", change), change, PlanBuilderFixture.CreatedAt);
    }

}
