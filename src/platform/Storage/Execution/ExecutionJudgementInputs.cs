using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Journals;

namespace NexusPipeline.Platform.Storage.Execution;

internal sealed class ExecutionJudgementInputs(RuntimeInstance instance, ContractReader contracts)
{
    internal JudgementWorkerInitialization ReadInitialization(ExecutionPlan total, string stepId,
        StepEvidenceBinding primary, Guid ownerId)
    {
        var step = total.Steps.Single(item => item.StepId == stepId);
        if (primary.InstanceId != instance.InstanceId || primary.RunId.ToString("D") != total.RunId || primary.StepId != stepId)
            throw new IOException("execution_judgement_binding_unbound");
        var frozen = step.JudgementWorker ?? throw new IOException("execution_judgement_worker_unbound");
        var script = ReadScript(total, stepId).Judgement;
        var initialization = new JudgementWorkerInitialization(JudgementWorkerProtocol.InitializationFormat, 1,
            new(primary, ownerId), script.Language, script.Script!, frozen.ScriptSha256,
            frozen.PythonExecutable, step.WorkingDirectory, FileTreeProtocol.FromWire(step.WorkingDirectoryIdentity),
            checked((int)total.Budget.JudgementTimeoutSeconds), checked((int)frozen.MaximumInvocations));
        JudgementWorkerProtocol.Require(initialization);
        return initialization;
    }

    internal AutomationScriptScript ReadScript(ExecutionPlan total, string stepId)
        => ReadBundle(total).Scripts.Single(item => item.Id == total.Steps.Single(step => step.StepId == stepId).ScriptId);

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
        var bundle = contracts.Read<AutomationBundle>(bytes, "automation-bundle.schema.json");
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
            ScriptSha256 = JudgementWorkerProtocol.Hash(JudgementWorkerProtocol.Utf8.GetBytes(judgement.Script)),
            MaximumInvocations = 4095
        };
    }

    internal static JudgementInterpreterImage FromWire(ExecutionValuesInterpreterImage image) => new(image.Path, image.SizeBytes, image.Sha256,
        FileTreeProtocol.FromWire(image.Identity), FileTreeProtocol.FromWire(image.ParentIdentity), image.RuntimeFiles.Select(file =>
            new JudgementRuntimeFile(file.RelativePath, file.SizeBytes, file.Sha256,
                FileTreeProtocol.FromWire(file.Identity), FileTreeProtocol.FromWire(file.ParentIdentity))).ToArray());

}
