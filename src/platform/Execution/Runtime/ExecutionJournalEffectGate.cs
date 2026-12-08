using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionJournalEffectGate
{
    internal static EffectGateSnapshot EnterExecution(this JournalEffectGate gate, AttemptWriterState state, string stepId, string role)
        => gate.EnterVerified(state.Journal, state.Gate.Revision, (connection, transaction) =>
        {
            AttemptWriterState.RequireCursor(connection, transaction, state.Journal, EffectGateState.Unentered, true);
            ExecutionStepAdmission.RequireOpenRoles(state.Total, state.Jobs, stepId, role, state.Latest.Root);
            ExecutionStepAdmission.RequireJobsInside(connection, transaction, state.Journal.JournalId, state.AllJobs);
        });
}
