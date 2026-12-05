using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

[SupportedOSPlatform("windows")]
public sealed class ConfigurationEditorProcess : IDisposable
{
    private readonly ConfigurationWriterProcess _writer;

    public ConfigurationEditorProcess(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        Guid sessionId, string subject)
    {
        lease.VerifyHeld(instance);
        _writer = new(instance, lease, new EditWriterScope(instance, database, contracts, sessionId, subject), null, false);
    }

    public OwnedWorkerIdentity Start() => _writer.Start(null);
    public OwnedWorkerIdentity Start(string executable, string expectedSha256, IReadOnlyList<string> arguments, string workingDirectory) =>
        _writer.Start(executable, expectedSha256, arguments, workingDirectory, null);
    internal bool HasExited() => _writer.HasExited();
    public Task<StoppedConfigurationEditor> StopAsync(TimeSpan timeout) => _writer.StopAsync(timeout);
    public void Dispose() => _writer.Dispose();
}

[SupportedOSPlatform("windows")]
internal sealed class EditWriterScope : IConfigurationWriterScope
{
    private readonly ConfigurationEditStore _edits;
    private readonly JobClosureStore _closures;
    private readonly WriterAdmissionStore _admission;
    private readonly JournalWriterStore _writers;
    private readonly string _subject;
    public Guid OperationId { get; }
    public Guid ProcessScopeId => OperationId;
    public ImmutableArray<Guid> JournalIds { get; }
    public ConfigurationEditorCommand? Command { get; }

    internal EditWriterScope(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Guid sessionId, string subject)
    {
        OperationId = sessionId; _subject = subject;
        _edits = new(instance, database, contracts); _closures = new(instance, database, contracts);
        _admission = new(instance, database, contracts); _writers = new(database);
        var session = Required();
        ConfigurationEditStore.RequireOpen(session, 1, ConfigurationEditPhase.Prepared);
        _admission.RequireEditorAdmission(sessionId);
        var plans = new ConfigurationPlanCodec(instance, new(instance, contracts));
        foreach (var resource in session.Resources)
        {
            var plan = plans.Read(RuntimePayloadStore.PlanReference(instance, resource.PlanPath, resource.PlanDigest));
            if (plan.EditPolicy is null) throw new IOException("configuration_editor_write_policy_required");
            if (resource == session.Resources[0]) Command = plan.Editor;
            else if ((Command is null) != (plan.Editor is null) || Command is not null && !EditorCommandPolicy.Equal(Command, plan.Editor!))
                throw new IOException("configuration_editor_command_unbound");
        }
        JournalIds = session.Resources.Select(resource => resource.JournalId).OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToImmutableArray();
    }

    public void RequirePrepared()
    {
        ConfigurationEditStore.RequireOpen(Required(), 1, ConfigurationEditPhase.Prepared);
        _admission.RequireEditorAdmission(OperationId);
    }
    public void RequireStart()
    {
        ConfigurationEditStore.RequireOpen(Required(), 2, ConfigurationEditPhase.Editing);
        _admission.RequireEditorAdmission(OperationId);
    }
    public void RegisterJob(OwnedWorkerJob job) => _writers.RegisterJob(JournalIds, job, null, null);
    public void RecordRoot(string jobName, ProcessIdentity root) => _closures.RecordRoot(OperationId, JournalIds, jobName, root);
    public void CloseAdmission(long elapsedMilliseconds) => _admission.CloseEditorAdmission(OperationId);
    public FrozenJobClosure BindClosure(FrozenJobClosure closure, long elapsedMilliseconds) => closure;
    public BlobReference RecordClosed(FrozenJobClosure closure) => _closures.RecordClosed(closure);
    private ConfigurationEditStatus Required() => _edits.Read(OperationId, _subject) ?? throw new ConfigurationException("configuration_edit_missing");
}
