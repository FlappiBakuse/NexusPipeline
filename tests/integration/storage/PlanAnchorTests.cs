using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class PlanAnchorTests
{
    [Fact(DisplayName = "A Coherently Rebound History And Sql Cannot Replace The Original Opaque Plan Between Physical Stages")]
    public async Task RejectsReboundHistory()
    {
        using var fixture = new PayloadAcceptanceFixture(savedEnabled: false);
        _ = fixture.Prepare(); var accepted = fixture.Accept();
        var instance = fixture.Package.Catalog.Instance;
        var contracts = fixture.Package.Catalog.Contracts;
        var codec = new PayloadPlanCodec(instance, contracts, fixture.Package.Blobs, fixture.Roots);
        var original = codec.Read(accepted.Plan);
        var source = new PayloadSourceCodec(instance, contracts).ReadMetadata(original.ExtensionSource!, null);
        var database = fixture.Package.Catalog.Database;
        var registry = new OperationRecoveryStore(database);
        var outbox = new FileEffectOutbox(database);
        var directory = Path.Combine(instance.RuntimeRoot, "journals", accepted.JournalId.ToString("D"));
        string[] ReadHistoryFiles() => Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal)
            .Select(path => Path.GetFileName(path) + ":" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
        byte[] ReadCursor() => BoundedJson.Serialize(new { Journal = registry.ReadJournal(accepted.JournalId),
            Gate = new JournalEffectGate(database).Read(accepted.JournalId), Effects = outbox.Read(accepted.JournalId) }, null);
        string[]? injectedHistory = null;
        byte[]? injectedCursor = null;
        var observer = new Observer((point, journalId, _, phase) =>
        {
            if (injectedHistory is not null || point != PayloadPersistencePoint.SqlProjectionCommitted ||
                phase != JournalPhase.Applying) return;
            Assert.Equal(accepted.JournalId, journalId);
            if (!outbox.Read(journalId).Any(item => item.StepId == "install-candidate" && item.State == FileEffectState.Started)) return;
            var replacement = fixture.Package.Blobs.PersistContent(new byte[] { 11, 73, 29 }, default);
            var entry = original.Candidate.Snapshot.Entries.Single(item => item.RelativePath == "entry.dll");
            var alternative = original with
            {
                Candidate = original.Candidate with
                {
                    Snapshot = original.Candidate.Snapshot with
                    {
                        Entries = original.Candidate.Snapshot.Entries.Select(item => item.RelativePath == entry.RelativePath
                            ? item with { SizeBytes = replacement.SizeBytes, Sha256 = replacement.Sha256 } : item).ToArray()
                    },
                    Contents = original.Candidate.Contents.Where(item => item.Sha256 != entry.Sha256).Append(replacement).ToArray()
                }
            };
            using var frozen = codec.Freeze(alternative);
            Assert.NotEqual(accepted.Plan, frozen.Reference);
            Assert.Equal(original.ExtensionSource, frozen.Plan.ExtensionSource);
            var journals = new OperationStateStore(instance, contracts);
            var history = journals.ReadAllRevisions(journalId);
            var physical = new ExtensionPhysicalCodec(instance, contracts);
            var first = Assert.Single(physical.ReadHistory(history, original, accepted.Plan.Sha256));
            var reboundArtifact = physical.Persist(first.Record with { PlanDigest = frozen.Reference.Sha256 }, frozen.Plan);
            byte[]? newest = null;
            foreach (var document in history)
            {
                var json = JsonNode.Parse(document.Export())!.AsObject();
                json["planPath"] = frozen.Reference.RelativePath;
                json["planDigest"] = frozen.Reference.Sha256;
                var participant = json["participants"]!.AsArray()
                    .SingleOrDefault(item => item?["identity"]?["format"]?.GetValue<string>() == ExtensionPhysicalCodec.Format);
                if (participant is not null)
                    participant["identity"]!["artifact"] = new JsonObject
                    {
                        ["relativePath"] = reboundArtifact.RelativePath,
                        ["sizeBytes"] = reboundArtifact.SizeBytes,
                        ["sha256"] = reboundArtifact.Sha256
                    };
                newest = BoundedJson.Serialize(json, null);
                File.WriteAllBytes(Path.Combine(instance.RuntimeRoot, "journals", journalId.ToString("D"),
                    document.Revision.ToString("D10", global::System.Globalization.CultureInfo.InvariantCulture) + ".json"), newest);
            }
            var receipt = Convert.ToHexStringLower(SHA256.HashData(newest!));
            fixture.Package.Catalog.Database.Write((connection, transaction) =>
            {
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "UPDATE main.operation_journals SET plan_path=$path,plan_digest=$digest WHERE journal_id=$journal;";
                command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
                command.Parameters.AddWithValue("$path", frozen.Reference.RelativePath);
                command.Parameters.AddWithValue("$digest", frozen.Reference.Sha256);
                Assert.Equal(1, command.ExecuteNonQuery());
                command.CommandText = "UPDATE main.file_effects SET intent_digest=$digest,receipt_digest=$receipt WHERE journal_id=$journal;";
                command.Parameters.AddWithValue("$receipt", receipt); Assert.Equal(1, command.ExecuteNonQuery());
                return true;
            }, false);
            var rebound = new OperationRecoveryStore(fixture.Package.Catalog.Database).ReadJournal(journalId);
            var coherent = journals.ReadAllRevisions(journalId);
            Assert.Equal(frozen.Reference.Sha256, Assert.Single(
                physical.ReadHistory(coherent, frozen.Plan, frozen.Reference.Sha256)).Record.PlanDigest);
            Assert.All(coherent, document => Assert.Equal(frozen.Reference.Sha256, document.PlanDigest));
            fixture.Package.Catalog.Database.Write((connection, transaction) =>
            {
                PayloadEffectCursor.RequireInside(connection, transaction, rebound, source,
                    ExtensionApplyRequest.FromSource(source).Identity(fixture.Package.OperationId, "local"));
                JournalEffectGate.Require(connection, transaction, journalId, EffectGateState.Entered, true);
                return true;
            }, false);
            var effect = Assert.Single(new FileEffectOutbox(fixture.Package.Catalog.Database).Read(journalId));
            Assert.Equal(FileEffectState.Started, effect.State);
            Assert.Equal(frozen.Reference.Sha256, effect.IntentDigest);
            Assert.Equal(receipt, effect.ReceiptDigest);
            injectedHistory = ReadHistoryFiles();
            injectedCursor = ReadCursor();
        });
        var inventory = new ExtensionActivator(contracts, fixture.Package.Catalog.Lease, fixture.Package.Catalog.Resources, null);
        using var scope = await inventory.ReserveForApplyAsync(fixture.Package.OperationId, "fixture-plugin", default);
        var failure = Assert.Throws<IOException>(() => new ExtensionPhysicalJournal(instance,
            fixture.Package.Catalog.Database, contracts, fixture.Roots, observer, null).Apply(fixture.Prepared!, scope, default));
        Assert.NotNull(injectedHistory);
        Assert.NotNull(injectedCursor);
        Assert.Equal("extension_payload_plan_reference_changed", failure.Message);
        Assert.False(Directory.Exists(fixture.Target));
        Assert.False(Directory.Exists(ExtensionWorkspacePath.For(original)));
        Assert.Equal(injectedHistory, ReadHistoryFiles());
        Assert.Equal(injectedCursor, ReadCursor());
    }

    private sealed class Observer(Action<PayloadPersistencePoint, Guid, long, JournalPhase> action) : IPayloadPersistenceObserver
    {
        public void Reached(PayloadPersistencePoint point, Guid journalId, long revision, JournalPhase phase) =>
            action(point, journalId, revision, phase);
    }
}
