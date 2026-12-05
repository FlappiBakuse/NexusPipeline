using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class PcHistoryTests
{
    [Fact(DisplayName = "Actual Retained Target History Protects Raw Output Without Reopening It And Damaged Target Metadata Blocks Cleanup")]
    public async Task ProtectsTargetHistory()
    {
        var fixture = new PcStageFixture(forceClose: false, hooks: false);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            var source = fixture.Source; var state = fixture.State;
            var blobs = new RuntimePayloadStore(source.Instance, new());
            var parent = state.Journal;
            var plan = AttemptPreparedBinding.Reference(source.Instance, parent);
            var closure = new PlanReferenceClosure(source.Instance, new(), blobs, source.Database);
            var references = closure.Read(parent, plan, null);
            var result = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
            var main = StepEvidenceCodec.Read(blobs, result.Binding, result.Latest.Artifact);
            var part = RawOutputCodec.Read(blobs, result.Binding, main.RawOutput!).Parts.First().Content;
            Assert.Equal(references, closure.Read(parent, plan, null));
            Assert.Equal(part.SizeBytes, RunLogFile.Read(source.Instance, part, default).LongLength);
            var stage = Assert.Single(PcStageCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
            var target = Assert.Single(TargetJobCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
            Assert.Equal("retained", target.Stage);
            var targetArtifacts = TargetJobCodec.ReadHistory(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256)
                .Select(item => item.Evidence).OfType<BlobReference>().Append(stage.Artifact).Distinct();
            foreach (var artifact in targetArtifacts)
            {
                using var stream = blobs.OpenVerified(artifact);
                var original = new byte[checked((int)stream.Length)];
                stream.ReadExactly(original);
                var damaged = original.ToArray(); damaged[0] ^= 1;
                try
                {
                    Replace(artifact, damaged);
                    Assert.Throws<IOException>(() => closure.Read(parent, plan, null));
                    var current = new OperationRecoveryStore(source.Database).ReadSnapshot().Journals.Single(item => item.JournalId == parent.JournalId);
                    Assert.True(System.Text.Json.JsonElement.DeepEquals(System.Text.Json.JsonSerializer.SerializeToElement(parent),
                        System.Text.Json.JsonSerializer.SerializeToElement(current)));
                }
                finally { Replace(artifact, original); }
                Assert.Equal(references, closure.Read(parent, plan, null));
            }

            void Replace(BlobReference artifact, byte[] bytes)
            {
                using var connection = DatabaseConnections.Open(source.Database.DatabasePath, false, true);
                using var command = DatabaseConnections.Command(connection, null,
                    "UPDATE runtime_payloads SET bytes=$0 WHERE reference=$1;", bytes, artifact.RelativePath);
                Assert.Equal(1, command.ExecuteNonQuery());
            }
        });
    }
}
