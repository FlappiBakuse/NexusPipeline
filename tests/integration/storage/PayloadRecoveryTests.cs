using NexusPipeline.Platform.Maintenance;
using System.Security.Cryptography;
using System.Collections.Immutable;
using NexusPipeline.Core.Configuration;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class PayloadRecoveryTests
{

    [Theory(DisplayName = "Prepared Payload Recovery Seals Entry And Commits No Effects Without Changing The Original Site")]
    [InlineData(JournalKind.UpdateApply, PayloadAction.Upgrade)]
    public void SealsUnexecutedPayload(JournalKind kind, PayloadAction action)
    {
        using var fixture = PayloadTestFixture.Create(kind, action);
        fixture.Accept();
        var before = fixture.Scanner.Capture(fixture.Plan.TargetPath, default);
        Assert.Equal(JournalRecoveryResult.NotExecuted, fixture.Recover());
        var snapshot = new OperationRecoveryStore(fixture.Database).ReadSnapshot();
        var journal = Assert.Single(snapshot.Journals, item => item.JournalId == fixture.Plan.JournalId);
        Assert.Equal(JournalPhase.Committed, journal.Phase);
        Assert.Empty(snapshot.Isolations);
        Assert.All(snapshot.FileEffects.Where(item => item.JournalId == fixture.Plan.JournalId), item => Assert.Equal(FileEffectState.NotExecuted, item.State));
        Assert.Equal(EffectGateState.Sealed, new JournalEffectGate(fixture.Database).Read(journal.JournalId).State);
        Assert.Equal(before.Entries, fixture.Scanner.Capture(fixture.Plan.TargetPath, default).Entries);
        var evidence = JournalBytes(fixture);
        Assert.Equal(JournalRecoveryResult.AlreadyCompleted, fixture.Recover());
        Assert.Equal(evidence, JournalBytes(fixture));
        Assert.Equal(snapshot.Revision, new OperationRecoveryStore(fixture.Database).ReadSnapshot().Revision);
    }



    [Fact(DisplayName = "Unknown Payload Intent Bytes Are Rejected Before Any Recovery Metadata Is Changed")]
    public void PreservesUnknownIntents()
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        var accepted = fixture.Accept();
        var replacement = """{"format":"unknown-preserve-this-intent"}"""u8.ToArray();
        using var connection = fixture.Database.Open();
        Assert.Equal(1, fixture.Database.Write((writer, transaction) =>
            DatabaseConnections.Execute(writer, transaction, "UPDATE main.runtime_payloads SET bytes=$0 WHERE reference=$1;",
                replacement, accepted.Plan.RelativePath), false));
        var evidence = JournalBytes(fixture);
        var revision = new OperationRecoveryStore(fixture.Database).ReadSnapshot().Revision;
        Assert.ThrowsAny<Exception>(() => fixture.Recover());
        Assert.Equal(evidence, JournalBytes(fixture));
        Assert.Equal(revision, new OperationRecoveryStore(fixture.Database).ReadSnapshot().Revision);
        Assert.Equal(EffectGateState.Unentered, new JournalEffectGate(fixture.Database).Read(fixture.Plan.JournalId).State);
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT bytes FROM main.runtime_payloads WHERE reference=$0;", accepted.Plan.RelativePath);
        Assert.Equal(replacement, Assert.IsType<byte[]>(command.ExecuteScalar()));
    }

    [Fact(DisplayName = "Prepared Payload Session Rejects A Changed Registration Before Sealing Or Projecting")]
    public void RejectsChangedRegistration()
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        fixture.Accept();
        var id = fixture.Plan.JournalId;
        var session = new PreparedPayloadSession(fixture.Instance, id, new(), fixture.Database, fixture.Roots,
            () => new(fixture.Instance.InstanceId, id, true, WriterState.Stopped), null);
        var evidence = JournalBytes(fixture);
        var registration = new OperationRecoveryStore(fixture.Database);
        fixture.Database.Write((connection, transaction) =>
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE main.operation_journals SET plan_path=$path,plan_digest=$digest WHERE journal_id=$id;";
            var digest = new string('f', 64);
            command.Parameters.AddWithValue("$path", $"blobs/plans/{digest}.json");
            command.Parameters.AddWithValue("$digest", digest);
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            Assert.Equal(1, command.ExecuteNonQuery());
            return true;
        }, false);

        Assert.Throws<IOException>(session.SealEffectEntry);
        Assert.Throws<IOException>(() => session.Inspect());
        Assert.Throws<IOException>(() => session.Quarantine("payload_prepared_no_effect_unverified"));
        Assert.Equal(EffectGateState.Unentered, new JournalEffectGate(fixture.Database).Read(id).State);
        Assert.Equal(JournalPhase.Prepared, registration.ReadJournal(id).Phase);
        Assert.All(registration.ReadSnapshot().FileEffects.Where(item => item.JournalId == id),
            item => Assert.Equal(FileEffectState.Pending, item.State));
        Assert.Equal(evidence, JournalBytes(fixture));
    }

    private static string[] JournalBytes(PayloadTestFixture fixture) => OperationStateFixture.Fingerprints(fixture.Instance);
}
