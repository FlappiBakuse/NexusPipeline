using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ImmutableEvidenceTests
{
    [Fact(DisplayName = "Protected Evidence Keeps Invocation And Instance Bindings And Rechecks Bytes After The Last Reader")]
    public async Task PreservesEvidenceBindings()
    {
        using var fixture = new StepWriterFixture("tail");
        var source = fixture.Base.Source;
        var state = fixture.Scope.VerifyReadOnly();
        var binding = StepResultCodec.Binding(state.Latest.Root, Assert.Single(state.Steps));
        using var collector = new StepEvidenceCollector(source.Instance, source.Database, new(), source.Lease, binding, fixture.Writer, null, null, null, null, null, null);
        fixture.Scope.EnterApplying(); collector.Start();
        Assert.Equal(37, await fixture.Writer.AwaitRootAsync(TimeSpan.FromSeconds(10), default));
        var stopped = await fixture.Writer.StopAsync(TimeSpan.FromSeconds(10));
        var proof = await collector.CollectAsync(stopped, TimeSpan.FromSeconds(10));
        var artifact = proof.Use(binding, value => value.Artifact);
        var blobs = new RuntimePayloadStore(source.Instance, new());
        var before = source.Snapshot();
        using (blobs.OpenVerified(artifact))
        {
            var document = StepEvidenceCodec.Read(blobs, binding, artifact);
            Assert.Equal(document, StepEvidenceCodec.Read(blobs, binding, artifact));
            var foreign = binding with { WriterId = Guid.NewGuid() };
            Assert.Throws<JsonException>(() => StepEvidenceCodec.Read(blobs, foreign, artifact));
            var raw = RawOutputCodec.Read(blobs, binding, document.RawOutput!);
            Assert.Equal(raw.ObservedBytes, RawOutputCodec.Read(blobs, binding, document.RawOutput!).ObservedBytes);
            Assert.Equal(raw.Parts.ToArray(), RawOutputCodec.Read(blobs, binding, document.RawOutput!).Parts.ToArray());
            Assert.Throws<JsonException>(() => RawOutputCodec.Read(blobs, foreign, document.RawOutput!));
        }
        var after = source.Snapshot();
        Assert.Equal(before.Rows, after.Rows); Assert.Equal(before.Files, after.Files);

        var closures = new JobClosureStore(source.Instance, source.Database, new());
        var closure = closures.ReadForExecutionEvidence(state.Journal.JournalId, binding.WriterId, binding.JobName, binding.SessionId, null);
        Assert.NotNull(closure);
        Assert.Equal(stopped.Closure.Family.ToArray(), closure.Family.ToArray());
        var reference = closures.RequireStoredReference(state.Journal.JournalId, closure);
        Assert.False(File.Exists(Path.Combine(source.Instance.RuntimeRoot, reference.RelativePath)));
        using var connection = DatabaseConnections.Open(source.Database.DatabasePath, false, true);
        using var corrupt = DatabaseConnections.Command(connection, null,
            "UPDATE main.journal_writer_job_closures SET closure_json=zeroblob(plan_size) WHERE journal_id=$journal AND writer_id=$writer AND job_name=$job;");
        corrupt.Parameters.AddWithValue("$journal", state.Journal.JournalId.ToString("D"));
        corrupt.Parameters.AddWithValue("$writer", binding.WriterId.ToString("D"));
        corrupt.Parameters.AddWithValue("$job", binding.JobName);
        Assert.Equal(1, corrupt.ExecuteNonQuery());
        try
        {
            Assert.Throws<IOException>(() => closures.ReadForExecutionEvidence(state.Journal.JournalId, binding.WriterId, binding.JobName, binding.SessionId, null));
        }
        finally
        {
            corrupt.CommandText = "UPDATE main.journal_writer_job_closures SET closure_json=$bytes WHERE journal_id=$journal AND writer_id=$writer AND job_name=$job;";
            corrupt.Parameters.AddWithValue("$bytes", new JobClosureCodec(source.Instance).Encode(closure).Bytes);
            corrupt.ExecuteNonQuery();
        }
    }
}
