using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.StorageTests;

internal sealed record MixedRecoveryFixture(AttemptTestFixture Attempt, PayloadApplyRoots Roots, OperationRecoveryStore Registry)
{
    internal static MixedRecoveryFixture Create()
    {
        var attempt = AttemptTestFixture.Create();
        attempt = attempt with { Plan = attempt.Plan with { JournalId = Id(4).ToString("D") } };
        var roots = new PayloadApplyRoots(Path.Combine(attempt.Root, "host-payload"), Path.Combine(attempt.Root, "extensions"));
        Directory.CreateDirectory(roots.ExtensionPayloadRoot);
        var fixture = new MixedRecoveryFixture(attempt, roots, new(attempt.Database));
        fixture.Configuration(JournalKind.ConfigExchange, 1);
        fixture.Configuration(JournalKind.ConfigEdit, 2);
        attempt.Accept();
        return fixture;
    }

    internal IReadOnlyList<IJournalRecoveryHandler> Handlers() => [
        new ConfigurationRecoveryHandler(Attempt.Instance, new(), Attempt.Database, JournalKind.ConfigExchange, id => new(Attempt.Instance.InstanceId, id, true, WriterState.Stopped), null),
        new ConfigurationRecoveryHandler(Attempt.Instance, new(), Attempt.Database, JournalKind.ConfigEdit, id => new(Attempt.Instance.InstanceId, id, true, WriterState.Stopped), null),
        new PreparedRecoveryHandler(Attempt.Instance, new(), Attempt.Database, id => new(Attempt.Instance.InstanceId, id, true, WriterState.Stopped), null, null),
    ];

    private void Configuration(JournalKind kind, int ordinal)
    {
        var target = Path.Combine(Attempt.Root, "configuration-" + ordinal);
        File.WriteAllBytes(target, [20, (byte)ordinal]);
        var archiveScanner = new FileTreeScanner(SnapshotBudget.Default);
        var before = archiveScanner.CaptureArchive(target, Attempt.Source.Blobs, default);
        var plan = new FrozenConfigurationExchange(Attempt.Instance.InstanceId, Guid.NewGuid(), Id(ordinal), kind, target,
            PhysicalObjectIdentity.Read(Attempt.Root), before, before);
        using var prepared = new ConfigurationPlanCodec(Attempt.Instance, Attempt.Source.Blobs).Freeze(plan);
        var registered = new RegisteredJournal(plan.JournalId, plan.OperationId, kind, JournalPhase.Prepared, 1,
            prepared.Reference.RelativePath, prepared.Reference.Sha256, ["configuration:" + ordinal]);
        Registry.AcceptPrepared(new(plan.OperationId, "fixture", prepared.Reference.Sha256, "fixture.configuration"), registered,
            [new(plan.JournalId, "install-candidate", FileEffectAction.InstallCandidate, FileEffectState.Pending, prepared.Reference.Sha256, null)], DateTimeOffset.UtcNow, null);
        Initial(registered);
    }

    private void Initial(RegisteredJournal journal)
    {
        var wire = new ExecutionJournal
        {
            Format = "nexus.execution.journal", Version = 1, InstanceId = Attempt.Instance.InstanceId.ToString("D"),
            JournalId = journal.JournalId.ToString("D"), OperationId = journal.OperationId.ToString("D"),
            OperationKind = char.ToLowerInvariant(journal.Kind.ToString()[0]) + journal.Kind.ToString()[1..],
            Phase = "prepared", Revision = 1, UpdatedAt = "2026-10-19T00:00:00Z", PlanPath = journal.PlanPath,
            PlanDigest = journal.PlanDigest, ResourceKeys = journal.ResourceKeys, Participants = [], Receipts = []
        };
        new OperationStateStore(Attempt.Instance, new()).Create(JsonSerializer.SerializeToUtf8Bytes(wire));
    }

    private static Guid Id(int ordinal) => Guid.Parse($"00000000-0000-0000-0000-{ordinal:000000000000}");
}
