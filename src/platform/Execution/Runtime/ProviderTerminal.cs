using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record ProviderTerminalIntent(string Format, int Version, StepEvidenceBinding Binding,
    Guid ActivationId, string EntryId, long BeforeRevision, ExecutionProviderDecision Decision);

internal static class ProviderTerminalCodec
{
    internal const string Format = "nexus.execution.provider-terminal";

    internal static bool IsParticipant(JsonElement participant)
    {
        if (!ExecutionParticipantText.MatchesFormat(participant, Format)) return false;
        _ = Decode(participant); return true;
    }

    internal static ImmutableArray<ProviderTerminalIntent> Read(AttemptJournalView journal, ExecutionPlan total)
    {
        journal = ExecutionInvocationCodec.Current(journal);
        var jobs = WriterIntentCodec.Read(journal, total).ToDictionary(item => item.StepId);
        var result = ImmutableArray.CreateBuilder<ProviderTerminalIntent>();
        var closed = false;
        foreach (var participant in journal.Participants)
        {
            if (DispatchIntentCodec.IsParticipant(participant)) closed = true;
            if (!ExecutionParticipantText.MatchesFormat(participant, Format)) continue;
            var item = Decode(participant);
            var step = total.Steps.SingleOrDefault(step => step.StepId == item.Binding.StepId) ?? throw Invalid();
            if (closed || !jobs.TryGetValue(step.StepId, out var job) ||
                StepResultCodec.Binding(journal, job) != item.Binding ||
                step.EngineKind != "extensionWorker" || step.Provider is null ||
                Guid.Parse(step.Provider.ActivationId) != item.ActivationId || step.Provider.EntryId != item.EntryId ||
                participant.GetProperty("resourceKey").GetString() != "automation:" + step.ScriptId ||
                item.BeforeRevision >= journal.Root.GetProperty("revision").GetInt64() ||
                result.Any(prior => prior.Binding.StepId == step.StepId)) throw Invalid();
            result.Add(item);
        }
        return result.ToImmutable();
    }

    internal static ImmutableArray<ProviderTerminalIntent> ReadHistory(AttemptJournalView journal, ExecutionPlan total)
    {
        foreach (var view in ExecutionInvocationCodec.Views(journal)) _ = Read(view, total);
        return journal.Participants.Where(participant => ExecutionParticipantText.MatchesFormat(participant, Format))
            .Select(Decode).ToImmutableArray();
    }

    internal static JsonObject Participant(ProviderTerminalIntent value, string scriptId) => new()
    {
        ["participantId"] = Guid.NewGuid().ToString("D"), ["kind"] = "process", ["resourceKey"] = "automation:" + scriptId,
        ["identity"] = JsonSerializer.SerializeToNode(value, StepResultCodec.Options)
    };

    private static ProviderTerminalIntent Decode(JsonElement participant)
    {
        var json = participant.GetProperty("identity");
        var value = StrictJson.DecodeExact<ProviderTerminalIntent>(json, StepResultCodec.Options) ?? throw Invalid();
        if (value.Format != Format || value.Version != 1 || value.Binding is null || value.ActivationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(value.EntryId) || value.BeforeRevision < 0 || value.Decision is null ||
            value.Decision.Sequence is < 2 or > ProviderProtocolState.MaximumEvents ||
            value.Decision.Engine is not (EngineOutcome.Succeeded or EngineOutcome.Failed or EngineOutcome.Cancelled) ||
            value.Decision.ReasonCode is not { Length: >= 1 and <= 80 } ||
            value.Decision.ReasonCode[0] is not (>= 'a' and <= 'z') ||
            value.Decision.ReasonCode.Any(character => character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_')) ||
            participant.GetProperty("kind").GetString() != "process") throw Invalid();
        return value;
    }

    private static IOException Invalid() => new("execution_provider_terminal_unrecognized");
}

[SupportedOSPlatform("windows")]
internal sealed class ProviderTerminalStore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease)
{
    internal bool Record(StepEvidenceBinding binding, ExecutionProviderDecision decision) => lease.PublishExecution(() =>
    {
        var state = AttemptWriterState.Read(instance, database, contracts, binding.ParentJournalId);
        if (state.IsDispatchClosed || state.Journal.Phase != JournalPhase.Applying ||
            state.Gate.State != EffectGateState.Entered || state.Latest.Revision != state.Journal.Revision) return false;
        var step = state.Total.Steps.Single(step => step.StepId == binding.StepId);
        var provider = step.Provider ?? throw new IOException("execution_provider_terminal_unbound");
        if (state.Steps.SingleOrDefault(job => job.StepId == binding.StepId) is not { } writer ||
            StepResultCodec.Binding(state.Latest.Root, writer) != binding)
            throw new IOException("execution_provider_terminal_unbound");
        var record = new ProviderTerminalIntent(ProviderTerminalCodec.Format, 1, binding,
            Guid.Parse(provider.ActivationId), provider.EntryId, state.Journal.Revision, decision);
        var document = JsonNode.Parse(state.Latest.Export())!.AsObject();
        document["revision"] = state.Latest.Revision + 1;
        document["updatedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'");
        document["participants"]!.AsArray().Add(ProviderTerminalCodec.Participant(record, step.ScriptId));
        new OperationStateStore(instance, contracts).Append(binding.ParentJournalId, state.Latest.Revision,
            JsonSerializer.SerializeToUtf8Bytes(document), null, false);
        ExecutionAttemptProjection.Synchronize(instance, database, contracts,
            AttemptWriterState.Read(instance, database, contracts, binding.ParentJournalId), false, null, null);
        return true;
    });
}
