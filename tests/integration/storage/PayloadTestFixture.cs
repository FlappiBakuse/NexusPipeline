using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Core.Configuration;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed record PayloadTestFixture(string Root, RuntimeInstance Instance, NexusStateDatabase Database, FileTreeScanner Scanner,
    PayloadApplyRoots Roots, FrozenPayloadApply Plan, PayloadPlanCodec Codec) : IDisposable
{
    internal static PayloadTestFixture Create(JournalKind kind, PayloadAction action)
    {
        if (kind != JournalKind.UpdateApply) throw new ArgumentOutOfRangeException(nameof(kind));
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "payload-plan-" + Guid.NewGuid().ToString("N"));
        var contracts = new ContractReader();
        var instance = new InstanceRoot(contracts).OpenOrCreate(Path.Combine(root, "runtime"));
        var database = NexusStateDatabase.CreateFresh(instance, null);
        var roots = new PayloadApplyRoots(Path.Combine(root, "host-payload"), Path.Combine(root, "extensions"));
        Directory.CreateDirectory(roots.ExtensionPayloadRoot);
        var target = roots.HostPayloadRoot;
        if (action != PayloadAction.Install)
        {
            Directory.CreateDirectory(target);
            File.WriteAllBytes(Path.Combine(target, "README.md"), [0, 1, 255]);
        }
        var candidate = Path.Combine(root, "candidate");
        if (action != PayloadAction.Remove)
        {
            Directory.CreateDirectory(candidate);
            File.WriteAllBytes(Path.Combine(candidate, "README.md"), [3, 5, 7]);
        }
        var blobs = new RuntimePayloadStore(instance, contracts);
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        var archive = new RuntimeTreeTransfer(scanner, blobs);
        var plan = new FrozenPayloadApply(instance.InstanceId, Guid.NewGuid(), Guid.NewGuid(), kind, action,
            null, target, PhysicalObjectIdentity.Read(Path.GetDirectoryName(target)!),
            archive.Capture(target, default), archive.Capture(candidate, default),
            ["maintenance:host-payload"]);
        plan = UpdateSourceSeed.Bind(instance, database, plan, candidate);
        return new(root, instance, database, scanner, roots, plan, new(instance, contracts, blobs, roots));
    }

    internal PayloadAcceptanceResult Accept(IPayloadPersistenceObserver? observer = null) =>
        new PayloadApplyAcceptance(Instance, new(), Database, Roots, observer).Accept(
            new OperationIdentity(Plan.OperationId, "fixture-payload", new string('a', 64), "fixture.payload"), Plan, DateTimeOffset.UtcNow);

    internal JournalRecoveryResult Recover(Func<Guid, PayloadWriterObservation>? deny = null, IPayloadPersistenceObserver? observer = null)
    {
        using var lease = InstanceLease.Acquire(Instance, new());
        JournalRecoveryResult Execute()
        {
            var journal = new OperationRecoveryStore(Database).ReadJournal(Plan.JournalId);
            PayloadWriterObservation Observe(Guid id)
            {
                var writers = new JournalWriterStore(Database);
                var native = writers.Observe(id, writers.RequireCurrentExecutor(id, null));
                var actual = new PayloadWriterObservation(Instance.InstanceId, id, native.IsComplete, native.State);
                var requested = deny?.Invoke(id);
                return requested is not null && (requested.InstanceId != Instance.InstanceId || requested.JournalId != id ||
                    !requested.IsComplete || requested.State != WriterState.Stopped) ? requested : actual;
            }
            return new PreparedPayloadHandler(Instance, new(), Database, Roots, Plan.Kind, Observe, observer, null, null, null)
                .Prepare(journal).Execute();
        }
        return Execute();
    }

    public void Dispose() { }
}
