using NexusPipeline.Core.Configuration;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using UpdatePackageRecipe = NexusPipeline.Platform.Maintenance.UpdateRecipe;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class PayloadPlanTests
{
    [Fact(DisplayName = "Host Update Intent Freezes Exact Trees Resources And Original Objects Without Changing The Site")]
    public void FreezesPayloadIntent()
    {
        using var fixture = PayloadTestFixture.Create(JournalKind.UpdateApply, PayloadAction.Upgrade);
        var target = fixture.Roots.HostPayloadRoot;
        var before = fixture.Scanner.Capture(target, default);
        var source = fixture.Plan.MaintenanceSource!;
        var contracts = new ContractReader();
        var blobs = new RuntimePayloadStore(fixture.Instance, contracts);
        var archive = new UpdateSourceCodec(fixture.Instance, contracts).ReadMetadata(source, null).Archive;
        using var prepared = fixture.Codec.Freeze(fixture.Plan);
        var reference = prepared.Reference;
        var bytes = ReadPlan();
        Assert.Equal(bytes.LongLength, reference.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), reference.Sha256);
        Assert.Equal($"blobs/plans/{reference.Sha256}.json", reference.RelativePath);
        using var document = JsonDocument.Parse(bytes);
        var wire = document.RootElement;
        Assert.Equal("nexus.payload.apply-plan", wire.GetProperty("format").GetString());
        Assert.Equal(1, wire.GetProperty("version").GetInt32());
        Assert.Equal(fixture.Instance.InstanceId, wire.GetProperty("instanceId").GetGuid());
        Assert.Equal(fixture.Plan.OperationId, wire.GetProperty("operationId").GetGuid());
        Assert.Equal(fixture.Plan.JournalId, wire.GetProperty("journalId").GetGuid());
        Assert.Equal("updateApply", wire.GetProperty("operationKind").GetString());
        Assert.Equal("upgrade", wire.GetProperty("action").GetString());
        Assert.Equal(target, wire.GetProperty("targetPath").GetString());
        Assert.False(wire.TryGetProperty("extensionId", out _));
        var sourceWire = wire.GetProperty("maintenanceSource");
        Assert.Equal(source.RelativePath, sourceWire.GetProperty("relativePath").GetString());
        Assert.Equal(source.SizeBytes, sourceWire.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(source.Sha256, sourceWire.GetProperty("sha256").GetString());
        prepared.Dispose();

        var restored = new PayloadPlanCodec(fixture.Instance, contracts, blobs, fixture.Roots).Read(reference);
        Assert.Equal(JournalKind.UpdateApply, restored.Kind);
        Assert.Equal(PayloadAction.Upgrade, restored.Action);
        Assert.Equal(source, restored.MaintenanceSource);
        Assert.Equal(target, restored.TargetPath);
        Assert.Equal(PhysicalObjectIdentity.Read(Path.GetDirectoryName(target)!), restored.ParentIdentity);
        var original = ApplicationTree.Capture(fixture.Scanner, target, default);
        Assert.Equal(original.Entries, restored.Before.Snapshot.Entries);
        Assert.Equal(original.Entries.Select(entry => entry.RelativePath), restored.Before.OriginalObjects.Select(item => item.RelativePath));
        foreach (var item in restored.Before.OriginalObjects)
            Assert.Equal(PhysicalObjectIdentity.Read(Path.Combine(target, item.RelativePath)), item.Identity);

        const string resource = "maintenance:host-payload";
        Assert.Contains(resource, wire.GetProperty("resourceKeys").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains(resource, restored.ResourceKeys);
        Assert.NotNull(archive);
        using var package = new ZipArchive(blobs.OpenVerified(archive));
        var expectedFiles = package.Entries.Where(entry => entry.Name.Length != 0 && !UpdatePackageRecipe.Metadata.Contains(entry.FullName))
            .Select(entry =>
            {
                using var input = entry.Open();
                return new FileTreeEntry(entry.FullName, FileObjectKind.File, entry.Length, Convert.ToHexStringLower(SHA256.HashData(input)));
            }).OrderBy(entry => entry.RelativePath, StringComparer.Ordinal);
        Assert.Equal(expectedFiles, restored.Candidate.Snapshot.Entries.Where(entry => entry.Kind == FileObjectKind.File)
            .OrderBy(entry => entry.RelativePath, StringComparer.Ordinal));
        var after = fixture.Scanner.Capture(target, default);
        Assert.Equal(before.Shape, after.Shape);
        Assert.Equal(before.Entries, after.Entries);
        Assert.Equal(bytes, ReadPlan());

        byte[] ReadPlan()
        {
            using var input = blobs.OpenVerified(reference);
            var value = new byte[checked((int)input.Length)];
            input.ReadExactly(value);
            return value;
        }
    }
}
