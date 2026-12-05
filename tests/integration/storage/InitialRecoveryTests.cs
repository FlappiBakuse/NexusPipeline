using NexusPipeline.Platform.Maintenance;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.StorageTests;

public sealed class InitialRecoveryTests
{
    [Fact(DisplayName = "An Accepted Initial Configuration Without A File Journal Requires Positive No Effect Evidence And Replays As Completed")]
    public void ProvesUnenteredAcceptance()
    {
        var fixture = Create();
        var identity = PhysicalObjectIdentity.Read(fixture.Target);
        var before = Fingerprints(fixture.Instance.RuntimeRoot);
        var evidence = new OperationStateRecoveryEvidence(fixture.Instance, fixture.Journals, null);
        evidence.VerifyRecognizedAll([fixture.Registered]);
        var work = fixture.Handler.Prepare(fixture.Registered);
        Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot));
        Assert.Equal(JournalRecoveryResult.NotExecuted, work.Execute());
        var current = AssertRegistration(fixture.Registry, fixture.Registered, JournalPhase.Committed);
        evidence.VerifyAll([current]);
        Assert.Empty(fixture.Registry.ReadSnapshot().Isolations);
        var effect = Assert.Single(fixture.Outbox.Read(current.JournalId));
        Assert.Equal(current.JournalId, effect.JournalId);
        Assert.Equal(FileEffectAction.InstallCandidate, effect.Action);
        Assert.Equal(FileEffectState.NotExecuted, effect.State);
        Assert.NotNull(effect.ReceiptDigest);
        Assert.Equal(identity, PhysicalObjectIdentity.Read(fixture.Target));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(fixture.Target));
        var history = fixture.Journals.ReadAllRevisions(current.JournalId).Select(item => item.Export()).ToArray();
        Assert.Equal(JournalRecoveryResult.AlreadyCompleted, fixture.Handler.Prepare(current).Execute());
        Assert.Equal(current.Revision, AssertRegistration(fixture.Registry, current, JournalPhase.Committed).Revision);
        Assert.Equal(history, fixture.Journals.ReadAllRevisions(current.JournalId).Select(item => item.Export()));
        Assert.Equal(effect, Assert.Single(fixture.Outbox.Read(current.JournalId)));
        Assert.Equal(identity, PhysicalObjectIdentity.Read(fixture.Target));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(fixture.Target));
    }

    [Theory(DisplayName = "An Unproven Initial Site Gets A Recognized Isolation Without Moving Or Overwriting Any Configuration")]
    [InlineData("changed-target")]
    [InlineData("unknown-workspace")]
    [InlineData("unknown-writers")]
    public void IsolatesUnprovenSites(string fault)
    {
        var fixture = Create(unknownWriters: fault == "unknown-writers");
        if (fault == "changed-target") File.WriteAllText(fixture.Target, "unknown target bytes");
        var workPath = Path.Combine(Path.GetDirectoryName(fixture.Target)!, ".nexus-" + fixture.Registered.JournalId.ToString("D"));
        if (fault == "unknown-workspace") { Directory.CreateDirectory(workPath); File.WriteAllText(Path.Combine(workPath, "foreign.data"), "preserve"); }
        var targetIdentity = PhysicalObjectIdentity.Read(fixture.Target);
        var beforeTarget = File.ReadAllBytes(fixture.Target);
        var effects = fixture.Outbox.Read(fixture.Registered.JournalId);
        Assert.Equal(JournalRecoveryResult.Quarantined, fixture.Handler.Prepare(fixture.Registered).Execute());
        Assert.Equal(targetIdentity, PhysicalObjectIdentity.Read(fixture.Target));
        Assert.Equal(beforeTarget, File.ReadAllBytes(fixture.Target));
        var journal = AssertRegistration(fixture.Registry, fixture.Registered, JournalPhase.Quarantined);
        var isolation = Assert.Single(fixture.Registry.ReadSnapshot().Isolations);
        Assert.Equal(journal.JournalId, isolation.JournalId);
        Assert.Equal(Assert.Single(journal.ResourceKeys), isolation.ResourceKey);
        Assert.Equal(effects, fixture.Outbox.Read(journal.JournalId));
        if (fault == "unknown-workspace") Assert.Equal("preserve", File.ReadAllText(Path.Combine(workPath, "foreign.data")));
    }

    [Theory(DisplayName = "Unknown Or Unbound Initial Evidence Is Rejected Before Creating A Replacement Journal")]
    [InlineData("unknown-version")]
    [InlineData("unbound-operation")]
    [InlineData("started-effect")]
    public void RejectsUnboundEvidence(string fault)
    {
        var fixture = Create(fault: fault);
        var before = Fingerprints(fixture.Instance.RuntimeRoot);
        if (fault == "unknown-version")
            Assert.Equal("unsupported_or_invalid_contract", Assert.Throws<JsonException>(() => fixture.Handler.Prepare(fixture.Registered)).Message);
        else
        {
            var reason = fault == "unbound-operation" ? "missing_configuration_journal_plan_unbound" : "missing_configuration_journal_has_effect_receipts";
            Assert.Equal(reason, Assert.Throws<IOException>(() => fixture.Handler.Prepare(fixture.Registered)).Message);
        }
        Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot));
        Assert.ThrowsAny<IOException>(() => fixture.Journals.Read(fixture.Registered.JournalId));
        Assert.Equal(fixture.Registered.Revision, AssertRegistration(fixture.Registry, fixture.Registered, JournalPhase.Prepared).Revision);
    }

    [Fact(DisplayName = "An Existing Empty Initial Directory Is Unrecognized Evidence And Cannot Be Filled In As An Absent Journal")]
    public void RejectsExistingDirectories()
    {
        var fixture = Create();
        var directory = Path.Combine(fixture.Instance.RuntimeRoot, "journals", fixture.Registered.JournalId.ToString("D"));
        Directory.CreateDirectory(directory);
        var identity = PhysicalObjectIdentity.Read(directory);
        var evidence = new OperationStateRecoveryEvidence(fixture.Instance, fixture.Journals, null);
        Assert.Equal("journal_history_limit_or_missing", Assert.Throws<IOException>(() => evidence.VerifyRecognizedAll([fixture.Registered])).Message);
        Assert.Equal("journal_history_limit_or_missing", Assert.Throws<IOException>(() => fixture.Handler.Prepare(fixture.Registered)).Message);
        Assert.Equal(identity, PhysicalObjectIdentity.Read(directory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
    }

    internal static RegisteredJournal AssertRegistration(OperationRecoveryStore registry, RegisteredJournal expected, JournalPhase phase)
    {
        var actual = registry.ReadOperationJournal(expected.OperationId);
        Assert.Equal(expected.ResourceKeys.Order(StringComparer.Ordinal), actual.ResourceKeys.Order(StringComparer.Ordinal));
        Assert.Equal(expected with { Phase = phase, Revision = actual.Revision, ResourceKeys = actual.ResourceKeys }, actual);
        return actual;
    }

    private static Fixture Create(string? fault = null, bool unknownWriters = false)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, Guid.NewGuid().ToString("N"));
        var contracts = new ContractReader();
        var instance = new InstanceRoot(contracts).OpenOrCreate(Path.Combine(root, "runtime"));
        var database = NexusStateDatabase.CreateFresh(instance, null);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var target = Path.Combine(root, "target.config");
        var candidate = Path.Combine(root, "input.config");
        File.WriteAllBytes(target, [1, 2, 3]);
        File.WriteAllBytes(candidate, [4, 5]);
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        var archive = new RuntimeTreeTransfer(scanner, blobs);
        var plan = new FrozenConfigurationExchange(instance.InstanceId, Guid.NewGuid(), Guid.NewGuid(), JournalKind.ConfigExchange,
            target, PhysicalObjectIdentity.Read(root), archive.Capture(target, CancellationToken.None), archive.Capture(candidate, CancellationToken.None));
        using var preparedPlan = new ConfigurationPlanCodec(instance, blobs).Freeze(plan);
        var reference = preparedPlan.Reference;
        if (fault is "unknown-version" or "unbound-operation")
        {
            var changed = JsonNode.Parse(File.ReadAllBytes(Path.Combine(instance.RuntimeRoot, reference.RelativePath)))!.AsObject();
            if (fault == "unknown-version") changed["version"] = 17;
            else changed["operationId"] = Guid.NewGuid().ToString("D");
            reference = blobs.PersistPlan(JsonSerializer.SerializeToUtf8Bytes(changed));
        }
        var registered = new RegisteredJournal(plan.JournalId, plan.OperationId, plan.Kind, JournalPhase.Prepared, 1,
            reference.RelativePath, reference.Sha256, ["configuration:fixture"]);
        var registry = new OperationRecoveryStore(database);
        registry.AcceptPrepared(new(plan.OperationId, "fixture", reference.Sha256, "configuration.exchange"), registered,
            [new(plan.JournalId, "install-candidate", FileEffectAction.InstallCandidate, FileEffectState.Pending, reference.Sha256, null)], DateTimeOffset.UtcNow, null);
        if (fault == "started-effect") new FileEffectOutbox(database).Record(plan.JournalId, "install-candidate", FileEffectState.Pending, FileEffectState.Started, new string('d', 64), null);
        var handler = new ConfigurationRecoveryHandler(instance, contracts, database, plan.Kind,
            id => new(instance.InstanceId, id, !unknownWriters, unknownWriters ? WriterState.Unknown : WriterState.Stopped), null);
        return new(instance, registered, registry, new(instance, contracts), new(database), handler, target);
    }

    private static string[] Fingerprints(string root)
    {
        var database = Path.Combine(root, "state", "nexus.db");
        // SQLite readers can maintain the shared-memory index and create an empty WAL without changing persistent pages.
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !StringComparer.OrdinalIgnoreCase.Equals(path, database + "-shm") &&
                !(StringComparer.OrdinalIgnoreCase.Equals(path, database + "-wal") && new FileInfo(path).Length == 0))
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(root, path) + ":" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
    }
    private sealed record Fixture(RuntimeInstance Instance, RegisteredJournal Registered, OperationRecoveryStore Registry,
        OperationStateStore Journals, FileEffectOutbox Outbox, ConfigurationRecoveryHandler Handler, string Target);
}
