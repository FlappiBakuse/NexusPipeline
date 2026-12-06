using NexusPipeline.Platform.Maintenance;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class ImportServiceTests
{
    [Fact(DisplayName = "An Attachment Import Updates The Approved Existing Script And Publishes Its Exact Asset")]
    public void UpdatesExistingDefinitionsWithAttachment()
    {
        using var fixture = Create();
        var original = Encode(fixture);
        var firstId = Guid.NewGuid();
        var first = fixture.Service.Preview(firstId, original, fixture.Roots, 0);
        _ = fixture.Service.Apply(firstId, "fixture", original, fixture.Roots, 0, first.PreviewDigest, new Dictionary<Guid, string>(), default);

        var store = new AutomationDefinitionStore(fixture.Database);
        var before = store.Read();
        var script = Assert.Single(before.Scripts);
        var root = Assert.Single(before.Roots);
        var attachment = Attachment(fixture);
        var changed = before with { Scripts = [script with { Name = "Updated script" }], Roots = [root with { Name = "Updated root" }] };
        var input = new AutomationBundleCodec(new()).Encode(changed, DateTimeOffset.UtcNow, selectedAttachments: [attachment.Asset], templateScriptId: default);
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, input, fixture.Roots, before.Revision);
        Assert.True(preview.CanApply);
        Assert.Equal(script.Revision, Assert.Single(preview.Bundle.Definitions.Scripts).Revision);
        Assert.Equal(root.Revision, Assert.Single(preview.Bundle.Definitions.Roots).Revision);
        var files = new Dictionary<Guid, string> { [attachment.Asset.Id] = attachment.Path };
        var result = fixture.Service.Apply(operation, "fixture", input, fixture.Roots, before.Revision, preview.PreviewDigest, files, default);
        Assert.Equal(AutomationImportState.Published, result.State);
        Assert.NotNull(result.JournalId);
        var saved = store.Read();
        Assert.Equal((script.Id, script.Revision + 1, "Updated script"),
            (saved.Scripts[0].Id, saved.Scripts[0].Revision, saved.Scripts[0].Name));
        Assert.Equal((root.Id, root.Revision + 1, "Updated root"), (saved.Roots[0].Id, saved.Roots[0].Revision, saved.Roots[0].Name));
        using var export = fixture.Service.PrepareExport(DateTimeOffset.UtcNow, script.Id);
        Assert.Equal(attachment.Asset.Sha256, Assert.Single(export.Attachments).Sha256);
        using var content = new MemoryStream();
        export.CopyAttachmentTo(attachment.Asset.Id, content, default);
        Assert.Equal(File.ReadAllBytes(attachment.Path), content.ToArray());
        Assert.Equal(result with { IsNew = false }, fixture.Service.Apply(operation, "fixture", input, fixture.Roots, before.Revision, preview.PreviewDigest, files, default));
    }

    [Fact(DisplayName = "A Prepared Export Leases Its Real Attachments And Imports Their Exact Bytes Into Another New Instance")]
    public void LeasesExportAttachments()
    {
        using var source = Create();
        var attachment = Attachment(source);
        Import(source, Encode(source, attachment.Asset), attachment, 0);
        var export = source.Service.PrepareExport(DateTimeOffset.UtcNow, default);
        try
        {
            var item = Assert.Single(export.Attachments);
            var sourcePath = Path.Combine(AutomationAttachmentFiles.DirectoryFor(source.Instance), item.Sha256 + ".bin");
            Assert.Throws<IOException>(() => { using var writable = new FileStream(sourcePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
            var changed = export.ExportBundle();
            changed[0] = 0;
            var input = export.ExportBundle();
            using var target = Create();
            var incoming = Path.Combine(target.Root, "incoming.bin");
            using (var output = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write, FileShare.None)) export.CopyAttachmentTo(item.Id, output, default);
            var operation = Guid.NewGuid();
            var roots = source.Roots.Keys.ToDictionary(value => value, _ => target.Roots.Values.Single());
            var preview = target.Service.Preview(operation, input, roots, 0);
            var result = target.Service.Apply(operation, "fixture", input, roots, 0, preview.PreviewDigest, new Dictionary<Guid, string> { [item.Id] = incoming }, default);
            Assert.Equal(AutomationImportState.Published, result.State);
            var targetPath = Path.Combine(AutomationAttachmentFiles.DirectoryFor(target.Instance), item.Sha256 + ".bin");
            Assert.Equal(File.ReadAllBytes(sourcePath), File.ReadAllBytes(targetPath));
        }
        finally { export.Dispose(); }
        Assert.Throws<ObjectDisposedException>(() => export.ExportBundle());
        var original = Path.Combine(AutomationAttachmentFiles.DirectoryFor(source.Instance), attachment.Asset.Sha256 + ".bin");
        using var released = new FileStream(original, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
    }

    [Fact(DisplayName = "Definition Exports Disambiguate Shared Package Paths And Retain Every Distinct Content Object")]
    public void PreservesDistinctAssets()
    {
        using var fixture = Create();
        var first = Attachment(fixture);
        var firstInput = new AutomationBundleCodec(new()).Encode(fixture.Definitions, DateTimeOffset.UtcNow, fixture.Definitions.Scripts[0].Id, [first.Asset]);
        Import(fixture, firstInput, first, 0);
        var second = Attachment(fixture);
        File.WriteAllBytes(second.Path, [7, 11, 13]);
        second = (second.Asset with { Sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(second.Path))) }, second.Path);
        var secondInput = new AutomationBundleCodec(new()).Encode(fixture.Definitions, DateTimeOffset.UtcNow, fixture.Definitions.Scripts[0].Id, [second.Asset]);
        Import(fixture, secondInput, second, 1);
        using var export = fixture.Service.PrepareExport(DateTimeOffset.UtcNow, default);
        Assert.Equal(2, export.Attachments.Count);
        Assert.Equal(2, export.Attachments.Select(value => value.PackagePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var catalog = new AutomationDefinitionStore(fixture.Database).Read();
        var decoded = new AutomationBundleCodec(new()).Decode(export.ExportBundle(), catalog.Roots.ToDictionary(value => value.Id, value => value.Path), 0);
        Assert.Equal(2, decoded.Attachments.Length);
        foreach (var item in export.Attachments)
        {
            using var output = new MemoryStream();
            export.CopyAttachmentTo(item.Id, output, default);
            Assert.Equal(item.Sha256, Convert.ToHexStringLower(SHA256.HashData(output.ToArray())));
        }
        var missing = export.Attachments[^1];
        var missingPath = Path.Combine(AutomationAttachmentFiles.DirectoryFor(fixture.Instance), missing.Sha256 + ".bin");
        var remainingPath = Path.Combine(AutomationAttachmentFiles.DirectoryFor(fixture.Instance), export.Attachments[0].Sha256 + ".bin");
        export.Dispose();
        File.Move(missingPath, Path.Combine(fixture.Root, "preserved-missing.bin"));
        var error = Assert.Throws<IOException>(() => fixture.Service.PrepareExport(DateTimeOffset.UtcNow, default));
        Assert.Equal(2, Assert.IsType<System.ComponentModel.Win32Exception>(error.InnerException).NativeErrorCode);
        using var released = new FileStream(remainingPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        Assert.Equal(2, new AutomationDefinitionStore(fixture.Database).Read().Scripts.Length);
    }

    [Fact(DisplayName = "A Generic Template Export Includes Only Its Selected Scripts Owned Attachments")]
    public void ScopesTemplateAttachments()
    {
        using var fixture = Create();
        var attachment = Attachment(fixture);
        var input = new AutomationBundleCodec(new()).Encode(fixture.Definitions, DateTimeOffset.UtcNow, fixture.Definitions.Scripts[0].Id, [attachment.Asset]);
        Import(fixture, input, attachment, 0);
        var metadata = new AutomationBundleCodec(new()).Encode(fixture.Definitions, DateTimeOffset.UtcNow, fixture.Definitions.Scripts[0].Id, null);
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, metadata, fixture.Roots, 1);
        fixture.Service.Apply(operation, "fixture", metadata, fixture.Roots, 1, preview.PreviewDigest, new Dictionary<Guid, string>(), default);
        var catalog = new AutomationDefinitionStore(fixture.Database).Read();
        var withoutAttachments = catalog.Scripts.Single(value => value.Id == preview.Bundle.Definitions.Scripts[0].Id);
        using var export = fixture.Service.PrepareExport(DateTimeOffset.UtcNow, withoutAttachments.Id);
        Assert.Empty(export.Attachments);
        using var document = JsonDocument.Parse(export.ExportBundle());
        Assert.Equal("scriptTemplate", document.RootElement.GetProperty("exportKind").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("scripts").GetArrayLength());
    }

    [Fact(DisplayName = "Accepted Metadata Import Replays Its Original Revision Before Inspecting A Missing Source Directory")]
    public void ReplaysMetadataImport()
    {
        using var fixture = Create();
        var input = Encode(fixture);
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, input, fixture.Roots, 0);
        var result = fixture.Service.Apply(operation, "fixture", input, fixture.Roots, 0, preview.PreviewDigest, new Dictionary<Guid, string>(), default);
        Assert.True(result.IsNew);
        Assert.Null(result.JournalId);
        Assert.Equal(1, result.CatalogRevision);
        var store = new AutomationDefinitionStore(fixture.Database);
        var catalog = store.Read();
        var edit = new AutomationChanges(catalog.Revision, [], [catalog.Scripts[0] with { Name = "Edited later" }], [], [], [], [], []);
        store.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", edit), edit, DateTimeOffset.UtcNow);
        Directory.Move(fixture.Roots.Values.Single(), Path.Combine(fixture.Root, "moved-source"));
        var replay = fixture.Service.Apply(operation, "fixture", input, fixture.Roots, 0, preview.PreviewDigest, new Dictionary<Guid, string>(), default);
        Assert.Equal(result with { IsNew = false }, replay);
        Assert.Equal(2, store.Read().Revision);
        Assert.Equal("Edited later", store.Read().Scripts[0].Name);
        Assert.Throws<OperationConflictException>(() => fixture.Service.Apply(operation, "another-subject", input, fixture.Roots, 0, preview.PreviewDigest, new Dictionary<Guid, string>(), default));
    }

    [Fact(DisplayName = "An Accepted Attachment Import Does Not Reopen Or Recopy Its Removed Original Attachment On Replay")]
    public void ReplaysRemovedSources()
    {
        using var fixture = Create();
        var attachment = Attachment(fixture);
        var input = Encode(fixture, attachment.Asset);
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, input, fixture.Roots, 0);
        var selected = new Dictionary<Guid, string> { [attachment.Asset.Id] = attachment.Path };
        var result = fixture.Service.Apply(operation, "fixture", input, fixture.Roots, 0, preview.PreviewDigest, selected, default);
        Assert.Equal(AutomationImportState.Published, result.State);
        Assert.NotNull(result.JournalId);
        var path = Path.Combine(AutomationAttachmentFiles.DirectoryFor(fixture.Instance), attachment.Asset.Sha256 + ".bin");
        var identity = PhysicalObjectIdentity.Read(path);
        File.Delete(attachment.Path);
        var replay = fixture.Service.Apply(operation, "fixture", input, fixture.Roots, 0, preview.PreviewDigest, selected, default);
        Assert.Equal(result with { IsNew = false }, replay);
        Assert.Equal(identity, PhysicalObjectIdentity.Read(path));
        Assert.Single(new OperationRecoveryStore(fixture.Database).ReadSnapshot().Journals);
    }

    [Fact(DisplayName = "Template Requests Remap Source Attachment Ids And Create Independent Scripts While Sharing Verified Content")]
    public void RemapsAttachmentOwners()
    {
        using var fixture = Create();
        var attachment = Attachment(fixture);
        var input = new AutomationBundleCodec(new()).Encode(fixture.Definitions, DateTimeOffset.UtcNow,
            fixture.Definitions.Scripts[0].Id, [attachment.Asset]);
        var selected = new Dictionary<Guid, string> { [attachment.Asset.Id] = attachment.Path };
        var firstOperation = Guid.NewGuid();
        var first = fixture.Service.Preview(firstOperation, input, fixture.Roots, 0);
        var firstResult = fixture.Service.Apply(firstOperation, "fixture", input, fixture.Roots, 0, first.PreviewDigest, selected, default);
        var secondOperation = Guid.NewGuid();
        var second = fixture.Service.Preview(secondOperation, input, fixture.Roots, 1);
        var secondResult = fixture.Service.Apply(secondOperation, "fixture", input, fixture.Roots, 1, second.PreviewDigest, selected, default);
        var catalog = new AutomationDefinitionStore(fixture.Database).Read();
        Assert.Equal(2, catalog.Scripts.Select(value => value.Id).Distinct().Count());
        Assert.Equal(2, catalog.Roots.Select(value => value.Id).Distinct().Count());
        Assert.Empty(catalog.Users);
        Assert.NotEqual(firstResult.JournalId, secondResult.JournalId);
        Assert.Single(Directory.GetFiles(AutomationAttachmentFiles.DirectoryFor(fixture.Instance), "*.bin"));
        Assert.Equal(firstResult with { IsNew = false }, fixture.Service.Apply(firstOperation, "fixture", input, fixture.Roots, 0, first.PreviewDigest, selected, default));
    }

    [Fact(DisplayName = "A Changed Physical Root Cannot Apply An Earlier Preview Or Consume Its Operation Identity")]
    public void RejectsChangedRoots()
    {
        using var fixture = Create();
        var input = Encode(fixture);
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, input, fixture.Roots, 0);
        var path = fixture.Roots.Values.Single();
        Directory.Move(path, path + "-original");
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "run.exe"), [1, 2, 3]);
        Assert.Throws<AutomationDefinitionException>(() => fixture.Service.Apply(operation, "fixture", input, fixture.Roots, 0, preview.PreviewDigest, new Dictionary<Guid, string>(), default));
        Assert.Empty(new AutomationDefinitionStore(fixture.Database).Read().Scripts);
        Assert.Empty(new OperationRecoveryStore(fixture.Database).ReadSnapshot().Journals);
        var current = fixture.Service.Preview(operation, input, fixture.Roots, 0);
        Assert.Equal(AutomationImportState.Published, fixture.Service.Apply(operation, "fixture", input, fixture.Roots, 0, current.PreviewDigest, new Dictionary<Guid, string>(), default).State);
    }

    [Theory(DisplayName = "Unknown Import Bytes Cannot Reach Acceptance Or Change Definitions")]
    [InlineData("version")]
    [InlineData("duplicate-id")]
    public void RejectsUnknownBytes(string fault)
    {
        using var fixture = Create();
        var document = JsonNode.Parse(Encode(fixture))!;
        if (fault == "version") document["version"] = 77;
        else document["scripts"]!.AsArray().Add(document["scripts"]![0]!.DeepClone());
        var input = JsonSerializer.SerializeToUtf8Bytes(document);
        var error = Record.Exception(() => fixture.Service.Apply(Guid.NewGuid(), "fixture", input, fixture.Roots, 0, new string('a', 64), new Dictionary<Guid, string>(), default));
        Assert.True(error is JsonException or AutomationDefinitionException, error?.ToString() ?? "Expected rejection");
        Assert.Empty(new AutomationDefinitionStore(fixture.Database).Read().Scripts);
        Assert.Empty(new OperationRecoveryStore(fixture.Database).ReadSnapshot().Journals);
    }

    [Fact(DisplayName = "An Attachment Digest Mismatch Leaves The Whole Import Unaccepted And Allows A Corrected Request")]
    public void RejectsMismatchedAttachments()
    {
        using var fixture = Create();
        var attachment = Attachment(fixture);
        var wrong = attachment.Asset with { Sha256 = new string('a', 64) };
        var input = Encode(fixture, wrong);
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, input, fixture.Roots, 0);
        var selected = new Dictionary<Guid, string> { [attachment.Asset.Id] = attachment.Path };
        Assert.Throws<IOException>(() => fixture.Service.Apply(operation, "fixture", input, fixture.Roots, 0, preview.PreviewDigest, selected, default));
        Assert.Empty(new AutomationDefinitionStore(fixture.Database).Read().Scripts);
        Assert.Empty(new OperationRecoveryStore(fixture.Database).ReadSnapshot().Journals);
        var corrected = Encode(fixture, attachment.Asset);
        var correctedPreview = fixture.Service.Preview(operation, corrected, fixture.Roots, 0);
        Assert.Equal(AutomationImportState.Published, fixture.Service.Apply(operation, "fixture", corrected, fixture.Roots, 0, correctedPreview.PreviewDigest, selected, default).State);
    }

    [Theory(DisplayName = "Import Admission Cannot Bypass An Active Definition Lease Or An Unknown Recovery Index")]
    [InlineData(false)]
    [InlineData(true)]
    public void RequiresImportAdmission(bool unknown)
    {
        using var fixture = Create();
        var input = Encode(fixture);
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, input, fixture.Roots, 0);
        using var blocker = unknown ? null : fixture.Resources.TryAcquire(Guid.NewGuid(), [new("automation:definitions", ResourceClaimMode.Mutation)]).Lease;
        if (unknown) fixture.Index.BlockUnknown("fixture-unverified");
        var error = Assert.Throws<AutomationDefinitionException>(() => fixture.Service.Apply(operation, "fixture", input, fixture.Roots, 0, preview.PreviewDigest, new Dictionary<Guid, string>(), default));
        Assert.Equal(unknown ? "automation_host_unavailable" : "automation_resource_conflict", error.Message);
        Assert.Empty(new AutomationDefinitionStore(fixture.Database).Read().Scripts);
    }

    [Fact(DisplayName = "A Committed Definition Export Imports Through The Same Service Into Another New Instance")]
    public void RoundTripsExports()
    {
        using var source = Create();
        var input = Encode(source);
        var operation = Guid.NewGuid();
        var preview = source.Service.Preview(operation, input, source.Roots, 0);
        source.Service.Apply(operation, "fixture", input, source.Roots, 0, preview.PreviewDigest, new Dictionary<Guid, string>(), default);
        using var export = source.Service.PrepareExport(DateTimeOffset.UtcNow, default);
        var exported = export.ExportBundle();
        using var target = Create();
        var roots = source.Roots.Keys.ToDictionary(value => value, _ => target.Roots.Values.Single());
        var targetOperation = Guid.NewGuid();
        var targetPreview = target.Service.Preview(targetOperation, exported, roots, 0);
        target.Service.Apply(targetOperation, "fixture", exported, roots, 0, targetPreview.PreviewDigest, new Dictionary<Guid, string>(), default);
        var actual = new AutomationDefinitionStore(target.Database).Read();
        Assert.Equal(target.Roots.Values.Single(), actual.Roots[0].Path);
        Assert.Equal(source.Definitions.Queues[0].ScriptIds.ToArray(), actual.Queues[0].ScriptIds.ToArray());
        Assert.Equal(source.Definitions.Scripts[0].Id, actual.Scripts[0].Id);
    }

    private static byte[] Encode(Fixture fixture, AutomationImportAttachment? attachment = null) =>
        new AutomationBundleCodec(new()).Encode(fixture.Definitions, DateTimeOffset.UtcNow, selectedAttachments: attachment is null ? [] : [attachment], templateScriptId: default);
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequiresLocalAdbRootAndSameExecutableAtApply(bool withAttachment)
    {
        using var fixture = Create();
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Root, "adb-tools")).FullName;
        var adb = Path.Combine(directory, "adb.exe");
        File.WriteAllBytes(adb, [1, 2, 3]);
        var (group, emulator) = EmulatorRegistrationFixture.Adb(adb, "127.0.0.1:5555");
        (AutomationImportAttachment Asset, string Path)? asset = withAttachment ? Attachment(fixture) : null;
        var selectedAssets = asset is { } selected ? new Dictionary<Guid, string> { [selected.Asset.Id] = selected.Path } : new();
        var bundle = Template(fixture, group, emulator, asset?.Asset);
        var rootId = AutomationTemplateIdentity.EmulatorToolRootId(emulator.Id);
        var other = Directory.CreateDirectory(Path.Combine(fixture.Root, "other-tools")).FullName;
        var unbound = new Dictionary<Guid, string>(fixture.Roots) { [rootId] = other };
        var operation = Guid.NewGuid();
        var blocked = fixture.Service.Preview(operation, bundle, unbound, 0);
        Assert.False(blocked.CanApply);
        Assert.Contains(blocked.Problems, problem => problem.Code == "automation_import_emulator_tool_unavailable");
        Assert.Equal("automation_import_source_unavailable", Assert.Throws<AutomationDefinitionException>(() =>
            fixture.Service.Apply(operation, "fixture", bundle, unbound, 0, blocked.PreviewDigest, selectedAssets, default)).Message);

        var roots = new Dictionary<Guid, string>(fixture.Roots) { [rootId] = directory };
        var preview = fixture.Service.Preview(operation, bundle, roots, 0);
        Assert.True(preview.CanApply);
        Assert.Contains(preview.Paths, path => path.Role == "emulatorAdbExecutable" && path.ResolvedPath == adb && path.IsAvailable);
        File.WriteAllBytes(adb, [3, 2, 1]);
        Assert.Equal("automation_import_preview_changed", Assert.Throws<AutomationDefinitionException>(() =>
            fixture.Service.Apply(operation, "fixture", bundle, roots, 0, preview.PreviewDigest, selectedAssets, default)).Message);
        preview = fixture.Service.Preview(operation, bundle, roots, 0);
        File.Move(adb, Path.Combine(directory, "previous.exe"));
        File.WriteAllBytes(adb, [3, 2, 1]);
        Assert.Equal("automation_import_preview_changed", Assert.Throws<AutomationDefinitionException>(() =>
            fixture.Service.Apply(operation, "fixture", bundle, roots, 0, preview.PreviewDigest, selectedAssets, default)).Message);

        preview = fixture.Service.Preview(operation, bundle, roots, 0);
        var applied = fixture.Service.Apply(operation, "fixture", bundle, roots, 0, preview.PreviewDigest, selectedAssets, default);
        Assert.Equal(AutomationImportState.Published, applied.State);
        Assert.Equal(adb, Assert.Single(new AutomationDefinitionStore(fixture.Database).Read().EmulatorInstances).Identification.AdbPath);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TemplateReusesLocalEmulatorMetadata(bool differentIdentifiers, bool withAttachment)
    {
        using var fixture = Create();
        var (group, emulator) = EmulatorRegistrationFixture.Adb(null, "127.0.0.1:5555");
        var localGroup = group with { DisplayName = "Local group", Remark = "Keep group note", Order = 4 };
        var localInstance = emulator with { DisplayName = "Local instance", Remark = "Keep instance note", Order = 6 };
        var store = new AutomationDefinitionStore(fixture.Database);
        var edits = new AutomationChanges(0, [], [], [], [], [], [], []) { EmulatorGroups = [localGroup], EmulatorInstances = [localInstance] };
        store.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", edits), edits, DateTimeOffset.UtcNow);
        var saved = store.Read();
        var importedGroup = differentIdentifiers ? group with { Id = Guid.NewGuid() } : group;
        var importedInstance = differentIdentifiers ? emulator with { Id = Guid.NewGuid(), GroupId = importedGroup.Id } : emulator;
        (AutomationImportAttachment Asset, string Path)? asset = withAttachment ? Attachment(fixture) : null;
        var selectedAssets = asset is { } selected ? new Dictionary<Guid, string> { [selected.Asset.Id] = selected.Path } : new();
        var bundle = Template(fixture, importedGroup, importedInstance, asset?.Asset);
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, bundle, fixture.Roots, saved.Revision);
        Assert.Empty(preview.Bundle.Definitions.EmulatorGroups);
        Assert.Empty(preview.Bundle.Definitions.EmulatorInstances);
        var applied = fixture.Service.Apply(operation, "fixture", bundle, fixture.Roots, saved.Revision, preview.PreviewDigest,
            selectedAssets, default);
        Assert.Equal(AutomationImportState.Published, applied.State);
        var after = store.Read();
        Assert.Equal(Assert.Single(saved.EmulatorGroups), Assert.Single(after.EmulatorGroups));
        Assert.Equal(Assert.Single(saved.EmulatorInstances), Assert.Single(after.EmulatorInstances));
        Assert.Equal(emulator.Id, Assert.Single(after.Scripts).Target!.Android!.EmulatorInstanceId);
    }

    private static byte[] Template(Fixture fixture, EmulatorGroup group, ManagedEmulatorInstance emulator, AutomationImportAttachment? attachment)
    {
        var script = fixture.Definitions.Scripts.Single() with
        {
            Target = new(AutomationTargetKind.Android, true, 0, false, null, new(emulator.Id, 5))
        };
        var catalog = fixture.Definitions with
        {
            Scripts = [script], EmulatorGroups = [group with { Revision = 1 }], EmulatorInstances = [emulator with { Revision = 1 }]
        };
        return new AutomationBundleCodec(new()).Encode(catalog, DateTimeOffset.UtcNow, script.Id, attachment is null ? null : [attachment]);
    }

    private static AutomationImportResult Import(Fixture fixture, byte[] input, (AutomationImportAttachment Asset, string Path) attachment, long revision)
    {
        var operation = Guid.NewGuid();
        var preview = fixture.Service.Preview(operation, input, fixture.Roots, revision);
        return fixture.Service.Apply(operation, "fixture", input, fixture.Roots, revision, preview.PreviewDigest,
            new Dictionary<Guid, string> { [attachment.Asset.Id] = attachment.Path }, default);
    }
    private static (AutomationImportAttachment Asset, string Path) Attachment(Fixture fixture)
    {
        var path = Path.Combine(fixture.Root, "source.asset");
        File.WriteAllBytes(path, [2, 3, 5]);
        return (new(Guid.NewGuid(), "attachments/data.bin", 3, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))), path);
    }
    private static Fixture Create()
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "import-service-" + Guid.NewGuid().ToString("N"));
        var instance = new InstanceRoot(new()).OpenOrCreate(Path.Combine(root, "runtime"));
        var database = NexusStateDatabase.CreateFresh(instance, null);
        var definitions = AutomationEdits.Apply(AutomationCatalog.Empty, AutomationDefinitionSeed.Create(root));
        var roots = definitions.Roots.ToDictionary(value => value.Id, value => value.Path);
        var lease = InstanceLease.Acquire(instance, new());
        var index = new StartupJournalRecovery(instance, new(), database, new(Path.Combine(root, "host"), Path.Combine(instance.RuntimeRoot, "extensions")), null).Recover(lease);
        var resources = new ResourceLeaseManager(new(index, TimeProvider.System));
        return new(root, instance, database, definitions, roots, lease, index, resources, new(instance, new(), database, lease, resources, index, null));
    }
    private sealed record Fixture(string Root, RuntimeInstance Instance, NexusStateDatabase Database, AutomationCatalog Definitions,
        Dictionary<Guid, string> Roots, InstanceLease Lease, RecoveryIndex Index, ResourceLeaseManager Resources, AutomationImportService Service) : IDisposable
    {
        public void Dispose() => Lease.Dispose();
    }
}
