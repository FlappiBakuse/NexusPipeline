using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class AndroidRetentionEvidence
{
    internal static IReadOnlyList<BlobReference> Require(AndroidControlEvidence reader, ExecutionPlan total,
        AndroidCommandRegistration registration, AndroidCommandCollection collection)
    {
        if (collection.Retention is not { } reference) return [];
        var request = reader.Request(total, registration);
        var target = total.Steps.Single(step => step.StepId == registration.Binding.StepId).Target!;
        var retained = reader.Read<AndroidLaunchRetained>(reference);
        var intent = reader.Read<AndroidLaunchRetention>(retained.Intent);
        if (retained.Format != "nexus.execution.android-launch-retained" || retained.Version != 1 || retained.Binding != registration.Binding ||
            intent.Format != "nexus.execution.android-launch-retention" || intent.Version != 1 || intent.Binding != registration.Binding ||
            intent.RequestDigest != registration.RequestDigest || request.Action != ExecutionAndroidAction.LaunchDevice ||
            target.Android?.Emulator is null || target.ForceCloseAtEnd || intent.Root != reader.Observation(total, registration, collection.Observation, false).Root ||
            retained.Native.PreviousLimitFlags != 0x00002000 || retained.Native.EffectiveLimitFlags != 0 ||
            !Same(intent.Inventory, retained.Native.Inventory) || intent.Inventory.ActiveProcesses == 0 ||
            !Same(collection.Inventory, intent.Inventory with { LimitFlags = 0 })) throw Invalid();
        var primary = reader.Read<StepEvidenceDocument>(intent.Primary);
        if (primary.Binding.StepId != registration.Binding.StepId || primary.Binding.InstanceId != registration.Binding.InstanceId ||
            primary.Binding.ParentJournalId != registration.Binding.ParentJournalId || primary.Binding.AttemptId != registration.Binding.AttemptId || primary.Stage != "collected") throw Invalid();
        return [reference, retained.Intent, intent.Primary];
    }

    internal static BlobReference? Last(AttemptJournalView journal, ExecutionTargetBinding binding, string stage) =>
        journal.Participants.Select(item => item.GetProperty("identity")).Where(value =>
            value.TryGetProperty("format", out var format) && format.GetString() == AndroidRetentionCodec.Format &&
            value.GetProperty("binding").Deserialize<ExecutionTargetBinding>(StepResultCodec.Options) == binding && value.GetProperty("stage").GetString() == stage)
            .Select(value => value.GetProperty("artifact").Deserialize<BlobReference>(StepResultCodec.Options)).LastOrDefault();

    internal static bool Same(OwnedTargetInventory first, OwnedTargetInventory second) => first.TotalProcesses == second.TotalProcesses &&
        first.ActiveProcesses == second.ActiveProcesses && first.RetainedKernelObjects == second.RetainedKernelObjects && first.LimitFlags == second.LimitFlags &&
        first.AllFamily.SequenceEqual(second.AllFamily) && first.LivingFamily.SequenceEqual(second.LivingFamily);

    private static IOException Invalid() => new("execution_emulator_retention_evidence_unbound");
}

[SupportedOSPlatform("windows")]
internal sealed class PreparedAndroidAuthority
{
    private readonly AndroidControlStore _owner;
    private readonly OwnedWorkerJob _job;
    private readonly AndroidCommandRequest _request;
    internal AndroidCommandRequest Request => AndroidControlStore.Copy(_request);

    internal PreparedAndroidAuthority(AndroidControlStore owner, OwnedWorkerJob actualJob,
        AndroidCommandRequest frozen)
    { _owner = owner; _job = actualJob; _request = AndroidControlStore.Copy(frozen); }

    internal T Use<T>(OwnedWorkerJob actualJob, Func<AndroidCommandRequest, T> callback)
    {
        if (!ReferenceEquals(actualJob, _job)) throw new IOException("execution_android_command_native_owner_unbound");
        _owner.RequireIssued(this, actualJob, _request);
        return callback(AndroidControlStore.Copy(_request));
    }
}

[SupportedOSPlatform("windows")]
internal sealed class PreparedAndroidObservation
{
    private readonly AndroidControlProcess _owner;
    internal AndroidCommandObservation Document { get; }

    internal PreparedAndroidObservation(AndroidControlProcess owner, AndroidCommandObservation document)
    { _owner = owner; Document = document; }

    internal T Use<T>(Func<AndroidCommandObservation, T> callback) => _owner.UseObserved(this, callback);
}

[SupportedOSPlatform("windows")]
internal sealed class PreparedAndroidCollection
{
    private readonly AndroidControlProcess _owner;
    internal PreparedAndroidObservation Observation { get; }
    internal OwnedTargetInventory Inventory { get; }
    internal BlobReference? Retention => _owner.Retention;

    internal PreparedAndroidCollection(AndroidControlProcess owner,
        PreparedAndroidObservation observation, OwnedTargetInventory actualInventory)
    { _owner = owner; Observation = observation; Inventory = actualInventory; }

    internal T Use<T>(Func<AndroidCommandObservation, OwnedTargetInventory, T> callback) =>
        _owner.UseCollected(this, callback);
}
