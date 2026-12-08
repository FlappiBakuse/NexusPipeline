using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed class ExecutionJudgementInputs(RuntimeInstance instance, ContractReader contracts)
{
    internal JudgementSettings ReadSettings(ExecutionPlan total, StepEvidenceBinding primary)
    {
        var step = total.Steps.Single(item => item.StepId == primary.StepId);
        var settings = step.JudgementWorker ?? throw new IOException("execution_judgement_worker_unbound");
        var script = ReadBundle(total).Scripts.Single(item => item.Id == step.ScriptId).Judgement;
        return new(instance.InstanceId, primary.AttemptId, script.Script!, settings.PythonExecutable,
            step.WorkingDirectory, FileTreeProtocol.FromWire(step.WorkingDirectoryIdentity),
            checked((int)total.Budget.JudgementTimeoutSeconds), checked((int)settings.MaximumInvocations));
    }

    internal AutomationBundle ReadBundle(ExecutionPlan total)
    {
        var content = total.DefinitionBundle;
        if (content.SizeBytes is < 1 or > StrictJson.MaximumBytes) throw new IOException("execution_definition_reference_invalid");
        if (AttemptPlanReadScope.ReadDefinitions(instance, total) is { } owned)
        {
            ExecutionPlanSources.Validate(total, owned);
            return owned;
        }
        using var stream = new RuntimePayloadStore(instance, contracts).OpenVerified(new(content.RelativePath, content.SizeBytes, content.Sha256));
        var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
        var bundle = ExecutionPlanCodec.ReadDefinitions(bytes);
        ExecutionPlanSources.Validate(total, bundle);
        return bundle;
    }
}

public sealed record ExecutionJudgementRuntime(string BrokerExecutable, string? PythonExecutable)
{
    public int CaptureFrameCount { get; init; } = 1;
    internal bool SingleFileCaptureHost { get; init; }
}

internal static class ExecutionJudgementImages
{
    internal static ExecutionPlanJudgementWorker? Capture(AutomationJudgement judgement, ExecutionJudgementRuntime? runtime)
    {
        if (judgement.Language == AutomationJudgementLanguage.Keywords) return null;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (judgement.Script is null) throw new IOException("execution_judgement_runtime_unavailable");
        string? python = null;
        if (judgement.Language == AutomationJudgementLanguage.Python)
        {
            python = PhysicalPathPolicy.NormalizeWithoutLinks(runtime?.PythonExecutable ?? throw new IOException("execution_judgement_python_unavailable"));
            if (!File.Exists(python) || !Path.GetExtension(python).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("execution_judgement_python_unavailable");
        }
        return new()
        {
            PythonExecutable = python,
            ScriptSha256 = HashScript(judgement.Script),
            MaximumInvocations = 4095
        };
    }

    internal static string HashScript(string script) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(JudgementJson.Utf8.GetBytes(script)));
}
