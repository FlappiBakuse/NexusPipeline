using NexusPipeline.Platform.Maintenance;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Records;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RecordRetirementTests
{
    [Fact(DisplayName = "Real Stopped Run Content Retires Through The Existing Cleanup Outbox And Reopens With Explicit Retired Metadata")]
    public async Task RetiresStoppedContent()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var source = fixture.Source; var original = new OperationStateStore(source.Instance, new()).Read(fixture.Receipt.JournalId).Export();
        var registered = new OperationRecoveryStore(source.Database).ReadJournal(fixture.Receipt.JournalId);
        _ = new PlanReferenceClosure(source.Instance, new(), new(source.Instance, new()), source.Database)
            .Read(registered, AttemptPreparedBinding.Reference(source.Instance, registered), null);
        var before = fixture.Items.ToArray();
        var page = await RetireOverHttpAsync(fixture, before);
        var plan = fixture.Plan(page);
        Assert.All(plan.Items, item => Assert.True(File.Exists(fixture.PathOf(item.Blob))));
        Assert.Equal(FileCleanupResult.Cleaned, fixture.Cleanup(page));
        Assert.All(plan.Items, item => Assert.False(File.Exists(fixture.PathOf(item.Blob))));
        var after = fixture.Items.ToArray();
        Assert.Equal(before.Select(item => (item.SnapshotSha256, item.ObservedBytes, item.RecordedBytes, item.IsComplete)),
            after.Select(item => (item.SnapshotSha256, item.ObservedBytes, item.RecordedBytes, item.IsComplete)));
        Assert.All(after, item => Assert.Equal(RecordContentAvailability.Retired, item.ContentAvailability));
        Assert.Throws<RetiredContentException>(() => fixture.Logs.OpenOriginal(after[0].Key, after[0].SnapshotSha256));
        fixture.RequireOriginalMetadata(original);
        source.Lease.Dispose();
        using var reopened = InstanceLease.Acquire(source.Instance, new());
        var database = NexusStateDatabase.OpenExisting(source.Instance, Path.Combine(source.Root, "retirement-reopen"),
            new JournalStartupAdmission(source.Instance, new(), null, null, null), null);
        var saved = new LogCatalogReader(source.Instance, database)
            .ReadPage(new(fixture.Receipt.Facts.RunId, fixture.Receipt.Facts.AttemptId, -1, 50));
        Assert.Equal(after, saved.Items.ToArray());
        Assert.Equal(fixture.Receipt, new AttemptReceiptStore(database).Read(fixture.Receipt.Facts.AttemptId));
        Assert.Equal(original, new OperationStateStore(source.Instance, new()).Read(fixture.Receipt.JournalId).Export());
    }

    private static async Task<ContentRetirementPage> RetireOverHttpAsync(RecordRetirementFixture fixture, LogCatalogItem[] before)
    {
        var source = fixture.Source;
        var contracts = new ContractReader();
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var authority = new ControlAuthentication(source.Instance.InstanceId, false, null, () => new(0, HostSettings.Default), null!, TimeProvider.System, null, default);
        app.Use(ControlExceptionBoundary.InvokeAsync); app.Use(authority.InvokeAsync);
        new RecordControl(authority, new(new RunRecordStore(source.Database), new AttemptHistoryReader(source.Database, null), fixture.Catalog,
            fixture.Logs, new ImageCatalogReader(source.Instance, source.Database), fixture.Retirement), contracts).Map(app);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(address) };
        var route = $"/control/v1/records/{fixture.Receipt.Facts.RunId:D}/retire/logs";
        var operation = Guid.NewGuid();
        var command = new JsonObject { ["format"] = "nexus.control.record-retirement", ["version"] = 1,
            ["operationId"] = operation.ToString("D"), ["afterSha256"] = "", ["limit"] = 50 };
        async Task RejectAsync(JsonObject wire)
        {
            using var response = await client.PostAsJsonAsync(route, wire);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("request_invalid", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        var invalid = command.DeepClone().AsObject(); invalid["unknown"] = true;
        await RejectAsync(invalid);
        invalid = command.DeepClone().AsObject(); invalid["format"] = "nexus.control.unknown";
        await RejectAsync(invalid);
        invalid = command.DeepClone().AsObject(); invalid.Remove("limit");
        await RejectAsync(invalid);
        Assert.Equal(before, fixture.Items.ToArray());
        async Task<ContentRetirementPage> PostAsync()
        {
            using var response = await client.PostAsJsonAsync(route, command);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            return Assert.IsType<ContentRetirementPage>(await response.Content.ReadFromJsonAsync<ContentRetirementPage>());
        }
        var page = await PostAsync();
        Assert.Equal(operation, page.OperationId);
        Assert.Equal(page, await PostAsync());
        return page;
    }

    [Fact(DisplayName = "A Final Sql Failure Rolls Back Proof Operation Retirement And Cleanup Registration Without Changing Original Metadata Or Content")]
    public async Task RevertsRetirementFailure()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var original = new OperationStateStore(fixture.Source.Instance, new()).Read(fixture.Receipt.JournalId).Export();
        var before = fixture.Items; var commits = fixture.Source.Database.CommitSequence;
        var operation = Guid.NewGuid();
        fixture.Hooks.Base.Execute("CREATE TRIGGER main.fail_retirement BEFORE INSERT ON record_retired_contents BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        try
        {
            Assert.Throws<SqliteException>(() => fixture.Retirement.RetireLogsPage(operation, "retirement-fixture", fixture.Receipt.Facts.RunId, "", 128));
            Assert.Equal(commits, fixture.Source.Database.CommitSequence);
            Assert.DoesNotContain(new OperationRecoveryStore(fixture.Source.Database).ReadHistory(false, ""), item => item.OperationId == operation);
            foreach (var item in before)
                using (var originalBytes = fixture.Logs.OpenOriginal(item.Key, item.SnapshotSha256))
                    Assert.Equal(item.RecordedBytes, originalBytes.Length);
        }
        finally { fixture.Hooks.Base.Execute("DROP TRIGGER main.fail_retirement;"); }
        Assert.NotNull(fixture.Retirement.RetireLogsPage(operation, "retirement-fixture", fixture.Receipt.Facts.RunId, "", 128));
        fixture.RequireOriginalMetadata(original);
    }

    [Theory(DisplayName = "Missing Or Changed Unretired Bytes Remain Unknown And Cannot Be Converted Into Retirement Authority")]
    [InlineData("missing")]
    [InlineData("tamper")]
    public async Task PreservesUnknownBytes(string fault)
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var item = fixture.Items[0]; var part = fixture.Logs.Describe(item.Key).Parts[0];
        var path = Path.Combine(fixture.Source.Instance.RuntimeRoot, "blobs", "content", part.Sha256 + ".bin");
        if (fault == "missing") File.Delete(path); else File.WriteAllText(path, "preserve-unknown");
        var original = new OperationStateStore(fixture.Source.Instance, new()).Read(fixture.Receipt.JournalId).Export();
        Assert.ThrowsAny<IOException>(() => fixture.Retirement.RetireLogsPage(Guid.NewGuid(), "retirement-fixture", fixture.Receipt.Facts.RunId, "", 128));
        Assert.Contains(fixture.Items, current => current.Key == item.Key && current.ContentAvailability == RecordContentAvailability.Available);
        Assert.ThrowsAny<IOException>(() => fixture.Logs.OpenOriginal(item.Key, item.SnapshotSha256));
        if (fault == "tamper") Assert.Equal("preserve-unknown", File.ReadAllText(path));
        fixture.RequireOriginalMetadata(original);
    }

    [Fact(DisplayName = "A Real Open Original Stream Pins Its Exact Object Across Retirement Without Becoming Deletion Permission")]
    public async Task PinsOriginalStreams()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var selected = fixture.Items[0];
        var description = fixture.Logs.Describe(selected.Key);
        using var held = fixture.Logs.OpenOriginal(selected.Key, selected.SnapshotSha256);
        var page = Assert.IsType<ContentRetirementPage>(fixture.Retirement.RetireLogsPage(Guid.NewGuid(), "retirement-fixture", fixture.Receipt.Facts.RunId, "", 128));
        fixture.WithCleanupRoot(page, root =>
        {
            var source = fixture.Source;
            try
            {
                Assert.Equal(FileCleanupResult.Quarantined,
                    new OwnedCleanupExecutor(source.Instance, new(), source.Database, fixture.Hooks.Base.Index)
                        .Execute(page.CleanupJournalId, source.Lease, root, source.PayloadRoots));
                Assert.Equal(selected.RecordedBytes, held.Length);
                var bytes = new byte[checked((int)held.Length)]; held.ReadExactly(bytes); Assert.NotEmpty(bytes);
                Assert.All(description.Parts, part => Assert.True(File.Exists(Path.Combine(source.Instance.RuntimeRoot,
                    "blobs", "content", part.Sha256 + ".bin"))));
            }
            finally { held.Dispose(); }
            var writers = new JournalWriterStore(source.Database);
            CleanupWriterObservation Observe()
            {
                source.Lease.VerifyHeld(source.Instance);
                Assert.True(root.IsActive); Assert.Equal(page.OperationId, root.OperationId);
                var actual = writers.ObserveForCurrentExecutor(page.CleanupJournalId, null);
                return new(source.Instance.InstanceId, page.CleanupJournalId, actual.IsComplete, actual.State);
            }
            var session = new CleanupRecoverySession(source.Instance, page.CleanupJournalId, new(), source.Database, Observe,
                payloadRoots: source.PayloadRoots, observer: null);
            Assert.Equal(FileCleanupResult.Cleaned, new FileCleanupRecovery(session).Recover(isExplicitQuarantineRecovery: true));
            return true;
        });
    }

    [Fact(DisplayName = "One Retired Page Preserves Every Unselected Part And Its Original Byte Counts")]
    public async Task PreservesUnselectedParts()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var before = fixture.Items.ToArray();
        var originals = before.SelectMany(item => fixture.Logs.Describe(item.Key).Parts.Select(part =>
        {
            var path = Path.Combine(fixture.Source.Instance.RuntimeRoot, "blobs", "content", part.Sha256 + ".bin");
            return (Key: (item.Key, part.Index), Path: path, part.Sha256, Bytes: File.ReadAllBytes(path),
                Identity: PhysicalObjectIdentity.Read(path));
        })).ToDictionary(part => part.Key);
        var page = Assert.IsType<ContentRetirementPage>(fixture.Retirement.RetireLogsPage(Guid.NewGuid(), "retirement-fixture",
            fixture.Receipt.Facts.RunId, limit: 1, afterSha256: ""));
        Assert.Equal(1, page.Count);
        var selected = Assert.Single(fixture.Plan(page).Items).Blob.Sha256;
        Assert.Equal(page.LastSha256, selected);
        Assert.Contains(originals.Values, part => part.Sha256 == selected);
        var unselected = originals.Values.Where(part => part.Sha256 != selected).Select(part => part.Key).ToHashSet();
        Assert.NotEmpty(unselected);
        Assert.Equal(FileCleanupResult.Cleaned, fixture.Cleanup(page));
        var after = fixture.Items.ToArray();
        Assert.Contains(after, item => item.ContentAvailability != RecordContentAvailability.Available);
        Assert.Contains(after, item => item.ContentAvailability != RecordContentAvailability.Retired);
        Assert.Equal(before.Select(item => (item.Key, item.RecordedBytes, item.PartCount)), after.Select(item => (item.Key, item.RecordedBytes, item.PartCount)));
        var available = after.SelectMany(item => fixture.Logs.Describe(item.Key).Parts
            .Where(part => part.ContentAvailability == RecordContentAvailability.Available)
            .Select(part => (Item: item, Part: part))).ToArray();
        Assert.Equal(unselected.Count, available.Length);
        Assert.True(unselected.SetEquals(available.Select(part => (part.Item.Key, part.Part.Index))));
        foreach (var (item, part) in available)
        {
            var original = originals[(item.Key, part.Index)];
            Assert.Equal(original.Sha256, part.Sha256);
            Assert.Equal(original.Identity, PhysicalObjectIdentity.Read(original.Path));
            using var input = fixture.Logs.OpenPart(item.Key, item.SnapshotSha256, part.Index);
            var bytes = new byte[checked((int)input.Length)];
            input.ReadExactly(bytes);
            Assert.Equal(original.Bytes, bytes);
        }
    }

    [Theory(DisplayName = "A Changed Proof Index Cannot Authorize Foreign Content Or Replace Any Original Receipt")]
    [InlineData("family")]
    [InlineData("membership")]
    [InlineData("operation")]
    public async Task RejectsChangedProofs(string fault)
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var page = Assert.IsType<ContentRetirementPage>(fixture.Retirement.RetireLogsPage(Guid.NewGuid(), "retirement-fixture", fixture.Receipt.Facts.RunId, "", 128));
        var original = new OperationStateStore(fixture.Source.Instance, new()).Read(fixture.Receipt.JournalId).Export();
        var id = page.OperationId.ToString("D");
        fixture.Hooks.Base.Execute(fault switch
        {
            "family" => "UPDATE main.record_content_retirements SET family_digest='" + new string('0', 64) + "' WHERE operation_id='" + id + "';",
            "membership" => "DELETE FROM main.record_retired_contents WHERE operation_id='" + id + "' AND digest=(SELECT min(digest) FROM main.record_retired_contents WHERE operation_id='" + id + "');",
            _ => "UPDATE main.operations SET subject_id='foreign-subject' WHERE operation_id='" + id + "';"
        });
        Assert.ThrowsAny<IOException>(() => RecordRetirementInventory.VerifyReadOnly(fixture.Source.Instance, fixture.Source.Database, new()));
        fixture.RequireOriginalMetadata(original);
        Assert.All(fixture.Plan(page).Items, item => Assert.True(File.Exists(fixture.PathOf(item.Blob))));
    }

    [Fact(DisplayName = "A Committed Retirement Operation Cannot Be Reused For Another Run Or Subject Before Any New Artifact Is Written")]
    public async Task BindsRetirementIdentity()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var operation = Guid.NewGuid();
        Assert.NotNull(fixture.Retirement.RetireLogsPage(operation, "retirement-fixture", fixture.Receipt.Facts.RunId, "", 128));
        var directory = Path.Combine(fixture.Source.Instance.RuntimeRoot, "blobs", "plans");
        var before = Directory.GetFiles(directory).Order(StringComparer.Ordinal).ToArray();
        Assert.Throws<NexusPipeline.Core.Operations.OperationConflictException>(() =>
            fixture.Retirement.RetireLogsPage(operation, "other-subject", fixture.Receipt.Facts.RunId, "", 128));
        Assert.Throws<NexusPipeline.Core.Operations.OperationConflictException>(() =>
            fixture.Retirement.RetireLogsPage(operation, "retirement-fixture", Guid.NewGuid(), "", 128));
        Assert.Equal(before, Directory.GetFiles(directory).Order(StringComparer.Ordinal).ToArray());
    }
}
