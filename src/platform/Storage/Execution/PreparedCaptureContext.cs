using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization.Protocol;

namespace NexusPipeline.Platform.Storage.Execution;

[SupportedOSPlatform("windows")]
internal sealed class PreparedCaptureContext
{
    private readonly AndroidControlStore _owner;
    private readonly AndroidCaptureFacts _facts;
    private readonly ExecutionValuesInterpreterImage _tool;
    private readonly ExecutionValuesInterpreterImage? _broker, _screenshotTool;
    private readonly ImmutableArray<string> _arguments;
    internal StepEvidenceBinding Primary { get; }

    internal PreparedCaptureContext(AndroidControlStore owner, StepEvidenceBinding primary,
        AndroidCaptureFacts facts, ExecutionTargetAndroid target, ExecutionValuesInterpreterImage? broker = null)
    {
        _owner = owner; Primary = primary; _facts = facts;
        _tool = Copy(target.Tool); _broker = broker is null ? null : Copy(broker);
        _screenshotTool = target.ScreenshotTool is { } screenshotTool ? Copy(screenshotTool) : null;
        if ((_facts.MuMu is null) != (_broker is null) || _facts.MuMu is null && _screenshotTool is not null)
            throw new IOException("execution_capture_android_unbound");
        _arguments = _facts.MuMu is null ? ExecutionAndroidCommands.DeriveFrozen(target, ExecutionAndroidAction.Screenshot).Arguments : [];
    }

    internal (AndroidCaptureFacts Facts, ExecutionValuesInterpreterImage Tool, ImmutableArray<string> Arguments) ReadFrozen() =>
        Use(facts => (facts, Copy(_tool), _arguments));

    internal (AndroidCaptureFacts Facts, ExecutionValuesInterpreterImage Broker, ExecutionValuesInterpreterImage Manager,
        ExecutionValuesInterpreterImage? Tool) ReadMuMuFrozen() => Use(facts =>
        facts.MuMu is null || _broker is null ? throw new IOException("execution_capture_android_unbound") :
            (facts, Copy(_broker), Copy(_tool), _screenshotTool is null ? null : Copy(_screenshotTool)));

    internal T Use<T>(Func<AndroidCaptureFacts, T> action) => _owner.UseCapture(this, () => action(_facts));
    internal ValueTask RequireCurrentAsync(CancellationToken cancellation) => _owner.RequireTargetAsync(cancellation);

    private static ExecutionValuesInterpreterImage Copy(ExecutionValuesInterpreterImage value) =>
        System.Text.Json.JsonSerializer.Deserialize<ExecutionValuesInterpreterImage>(
            NexusPipeline.Platform.Serialization.BoundedJson.Serialize(value, StepResultCodec.Options),
            StepResultCodec.Options) ?? throw new IOException("execution_capture_android_unbound");
}
