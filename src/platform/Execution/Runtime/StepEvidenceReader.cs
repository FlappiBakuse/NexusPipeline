using NexusPipeline.Platform.Composition;
using System.Collections.Immutable;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed class StepEvidenceReader(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    private readonly RuntimePayloadStore _blobs = new(instance, contracts);
    internal ExecutionStepEvidence Read(StepEvidenceBinding binding, BlobReference artifact, bool collected)
    {
        using var history = AttemptPlanReadScope.HoldAttempt(instance, contracts, database, binding.ParentJournalId);
        var context = Context(binding, "process");
        return ReadFromValidatedContext(binding, artifact, collected, context);
    }

    internal ExecutionStepEvidence ReadFromValidatedContext(StepEvidenceBinding binding, BlobReference artifact, bool collected,
        (ExecutionPlan Total, StepWriterState Job, ProcessIdentity? Root) context)
    {
        using var history = AttemptPlanReadScope.HoldAttempt(instance, contracts, database, binding.ParentJournalId);
        var (document, _) = ReadDocument(binding, artifact, collected, context, verifyContents: true, 0, references: null, terminal: null);
        return new(artifact, document.Engine, document.Business, document.Generation, document.ReasonCode);
    }

    internal IReadOnlyList<BlobReference> ReadReferences(StepEvidenceBinding binding, BlobReference artifact)
    {
        using var history = AttemptPlanReadScope.HoldAttempt(instance, contracts, database, binding.ParentJournalId);
        return ReadValidatedReferences(binding, artifact, Context(binding, "process"), null);
    }

    internal IReadOnlyList<BlobReference> ReadValidatedReferences(StepEvidenceBinding binding, BlobReference artifact,
        (ExecutionPlan Total, StepWriterState Job, ProcessIdentity? Root) context, Func<JournalDocument?>? terminal)
    {
        // The caller owns the validated snapshot; this path verifies its artifacts and current SQL bindings.
        var references = new List<BlobReference>();
        _ = ReadDocument(binding, artifact, null, context, verifyContents: false, 0, references, terminal: terminal);
        return references.Distinct().ToArray();
    }

    internal (StepEvidenceDocument Document, (RawOutputReference Reference, RawOutputManifest Raw)? Output) ReadValidatedEvidence(
        StepEvidenceBinding binding, BlobReference artifact, (ExecutionPlan Total, StepWriterState Job, ProcessIdentity? Root) context,
        Func<JournalDocument?>? terminal) =>
        ReadDocument(binding, artifact, null, context, verifyContents: false, 0, references: [], terminal: terminal);

    internal (ExecutionPlan Total, StepWriterState Job, ProcessIdentity? Root) Context(StepEvidenceBinding binding, string role)
    {
        RequireContextBinding(binding);
        var journal = new OperationRecoveryStore(database).ReadJournal(binding.ParentJournalId);
        if (journal.Kind != JournalKind.RunAttempt || journal.OperationId != binding.ParentOperationId || journal.PlanDigest != binding.PlanDigest) throw Invalid();
        if (database.AttemptReads?.Find(binding.ParentJournalId)?.ReadContext(this, journal, binding, role) is { } current)
            return current;
        var attempt = ReadPlan(AttemptPreparedBinding.Reference(instance, journal), AttemptPlanCodec.ReadFrozen, false);
        var total = ReadPlan(AttemptPlanCodec.Reference(attempt.ExecutionPlan), ExecutionPlanCodec.ReadFrozen, false);
        var latest = new OperationStateStore(instance, contracts).Read(binding.ParentJournalId);
        return ContextFromValidatedRead(binding, journal, attempt, total, latest, role);
    }

    internal (ExecutionPlan Total, StepWriterState Job, ProcessIdentity? Root) ContextFromValidatedRead(
        StepEvidenceBinding binding, RegisteredJournal journal, RunAttemptPlan attempt, ExecutionPlan total,
        JournalDocument latest, string role)
    {
        RequireContextBinding(binding);
        if (journal.JournalId != binding.ParentJournalId || journal.Kind != JournalKind.RunAttempt ||
            journal.OperationId != binding.ParentOperationId || journal.PlanDigest != binding.PlanDigest ||
            latest.JournalId != binding.ParentJournalId || latest.Kind != JournalKind.RunAttempt ||
            latest.PlanDigest != binding.PlanDigest || latest.PlanPath != journal.PlanPath ||
            latest.Root.GetProperty("operationId").GetGuid() != binding.ParentOperationId) throw Invalid();
        if (attempt.InstanceId != binding.InstanceId.ToString("D") || attempt.JournalId != binding.ParentJournalId.ToString("D") ||
            attempt.OperationId != binding.ParentOperationId.ToString("D") || attempt.RunId != binding.RunId.ToString("D") ||
            attempt.AttemptId != binding.AttemptId.ToString("D")) throw Invalid();
        if (total.InstanceId != attempt.InstanceId || total.RunId != attempt.RunId || !total.ResourceKeys.SequenceEqual(attempt.ResourceKeys)) throw Invalid();
        var job = WriterIntentCodec.ReadAllJobs(latest.Root, total).SingleOrDefault(item => item.StepId == binding.StepId && item.Role == role && item.JobName == binding.JobName) ?? throw Invalid();
        if (StepResultCodec.Binding(latest.Root, job) != binding) throw Invalid();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT r.process_id,r.created_file_time,r.image_path,r.image_sha256,r.user_sid,r.elevated " +
            "FROM main.journal_writer_job_roots r WHERE r.journal_id=$journal AND r.writer_id=$writer AND r.job_name=$job;";
        command.Parameters.AddWithValue("$journal", binding.ParentJournalId.ToString("D"));
        command.Parameters.AddWithValue("$writer", binding.WriterId.ToString("D")); command.Parameters.AddWithValue("$job", binding.JobName);
        ProcessIdentity? root;
        using (var row = command.ExecuteReader()) root = row.Read() ? new(row.GetInt32(0), DateTime.FromFileTimeUtc(row.GetInt64(1)),
            row.GetString(2), row.GetString(3), row.GetString(4), row.GetBoolean(5)) : null;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.journal_writer_jobs b JOIN main.operation_journals j USING(journal_id) " +
            "JOIN main.operations o ON o.operation_id=j.operation_id WHERE b.journal_id=$journal AND b.writer_id=$writer AND b.job_name=$job " +
            "AND b.session_id=$session AND o.operation_kind='execution.start' AND o.initial_journal_id=j.journal_id);";
        command.Parameters.AddWithValue("$session", binding.SessionId);
        if ((long)command.ExecuteScalar()! != 1) throw Invalid();
        var step = total.Steps.Single(item => item.StepId == binding.StepId);
        var (image, digest) = ExecutionBindingRoles.Image(step, role);
        if (root is not null && (!StringComparer.OrdinalIgnoreCase.Equals(root.ImagePath, image) || root.ImageSha256 != digest)) throw Invalid();
        return (total, job, root);
    }

    internal BlobReference ClosureReference(StepEvidenceBinding binding)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT plan_path,plan_digest,plan_size FROM main.journal_writer_job_closures WHERE journal_id=$journal AND writer_id=$writer AND job_name=$job;";
        command.Parameters.AddWithValue("$journal", binding.ParentJournalId.ToString("D"));
        command.Parameters.AddWithValue("$writer", binding.WriterId.ToString("D")); command.Parameters.AddWithValue("$job", binding.JobName);
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetInt64(2), row.GetString(1)) : throw new IOException("writer_job_closure_missing");
    }

    internal ExecutionCancellationIntent? AcceptedClose(StepEvidenceBinding binding)
    {
        _ = Context(binding, "process");
        var parent = new OperationRecoveryStore(database).ReadJournal(binding.ParentJournalId);
        if (database.AttemptReads?.Find(binding.ParentJournalId) is { } owner) return owner.ReadClose(parent);
        var attempt = ReadPlan(AttemptPreparedBinding.Reference(instance, parent), AttemptPlanCodec.ReadFrozen, false);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var result = ExecutionCancellationRows.Read(connection, transaction, parent, attempt);
        transaction.Commit(); return result;
    }

    internal AutomationJudgement Judgement(ExecutionPlan total, string stepId)
    {
        if (total.Steps.Single(step => step.StepId == stepId).Purpose == "initialization")
            return new(AutomationJudgementLanguage.Keywords, [], [], null);
        var value = Script(total, stepId).Judgement;
        return new(Enum.Parse<AutomationJudgementLanguage>(value.Language, true), value.SuccessKeywords.ToImmutableArray(),
            value.FailureKeywords.ToImmutableArray(), value.Script);
    }

    internal AutomationLimits Limits(ExecutionPlan total, string stepId)
    {
        var value = Script(total, stepId).Limits;
        return new(checked((int)value.MaximumAttempts), checked((int)value.StallTimeoutSeconds), checked((int)value.TotalTimeoutSeconds));
    }

    private AutomationScriptScript Script(ExecutionPlan total, string stepId)
    {
        var content = total.DefinitionBundle;
        var bundle = database.AttemptReads?.Find(total)?.ReadDefinitions() ??
            ReadPlan(new(content.RelativePath, content.SizeBytes, content.Sha256), ExecutionPlanCodec.ReadDefinitions, content: true);
        var scriptId = total.Steps.Single(item => item.StepId == stepId).ScriptId;
        return bundle.Scripts.Single(item => item.Id == scriptId);
    }

    private (StepEvidenceDocument Document, (RawOutputReference Reference, RawOutputManifest Raw)? Output) ReadDocument(
        StepEvidenceBinding binding, BlobReference artifact, bool? expectedCollected,
        (ExecutionPlan Total, StepWriterState Job, ProcessIdentity? Root) context, bool verifyContents, int depth,
        List<BlobReference>? references, Func<JournalDocument?>? terminal)
    {
        if (depth > 2) throw Invalid();
        var document = StepEvidenceCodec.Read(_blobs, binding, artifact);
        var collected = document.Stage == "collected";
        if (expectedCollected is { } required && collected != required || document.Root != context.Root ||
            document.Stage == "observed" && document.Business == BusinessOutcome.Unverified && document.Engine is EngineOutcome.Running or EngineOutcome.Unknown)
            throw Invalid();
        if (collected)
        {
            var expected = document.Closure ?? throw Invalid();
            var closure = new JobClosureStore(instance, database, contracts).ReadForExecutionEvidence(binding.ParentJournalId,
                binding.WriterId, binding.JobName, binding.SessionId, expected) ?? throw Invalid();
            if (closure.InstanceId != binding.InstanceId || closure.OperationId != binding.ParentOperationId ||
                closure.Root != context.Root || closure.RunElapsedMilliseconds != context.Job.ClosedElapsedMilliseconds ||
                context.Job.ClosedElapsedMilliseconds is null || (document.Engine == EngineOutcome.NotStarted) != !closure.WasExecuted) throw Invalid();
        }
        StepEvidenceDocument? prior = null;
        (RawOutputReference Reference, RawOutputManifest Raw)? outputEvidence = null;
        if (document.PreviousObservation is { } previous)
        {
            (prior, outputEvidence) = ReadDocument(binding, previous, false, context, verifyContents, depth + 1, references, terminal);
            if (document.Engine != prior.Engine && prior.Engine is not (EngineOutcome.Running or EngineOutcome.Unknown) ||
                document.Business != prior.Business && prior.Business != BusinessOutcome.Unverified) throw Invalid();
        }
        RawOutputManifest? raw = null;
        if (document.RawOutput is { } output)
        {
            raw = RawOutputCodec.Read(_blobs, binding, output);
            outputEvidence = (output, raw);
            if (verifyContents) _ = FileLogEvidence.Require(instance, contracts, context.Total, binding, context.Job.FileLogBaseline, raw);
            if (raw.FileLogBaseline != context.Job.FileLogBaseline) throw Invalid();
            if (collected && !raw.IsFinal) throw Invalid();
        }
        if (document.Stop is { } stop)
        {
            if (context.Job.ClosedElapsedMilliseconds is null || stop.ElapsedMilliseconds > context.Job.ClosedElapsedMilliseconds ||
                raw is null || stop.ObservedBytes > raw.ObservedBytes) throw Invalid();
            if (verifyContents) VerifyStop(context.Total, binding.StepId, document, stop);
        }
        if (document.ProviderControl is { } providerControl)
        {
            var reader = new ProviderControlReader(instance, database, contracts);
            if (verifyContents) _ = reader.Read(binding, providerControl);
            references?.AddRange(reader.ReadReferences(binding, providerControl));
        }
        else if (context.Total.Steps.Single(step => step.StepId == binding.StepId).Provider is not null &&
            document.Root is not null && document.Stage == "collected")
        {
            var published = ProviderTerminalCodec.Read(new OperationStateStore(instance, contracts).Read(binding.ParentJournalId).Root, context.Total)
                .SingleOrDefault(item => item.Binding == binding);
            if (published is not null) throw Invalid();
        }
        ExecutionAdapterObservation? adapterObservation = null;
        if (document.TaskAdapter is { } adapter)
        {
            var step = context.Total.Steps.Single(item => item.StepId == binding.StepId);
            var observed = AdapterObservationCodec.Read(_blobs, binding, document.RawOutput ?? throw Invalid(), step, adapter,
                references: references, depth: 0);
            adapterObservation = observed;
            TaskRetryEvidence.RequireInvocation(instance, contracts, context.Total, observed, terminal?.Invoke());
            references?.Add(adapter);
        }
        if (document.WorkspaceOutput is { } workspaceOutput)
        {
            var outputReferences = ProviderOutputCodec.Read(instance, database, contracts, binding, workspaceOutput,
                document.ProviderControl ?? throw Invalid(), document.Closure ?? throw Invalid(), verifyContents);
            references?.AddRange(outputReferences);
        }
        var evidence = (document, outputEvidence);
        if (!verifyContents) return evidence;
        var definition = Judgement(context.Total, binding.StepId);
        var scriptEvidence = collected && definition.Language != AutomationJudgementLanguage.Keywords && raw is not null
            ? RunJudgementStore.Read(instance, binding) : null;
        if (document.Generation != (scriptEvidence?.Generation ?? 0)) throw Invalid();
        if (document.ReasonCode == "execution_completion_missing")
        {
            var step = context.Total.Steps.Single(item => item.StepId == binding.StepId);
            if (!collected || document.Root is null || document.ExitCode != 0 || document.Engine != EngineOutcome.Succeeded ||
                document.Business != BusinessOutcome.Failed || document.Stop is not null || AcceptedClose(binding) is not null && !IsPublishedResult(binding, artifact) || raw is not { IsComplete: true } || step.Adapter is not null || step.Provider is not null ||
                definition.Language == AutomationJudgementLanguage.Keywords && definition.SuccessKeywords.IsEmpty && definition.FailureKeywords.IsEmpty ||
                definition.Language != AutomationJudgementLanguage.Keywords && scriptEvidence is null)
                throw Invalid();
        }
        if (definition.Language != AutomationJudgementLanguage.Keywords)
        {
            if (document.Business == BusinessOutcome.NotApplicable) throw Invalid();
            var decision = scriptEvidence?.Decision;
            if (document.ReasonCode == "execution_completion_missing")
            {
                if (decision is { Outcome: not BusinessOutcome.Unverified }) throw Invalid();
                return evidence;
            }
            if (document.Business != BusinessOutcome.Unverified && prior?.Business != document.Business &&
                (decision is null || decision.Outcome != document.Business ||
                    decision.ReasonCode != document.ReasonCode && document.ReasonCode != document.Stop?.ReasonCode)) throw Invalid();
            return evidence;
        }
        if (scriptEvidence is not null || document.Generation != 0) throw Invalid();
        var judgement = new AttemptBusinessJudgement(binding.AttemptId, definition);
        var retiredRaw = raw is not null && RunMediaRetention.IsRetired(instance, binding.RunId, RetirementContentKind.Logs);
        var continuous = false;
        RawReplayResult? replay = null;
        if (raw is not null && !retiredRaw)
        {
            if (judgement.Mode == ExecutionJudgementMode.None)
                RunLogFile.RequireAvailable(instance, document.RawOutput!);
            else if (database.AttemptReads?.Find(binding.ParentJournalId) is { } owner && document.RawOutput is { } rawReference)
            {
                replay = owner.Replay(binding, rawReference, raw, definition);
                continuous = replay.Continuous;
            }
            else continuous = RawOutputReplay.Read(_blobs, raw, line => judgement.ObserveLine(judgement.InputIdentity, line), false, null);
        }
        if (document.DailyAdapterTerminal)
        {
            var step = context.Total.Steps.Single(item => item.StepId == binding.StepId);
            if (judgement.Mode != ExecutionJudgementMode.None || !DailyAdapterEvidence.Applies(step) ||
                adapterObservation is null || raw is null) throw Invalid();
            var decision = DailyAdapterEvidence.Decide(step, adapterObservation, raw, document.Engine, prior?.Engine == EngineOutcome.Succeeded);
            if (decision.Outcome != document.Business || decision.ReasonCode != document.ReasonCode) throw Invalid();
            return evidence;
        }
        if (judgement.Mode == ExecutionJudgementMode.None && document.TaskAdapter is not null &&
            document.Business != BusinessOutcome.Unverified && prior?.Business != document.Business)
        {
            var step = context.Total.Steps.Single(item => item.StepId == binding.StepId);
            var observed = adapterObservation ?? throw Invalid();
            var decision = AdapterBusinessPolicy.Decide(step.Tasks.Select(TaskAdapterProtocol.ReadTask).ToImmutableArray(), observed.Observations);
            if (document.Root is null || document.Stage != "collected" || document.Business != decision.Outcome ||
                document.ReasonCode != decision.ReasonCode && document.ReasonCode != document.Stop?.ReasonCode) throw Invalid();
            return evidence;
        }
        if (document.Business == BusinessOutcome.NotApplicable)
        {
            if (judgement.Mode != ExecutionJudgementMode.None || document.Root is null || document.Stage != "collected" && document.ExitCode is null ||
                context.Total.Steps.Single(item => item.StepId == binding.StepId) is { Adapter: not null, Purpose: not "initialization" } ||
                document.ReasonCode != "execution_judgement_not_applicable" && document.ReasonCode != document.Stop?.ReasonCode) throw Invalid();
            return evidence;
        }
        if (document.ReasonCode == "execution_completion_missing")
        {
            if (!retiredRaw && (!continuous || (replay?.Business ?? judgement.Business) != BusinessOutcome.Unverified)) throw Invalid();
            return evidence;
        }
        if (document.Business != BusinessOutcome.Unverified && prior?.Business != document.Business &&
            !retiredRaw && (!continuous || (replay?.ReasonCode ?? judgement.Decision?.ReasonCode) is not { } reason ||
                (replay?.Business ?? judgement.Business) != document.Business || reason != document.ReasonCode)) throw Invalid();
        if (document.Business == BusinessOutcome.Partial && prior?.Business != BusinessOutcome.Partial) throw Invalid();
        return evidence;
    }

    private bool IsPublishedResult(StepEvidenceBinding binding, BlobReference artifact)
    {
        var parent = new OperationRecoveryStore(database).ReadJournal(binding.ParentJournalId);
        if (parent.Kind != JournalKind.RunAttempt || parent.OperationId != binding.ParentOperationId || parent.PlanDigest != binding.PlanDigest)
            throw Invalid();
        var projected = new OperationStateStore(instance, contracts).ReadAt(parent.JournalId, parent.Revision) ?? throw Invalid();
        if (projected.Phase != parent.Phase || projected.PlanDigest != parent.PlanDigest || projected.PlanPath != parent.PlanPath)
            throw Invalid();
        // Admission freezes business changes after close; only the exact already indexed artifact can survive that boundary.
        return StepResultCodec.ReadAll(projected.Root).Any(item => item.Binding == binding && item.Artifact == artifact && item.Stage == "collected");
    }

    private void VerifyStop(ExecutionPlan total, string stepId, StepEvidenceDocument document, StepStopObservation stop)
    {
        var elapsed = TimeSpan.FromMilliseconds(stop.ElapsedMilliseconds);
        var idle = elapsed - TimeSpan.FromMilliseconds(stop.LastOutputElapsedMilliseconds);
        var business = stop.BusinessAcceptedElapsedMilliseconds.HasValue ? document.Business : (BusinessOutcome?)null;
        if (business is not (null or BusinessOutcome.Succeeded or BusinessOutcome.Partial or BusinessOutcome.Failed)) throw Invalid();
        var sinceBusiness = stop.BusinessAcceptedElapsedMilliseconds is { } accepted ? elapsed - TimeSpan.FromMilliseconds(accepted) : (TimeSpan?)null;
        var cause = StepStopPolicy.Evaluate(Limits(total, stepId), elapsed, idle, business, sinceBusiness, observeStall: true);
        if (cause == StepStopCause.Continue || StepStopProof.Reason(cause) != stop.ReasonCode) throw Invalid();
    }

    private T ReadPlan<T>(BlobReference reference, Func<ReadOnlyMemory<byte>, T> decode, bool content)
    {
        if (!content) StepEvidenceCodec.Plan(reference);
        if (reference.SizeBytes is < 1 or > StrictJson.MaximumBytes) throw Invalid();
        using var input = _blobs.OpenVerified(reference); var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
        return decode(bytes);
    }

    private void RequireContextBinding(StepEvidenceBinding binding)
    {
        if (binding.InstanceId != instance.InstanceId || binding.ParentJournalId == Guid.Empty || binding.ParentOperationId == Guid.Empty ||
            binding.RunId == Guid.Empty || binding.AttemptId == Guid.Empty) throw Invalid();
    }

    private static IOException Invalid() => new("execution_step_evidence_unbound");
}

internal sealed record StepEvidenceBinding(Guid InstanceId, Guid ParentJournalId, Guid ParentOperationId,
    Guid RunId, Guid AttemptId, string StepId, string JobName, Guid WriterId, int SessionId, string PlanDigest);
