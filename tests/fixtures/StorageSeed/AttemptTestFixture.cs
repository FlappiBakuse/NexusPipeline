using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.StorageTests;

internal sealed record AttemptTestFixture(ExecutionPlanFixture Source, NexusStateDatabase Database, RunAttemptPlan Plan,
    FrozenConfigurationExchange Configuration, BlobReference ConfigurationReference)
{
    internal Guid JournalId => Guid.Parse(Plan.JournalId);
    internal RuntimeInstance Instance => Source.Instance;
    internal string Root => Source.Root;

    internal static AttemptTestFixture Create(long configurationRevision = 1)
    {
        var source = ExecutionPlanFixture.CreateManagedPaths();
        var stepId = "binding-" + source.Plan.Steps[0].BindingId + "-0000";
        var execution = source.Plan with {
            Selection = [source.Plan.Selection[0] with { StepId = stepId }],
            Steps = [source.Plan.Steps[0] with { StepId = stepId }],
            ConfigurationSlots = [source.Plan.ConfigurationSlots[0] with { StepId = stepId, ExpectedRevision = configurationRevision }]
        };
        execution = execution with { RetryPolicy = ExecutionRetryAuthority.Capture(execution,
            new Dictionary<string, int> { [execution.Steps[0].ScriptId] = 2 }, new(true, 0)) };
        execution = execution with { PhysicalClaims = ExecutionPlanResources.Capture(execution) };
        execution = execution with { ResourceKeys = ExecutionPlanResources.Derive(execution) };
        source = source with { Plan = execution };
        var database = source.Database;
        using var total = source.Codec.Freeze(source.Plan);
        var plan = AttemptPlanSeed.Create(source, total);
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        var target = source.Plan.Steps[0].ConfigurationTargets.Single();
        var candidate = Path.Combine(source.Root, "candidate");
        Directory.CreateDirectory(candidate);
        File.WriteAllBytes(Path.Combine(candidate, "settings.bin"), [9, 10, 11]);
        var configuration = new FrozenConfigurationExchange(source.Instance.InstanceId, Guid.NewGuid(), Guid.NewGuid(), JournalKind.ConfigExchange,
            target, PhysicalObjectIdentity.Read(Path.GetDirectoryName(target)!), scanner.CaptureArchive(target, source.Blobs, default),
            scanner.CaptureArchive(candidate, source.Blobs, default));
        var step = source.Plan.Steps[0];
        var saved = new ConfigurationRevision(new(Guid.Parse(step.BindingId!), "main"), configurationRevision,
            Guid.Parse(step.UserId!), Guid.Parse(step.ScriptId), new(1, new('c', 64), null, false), configuration.Candidate.Snapshot);
        using var state = new RunStateCodec(source.Instance, source.Blobs).Freeze(new(source.Instance.InstanceId,
            Guid.Parse(plan.OperationId), configuration.OperationId, saved, 1, true, []));
        configuration = configuration with { RunState = state.Reference };
        using var prepared = new ConfigurationPlanCodec(source.Instance, source.Blobs).Freeze(configuration);
        var log = source.Plan.Steps[0].LogTargets.Single().ScopePath;
        var beforeLog = scanner.CaptureArchive(log, source.Blobs, default);
        plan = plan with
        {
            ConfigurationPlans = [new() { StepId = step.StepId, Plan = new() { RelativePath = prepared.Reference.RelativePath, SizeBytes = prepared.Reference.SizeBytes, Sha256 = prepared.Reference.Sha256 } }],
            InitialLogs = [new()
            {
                Path = log, ParentIdentity = Identity(PhysicalObjectIdentity.Read(Path.GetDirectoryName(log)!)), Before = Tree(beforeLog.Snapshot),
                OriginalObjects = beforeLog.OriginalObjects.Select(item => new FileTreePhysicalObject { RelativePath = item.RelativePath, Identity = Identity(item.Identity) }).ToArray()
            }]
        };
        return new(source, database, plan, configuration, prepared.Reference);
    }

    internal AttemptAcceptanceResult Accept(IAttemptPersistenceObserver? observer = null) =>
        new RunAttemptAcceptance(Instance, new(), Database, observer).Accept(
            new OperationIdentity(Guid.Parse(Plan.OperationId), "fixture-attempt", new string('b', 64), "fixture.attempt"), Plan, DateTimeOffset.UtcNow);

    internal JournalRecoveryResult Recover(Func<Guid, AttemptWriterObservation>? writers = null, IAttemptPersistenceObserver? observer = null)
    {
        using var lease = InstanceLease.Acquire(Instance, new());
        var journal = new OperationRecoveryStore(Database).ReadSnapshot().Journals.Single(item => item.JournalId == JournalId);
        return new PreparedRecoveryHandler(Instance, new(), Database,
            writers ?? (id => new(Instance.InstanceId, id, true, WriterState.Stopped)), observer, null).Prepare(journal).Execute();
    }

    private static ExecutionValuesPhysicalIdentity Identity(PhysicalObjectIdentity identity) => new() { VolumeSerial = identity.VolumeSerial, FileId = identity.FileId };
    private static FileTree Tree(FileTreeSnapshot tree) => new()
    {
        Shape = tree.Shape.ToString().ToLowerInvariant(), Entries = tree.Entries.Select(item => new FileTreeEntriesItem
            { RelativePath = item.RelativePath, Kind = item.Kind.ToString().ToLowerInvariant(), SizeBytes = item.SizeBytes, Sha256 = item.Sha256 }).ToArray()
    };
}

internal static class AttemptPlanSeed
{
    internal static RunAttemptPlan Create(ExecutionPlanFixture fixture, PreparedExecutionPlan total)
    {
        var runId = fixture.Plan.RunId;
        var attemptId = Guid.NewGuid().ToString("D");
        return new()
        {
            Format = "nexus.execution.run-attempt-plan", Version = 1, InstanceId = fixture.Instance.InstanceId.ToString("D"),
            OperationId = Guid.NewGuid().ToString("D"), JournalId = Guid.NewGuid().ToString("D"), RunId = runId,
            AttemptId = attemptId, AttemptOrdinal = 1, ConfigurationPlans = [], InitialLogs = [],
            ExecutionPlan = new() { RelativePath = total.Reference.RelativePath, SizeBytes = total.Reference.SizeBytes, Sha256 = total.Reference.Sha256 },
            OutputDirectory = $"runs/{runId}/{attemptId}", LogDirectory = $"logs/{runId}/{attemptId}", ResourceKeys = fixture.Plan.ResourceKeys
        };
    }
}
