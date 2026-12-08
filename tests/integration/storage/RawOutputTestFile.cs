using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.StorageTests;

internal static class RawOutputTestFile
{
    internal static string PathFor(RuntimeInstance instance, StepEvidenceBinding binding)
        => Path.Combine(RunFileLocation.Create(instance, binding.RunId, DateTimeOffset.Now, "fixture").Directory,
            $"a01_01_fixture_fixture_{binding.JobName[18..]}.log");

    internal static RawOutputReference Write(RuntimeInstance instance, StepEvidenceBinding binding, ReadOnlySpan<byte> data)
    {
        using var recorder = new RawOutputRecorder(instance, PathFor(instance, binding), binding, false, false, 67108864L, null, null, null, false);
        if (!data.IsEmpty && !recorder.TryWrite(ProcessOutputSource.StandardOutput, data))
            throw new IOException("fixture_output_not_recorded");
        recorder.Complete(ProcessOutputSource.StandardOutput, reachedEof: true);
        recorder.Complete(ProcessOutputSource.StandardError, reachedEof: true);
        return recorder.Completion.GetAwaiter().GetResult();
    }
}
