using System.Security.Cryptography;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Text.Json;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Configuration;

internal static class ConfigurationOutputEvidence
{
    internal static void Require(PreparedConfigurationExchange source, ArchivedFileTree output)
    {
        var plan = source.Plan;
        var policy = plan.EditPolicy ?? throw new IOException("configuration_editor_write_policy_required");
        var objects = output.OriginalObjects;
        RuntimeTreeTransfer.ValidateArchive(output); var canonical = FileTreePolicy.Freeze(output.Snapshot);
        var originalIdentities = plan.Before.OriginalObjects.Select(item => item.Identity).ToHashSet();
        if (!canonical.Entries.SequenceEqual(output.Snapshot.Entries) || objects.Count != canonical.Entries.Count ||
            !objects.Select(item => item.RelativePath).SequenceEqual(canonical.Entries.Select(item => item.RelativePath)) ||
            objects.Select(item => item.Identity).Distinct().Count() != objects.Count || objects.Any(item => item.Identity == source.WorkIdentity ||
                item.Identity.VolumeSerial != plan.ParentIdentity.VolumeSerial || originalIdentities.Contains(item.Identity)))
            throw new IOException("configuration_edit_output_objects_invalid");
        EditWriteRules.RequireOutput(policy, plan.Candidate.Snapshot, output.Snapshot);
        var outputObjects = objects.ToHashSet();
        foreach (var original in source.CandidateObjects.Where(item => !EditWriteRules.Allows(policy, item.RelativePath)))
            if (!outputObjects.Contains(original)) throw new IOException("configuration_edit_output_identity_scope_exceeded");
    }
}

internal sealed class EditOutputCodec(RuntimeInstance instance, ContractReader contracts, RuntimePayloadStore blobs)
{
    internal (BlobReference Reference, byte[] Bytes) Encode(PreparedConfigurationExchange source, string sourceDigest, ArchivedFileTree output, BlobReference writerStop,
        NexusStateDatabase database, AttemptWriterState? verifiedParent)
    {
        var wire = new ConfigurationEditOutput
        {
            Format = "nexus.configuration.edit-output", Version = 1, InstanceId = instance.InstanceId.ToString("D"),
            OperationId = source.Plan.OperationId.ToString("D"), JournalId = source.Plan.JournalId.ToString("D"), SourcePlanDigest = sourceDigest,
            WorkIdentity = FileTreeProtocol.ToWire(source.WorkIdentity), Output = FileTreeProtocol.ToWire(output.Snapshot),
            Objects = output.OriginalObjects.Select(item => new FileTreePhysicalObject { RelativePath = item.RelativePath, Identity = FileTreeProtocol.ToWire(item.Identity) }).ToArray(),
            WriterStop = new() { Path = writerStop.RelativePath, SizeBytes = writerStop.SizeBytes, Sha256 = writerStop.Sha256 }
        };
        var bytes = BoundedJson.Serialize(wire, null);
        _ = Decode(bytes, source, sourceDigest, database, verifiedParent);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (new($"blobs/plans/{digest}.json", bytes.LongLength, digest), bytes);
    }

    internal PreparedConfigurationExchange Read(BlobReference reference, PreparedConfigurationExchange source, string sourceDigest,
        NexusStateDatabase database, bool verifyContents)
    {
        var bytes = ReadBytes(database, source.Plan.JournalId, reference);
        var result = Decode(bytes, source, sourceDigest, database, null);
        if (verifyContents) foreach (var content in result.Plan.Candidate.Contents) blobs.Verify(content);
        return result;
    }

    internal static byte[] ReadBytes(NexusStateDatabase database, Guid journalId, BlobReference reference)
    {
        if (!StoredPlanFormat.IsReference(reference)) throw new IOException("configuration_edit_output_reference_invalid");
        var bytes = HistoryReadScope.ReadDatabase(database, (connection, transaction) =>
        {
            using var query = DatabaseConnections.Command(connection, transaction,
                "SELECT output_json FROM main.configuration_edit_outputs WHERE journal_id=$journal AND digest=$digest;");
            query.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            query.Parameters.AddWithValue("$digest", reference.Sha256);
            return query.ExecuteScalar() as byte[] ?? throw new IOException("configuration_edit_output_missing");
        }, global::NexusPipeline.Platform.Storage.Sqlite.DatabaseDomain.Runtime);
        if (reference.SizeBytes != bytes.LongLength || reference.Sha256 != Convert.ToHexStringLower(SHA256.HashData(bytes)))
            throw new IOException("configuration_edit_output_reference_invalid");
        return bytes;
    }

    internal JsonElement Reference(BlobReference reference)
    {
        if (!StoredPlanFormat.IsReference(reference)) throw new IOException("configuration_edit_output_reference_invalid");
        return JsonSerializer.SerializeToElement(new ConfigurationEditOutputReference {
            Format = "nexus.configuration.edit-output-reference", Version = 1,
            Path = reference.RelativePath, SizeBytes = reference.SizeBytes, Sha256 = reference.Sha256 });
    }

    internal BlobReference ReadReference(JsonElement value)
    {
        var reference = StrictJson.ReadFrozen<ConfigurationEditOutputReference>(value);
        var result = new BlobReference(reference.Path, reference.SizeBytes, reference.Sha256);
        if (reference.Format != "nexus.configuration.edit-output-reference" || reference.Version != 1 || !StoredPlanFormat.IsReference(result))
            throw new IOException("configuration_edit_output_reference_invalid");
        return result;
    }

    private PreparedConfigurationExchange Decode(ReadOnlyMemory<byte> bytes, PreparedConfigurationExchange source, string sourceDigest,
        NexusStateDatabase database, AttemptWriterState? verifiedParent)
    {
        var wire = StrictJson.ReadFrozen<ConfigurationEditOutput>(bytes);
        var plan = source.Plan;
        var run = plan.Kind == JournalKind.ConfigExchange && plan.RunState is not null && !plan.PhysicalClaims.IsDefaultOrEmpty;
        if (wire.Format != "nexus.configuration.edit-output" || wire.Version != 1 ||
            plan.Kind != JournalKind.ConfigEdit && !run || plan.EditPolicy is null || wire.InstanceId != instance.InstanceId.ToString("D") ||
            wire.OperationId != plan.OperationId.ToString("D") || wire.JournalId != plan.JournalId.ToString("D") || wire.SourcePlanDigest != sourceDigest ||
            FileTreeProtocol.FromWire(wire.WorkIdentity) != source.WorkIdentity) throw new IOException("configuration_edit_output_unbound");
        var objects = Array.AsReadOnly(wire.Objects.Select(item => new PhysicalTreeObject(item.RelativePath, FileTreeProtocol.FromWire(item.Identity))).ToArray());
        var output = FileTreeProtocol.FromWire(wire.Output, objects);
        ConfigurationOutputEvidence.Require(source, output);
        var stop = new BlobReference(wire.WriterStop.Path, wire.WriterStop.SizeBytes, wire.WriterStop.Sha256);
        var closure = new JobClosureStore(instance, database, contracts).ReadForConfiguration(plan.JournalId, stop, verifiedParent);
        if (!run && closure.OperationId != plan.OperationId || !closure.JournalIds.Contains(plan.JournalId)) throw new IOException("configuration_edit_output_writer_unbound");
        if (!closure.WasExecuted && (plan.Candidate.Snapshot.Shape != output.Snapshot.Shape || !plan.Candidate.Snapshot.Entries.SequenceEqual(output.Snapshot.Entries) ||
            !source.CandidateObjects.SequenceEqual(objects))) throw new IOException("configuration_edit_unexecuted_writer_changed_scene");
        return source with { Plan = plan with { Candidate = output }, CandidateObjects = objects };
    }
}
