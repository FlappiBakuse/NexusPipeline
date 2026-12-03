using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Journals;
using NexusPipeline.Platform.Storage.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class NotificationPublicationHistoryTests(ITestOutputHelper output)
{
    [Fact(DisplayName = "Large Notification Plan Inventories Hold Verified Files Within One Segment Of Read Buffers")]
    public void BoundsActivePlanBuffers()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var records = new List<BlobReference>();
        var store = new NotificationPlanSegmentStore(source.Instance, new());
        using var connection = DatabaseConnections.Open(source.Database.DatabasePath);
        using (var write = connection.BeginTransaction(deferred: false))
        {
            for (var i = 0; i < 132; i++)
            {
                var bytes = new byte[68 * 1024];
                BitConverter.TryWriteBytes(bytes.AsSpan(), i);
                var record = new NotificationPlanRecord(NotificationPlanSegment.ReferenceFor(bytes), bytes);
                using var saved = store.PersistAndHold([record], out var segment);
                NotificationPlanRows.AddSegment(connection, write, segment, saved.Members);
                records.Add(record.Reference);
            }
            write.Commit();
        }

        using var reader = NotificationPlanAccess.Open(source.Instance, new(), source.Database.DatabasePath);
        using var snapshot = DatabaseConnections.BeginRead(connection);
        reader.ProtectActive(connection, snapshot);
        var buffers = new HashSet<byte[]>();
        for (var i = 0; i < records.Count; i++)
        {
            var bytes = reader.Read(records[i]);
            Assert.Equal(i, BitConverter.ToInt32(bytes.Span));
            Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(bytes, out var backing));
            if (backing.Offset > 0) buffers.Add(backing.Array!);
        }
        Assert.InRange(buffers.Sum(bytes => bytes.Length), 0, NotificationPlanSegment.MaximumSize);
    }

    [Fact(DisplayName = "A Sealed Notification Segment Binds Every Logical Record And Denies Changes While Held")]
    public void ProtectsSealedPlanSegment()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var instance = fixture.Source.Instance;
        var records = new[] { "{\"kind\":\"first\"}"u8.ToArray(), "{\"kind\":\"second\"}"u8.ToArray() }
            .Select(bytes => new NotificationPlanRecord(NotificationPlanSegment.ReferenceFor(bytes), bytes)).ToArray();
        var store = new NotificationPlanSegmentStore(instance, new());
        var segment = store.Persist(records.Reverse());
        Assert.Equal(segment, store.Persist(records));
        var path = Path.Combine(instance.RuntimeRoot, segment.RelativePath);

        using (var proof = store.Open(segment))
        {
            Assert.Equal(2, proof.Members.Count);
            foreach (var record in records)
                Assert.Equal(record.Bytes.ToArray(), proof.Read(record.Reference).ToArray());
            Assert.Throws<IOException>(() => proof.Read(records[0].Reference with { SizeBytes = 1 }));
            Assert.ThrowsAny<IOException>(() => File.OpenWrite(path).Dispose());
        }

        var damaged = File.ReadAllBytes(path);
        damaged[^1] ^= 1;
        File.WriteAllBytes(path, damaged);
        Assert.Throws<IOException>(() => store.Open(segment));
        Assert.Throws<IOException>(() => NotificationPlanSegment.Verify(instance.InstanceId,
            segment with { Sha256 = Convert.ToHexStringLower(SHA256.HashData(damaged)) }, damaged));
        Assert.Equal(damaged, File.ReadAllBytes(path));
    }

    [Fact(DisplayName = "Notification Segment Bounds Reject Duplicate Records And Cross-Instance Or Trailing Bytes")]
    public void RejectsInvalidPlanSegmentShape()
    {
        var instance = Guid.NewGuid();
        var bytes = "{\"type\":\"fixture\"}"u8.ToArray();
        var record = new NotificationPlanRecord(NotificationPlanSegment.ReferenceFor(bytes), bytes);
        Assert.Throws<IOException>(() => NotificationPlanSegment.Encode(instance, [record, record]));
        var encoded = NotificationPlanSegment.Encode(instance, [record]);
        Assert.Throws<IOException>(() => NotificationPlanSegment.Verify(Guid.NewGuid(), encoded.Reference, encoded.Bytes));
        var extended = encoded.Bytes.Append((byte)0).ToArray();
        Assert.Throws<IOException>(() => NotificationPlanSegment.Verify(instance,
            encoded.Reference with { SizeBytes = extended.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(extended)) }, extended));
    }

    [Fact(DisplayName = "Current Notification Plans Use Only The Segment And Member Tables")]
    public void UsesOnlyCurrentPlanTables()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        using var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, domains: DatabaseDomain.Notifications);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT name FROM notifications.sqlite_schema
            WHERE type='table' AND name GLOB 'notification_plan_*' ORDER BY name;
            """);
        using var rows = command.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal("notification_plan_members", rows.GetString(0));
        Assert.True(rows.Read());
        Assert.Equal("notification_plan_segments", rows.GetString(0));
        Assert.False(rows.Read());
    }

    [Fact(DisplayName = "The Completed Keep Save And Its Exact Replay Survive Closing And Reopening Storage")]
    public async Task ReopensCompletedKeepPublication()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        const string subject = "fixture:notification-keep-restart";
        var task = Guid.NewGuid();
        var original = new NotificationTaskInput("original", "", NotificationTaskKind.Smtp, false, NotificationChannelConfiguration.Default);
        _ = await catalog.SaveAsync(Guid.NewGuid(), subject, 0, task, 0, original, []);
        var operation = Guid.NewGuid();
        var input = original with { Name = "committed before restart" };
        Assert.Equal(2, (await catalog.SaveAsync(operation, subject, 1, task, 1, input, [])).Revision);

        var orphanBytes = "unregistered notification publication"u8.ToArray();
        var orphanRecord = new NotificationPlanRecord(NotificationPlanSegment.ReferenceFor(orphanBytes), orphanBytes);
        var store = new NotificationPlanSegmentStore(source.Instance, new());
        var orphan = store.Persist([orphanRecord]);
        var orphanPath = Path.Combine(source.Instance.RuntimeRoot, orphan.RelativePath);
        var staging = Path.Combine(store.DirectoryPath, $".{Guid.NewGuid():N}.staging");
        var partial = Path.Combine(store.DirectoryPath, $".{Guid.NewGuid():N}.staging");
        var foreign = NotificationPlanSegment.Encode(Guid.NewGuid(), [orphanRecord]);
        var foreignPath = Path.Combine(source.Instance.RuntimeRoot, foreign.Reference.RelativePath);
        File.Copy(orphanPath, staging);
        File.WriteAllBytes(partial, orphanBytes);
        File.WriteAllBytes(foreignPath, foreign.Bytes);

        source.Lease.Dispose();
        using var reopened = InstanceLease.Acquire(source.Instance, new());
        var database = StateDatabase.OpenExisting(source.Instance, Path.Combine(source.Root, "notification-restart-inspection"),
            new JournalStartupAdmission(source.Instance, new(), source.PayloadRoots), reopened);
        var index = new StartupJournalRecovery(source.Instance, new(), database, source.PayloadRoots).Recover(reopened);
        var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
        var restored = new NotificationCatalogService(source.Instance, database, reopened, resources, index, new());
        using (store.Open(orphan))
        {
            NotificationPlanReclamation.Reclaim(source.Instance, database, reopened, new());
            Assert.True(File.Exists(orphanPath));
        }
        NotificationPlanReclamation.Reclaim(source.Instance, database, reopened, new());
        Assert.False(File.Exists(orphanPath));
        Assert.False(File.Exists(staging));
        Assert.Equal(orphanBytes, File.ReadAllBytes(partial));
        Assert.Equal(foreign.Bytes, File.ReadAllBytes(foreignPath));
        Assert.Equal((2L, input.Name), (restored.Read().Revision, Assert.Single(restored.Read().Tasks).Name));
        Assert.Equal(2, (await restored.SaveAsync(operation, subject, 1, task, 1, input, [])).Revision);
    }

    [Fact(DisplayName = "A Catalog Commit Between Observation And Admission Enforces The Current Revision And Preserves Replay")]
    public async Task FreezesAgainstAConcurrentCatalogCommit()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease, fixture.Resources, fixture.Index, new());
        const string subject = "fixture:notification-admission-race";
        _ = await catalog.SetMaximumAsync(Guid.NewGuid(), subject, 0, 11);
        var concurrentId = Guid.NewGuid();
        using (var observed = NotificationPlanAccess.Open(source.Instance, new(), source.Database.DatabasePath))
        {
            using (var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, domains: NotificationPublicationInventory.Domains))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                observed.ProtectActive(connection, transaction);
                transaction.Commit();
            }
            var competing = catalog.SetMaximumAsync(concurrentId, subject, 1, 12);
            Assert.True(competing.IsCompletedSuccessfully);
            Assert.Equal(2, (await competing).Revision);
            var operation = Guid.NewGuid();
            using var root = fixture.Resources.TryAcquire(operation,
                [new("notifications:catalog", ResourceClaimMode.Mutation), new("secrets:fields", ResourceClaimMode.Mutation)]).Lease!;
            Assert.NotNull(root);
            var prepare = new NotificationCatalogPreparation(source.Instance, source.Database, new());
            var original = new NotificationCatalogRequest(NotificationCatalogChange.Limit, 1, null, null, null, [], 13);
            Assert.Equal("notification_revision_conflict", Assert.Throws<InvalidOperationException>(() =>
                prepare.Freeze(root, fixture.Resources, operation, subject, original, [])).Message);
            using var prepared = prepare.Freeze(root, fixture.Resources, operation, subject, original with { ExpectedCatalogRevision = 2 }, []);
            Assert.Equal((2L, 12, 3L, 13), (prepared.Publication.Before.Catalog.Revision, prepared.Publication.Before.Catalog.MaximumTasks,
                prepared.Publication.After.Catalog.Revision, prepared.Publication.After.Catalog.MaximumTasks));
        }
        Assert.Equal(2, (await catalog.SetMaximumAsync(concurrentId, subject, 1, 12)).Revision);
        Assert.Equal(2, catalog.Read().Revision);
    }

    [Fact(DisplayName = "Publication History Shares Packed Catalog Revisions And Rechecks The Pack On The Next Audit")]
    public async Task SharesProtectedCatalogRevisions()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var instance = source.Instance;
        var catalog = new NotificationCatalogService(instance, source.Database, source.Lease, fixture.Resources, fixture.Index, new());
        const string subject = "fixture:publication-history";
        _ = await catalog.SaveAsync(Guid.NewGuid(), subject, 0, Guid.NewGuid(), 0,
            new("historical task", "", NotificationTaskKind.Webhook, false, NotificationChannelConfiguration.Default), []);
        var shared = new List<BlobReference>();
        var last = Guid.Empty;
        for (var revision = 1; revision < 12; revision++)
        {
            using (var reader = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true,
                domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications))
            {
                var cursor = NotificationCatalogRows.ReadCurrent(reader, null)!;
                shared.Add(cursor.Reference);
            }
            last = Guid.NewGuid();
            var result = await catalog.SetMaximumAsync(last, subject, revision, revision % 2 == 1 ? 11 : 12);
            Assert.Equal(revision + 1, result.Revision);
        }

        Assert.Equal(12, (await catalog.SetMaximumAsync(last, subject, 11, 11)).Revision);
        var inventory = new NotificationPublicationInventory(instance, source.Database, new());
        inventory.VerifyReadOnly();
        var packed = shared.Select(reference => ActivePackPath(instance, source.Database, reference)).ToArray();
        Assert.True(packed.Distinct(StringComparer.OrdinalIgnoreCase).Count() < shared.Count);
        Assert.All(shared, reference => Assert.False(File.Exists(Path.Combine(instance.RuntimeRoot, reference.RelativePath))));

        var old = packed[0];
        Assert.ThrowsAny<IOException>(() => File.OpenWrite(old).Dispose());
        source.Lease.NotificationPublications.Invalidate();
        var bytes = File.ReadAllBytes(old);
        bytes[0] ^= 1;
        File.WriteAllBytes(old, bytes);
        Assert.ThrowsAny<IOException>(() => inventory.VerifyReadOnly());
        output.WriteLine($"catalog audit: {shared.Count} shared revisions, {packed.Distinct().Count()} active packs");
    }

    [Fact(DisplayName = "Catalog History Uses One Read Snapshot And Still Rejects A Missing Historical Outcome")]
    public async Task AuditsPublishedHistoryInOneSnapshot()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        var first = Guid.NewGuid();
        const string subject = "fixture:publication-history";
        for (var index = 0; index < 12; index++)
        {
            var result = await catalog.SetMaximumAsync(index == 0 ? first : Guid.NewGuid(), subject, index,
                index % 2 == 0 ? 11 : 12);
            Assert.Equal(index + 1, result.Revision);
        }
        Assert.Equal(1, (await catalog.SetMaximumAsync(first, subject, 0, 11)).Revision);
        Assert.Equal(12, catalog.Read().Revision);

        var path = source.Database.DatabasePath;
        var transactions = 0;
        SQLitePCL.sqlite3 handle;
        SQLitePCL.strdelegate_trace trace = (_, sql) =>
        {
            if (sql.StartsWith("BEGIN", StringComparison.Ordinal)) transactions++;
        };
        using (var reader = DatabaseConnections.Open(path, readOnly: true,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications | DatabaseDomain.Extensions | DatabaseDomain.System))
        {
            handle = reader.Handle!;
            SQLitePCL.raw.sqlite3_trace(handle, trace, null);
        }
        var inventory = new NotificationPublicationInventory(source.Instance, source.Database, new());
        try { inventory.VerifyReadOnly(); }
        finally { SQLitePCL.raw.sqlite3_trace(handle, (SQLitePCL.strdelegate_trace?)null, null); }

        using (var writer = DatabaseConnections.Open(path, allowPooling: false,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications))
        using (var remove = DatabaseConnections.Command(writer, null,
            "DELETE FROM notifications.notification_publication_outcomes WHERE operation_id=$0;", first.ToString("D")))
            Assert.Equal(1, remove.ExecuteNonQuery());
        var rejected = await Assert.ThrowsAsync<IOException>(() => catalog.SetMaximumAsync(first, subject, 0, 11).AsTask());
        Assert.Equal("notification_publication_outcome_unbound", rejected.Message);
        Assert.Equal(12, catalog.Read().Revision);
        output.WriteLine($"catalog audit: 12 publications, {transactions} SQLite read transactions");
        Assert.Equal(1, transactions);
    }

    [Fact(DisplayName = "A Replayed Catalog Request Reuses Its Validated History Until An Independent Commit Changes It")]
    public async Task ReusesUnchangedReplayHistory()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        var first = Guid.NewGuid();
        const string subject = "fixture:catalog-replay";
        for (var revision = 0; revision < 12; revision++)
            _ = await catalog.SetMaximumAsync(revision == 0 ? first : Guid.NewGuid(), subject, revision, revision % 2 == 0 ? 11 : 12);
        Assert.Equal(1, (await catalog.SetMaximumAsync(first, subject, 0, 11)).Revision);

        var path = source.Database.DatabasePath;
        SQLitePCL.sqlite3 handle;
        var enumerations = 0;
        SQLitePCL.strdelegate_trace trace = (_, sql) =>
        {
            if (sql.Contains("FROM notifications.notification_publications ORDER BY after_revision,operation_id", StringComparison.Ordinal))
                enumerations++;
        };
        using (var reader = DatabaseConnections.Open(path, readOnly: true,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications | DatabaseDomain.Extensions | DatabaseDomain.System))
        {
            handle = reader.Handle!;
            SQLitePCL.raw.sqlite3_trace(handle, trace, null);
        }
        try { Assert.Equal(1, (await catalog.SetMaximumAsync(first, subject, 0, 11)).Revision); }
        finally { SQLitePCL.raw.sqlite3_trace(handle, (SQLitePCL.strdelegate_trace?)null, null); }

        using (var writer = DatabaseConnections.Open(path, allowPooling: false,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications))
        using (var remove = DatabaseConnections.Command(writer, null,
            "DELETE FROM notifications.notification_publication_outcomes WHERE operation_id=$0;", first.ToString("D")))
            Assert.Equal(1, remove.ExecuteNonQuery());
        var error = await Assert.ThrowsAsync<IOException>(() => catalog.SetMaximumAsync(first, subject, 0, 11).AsTask());
        Assert.Equal("notification_publication_outcome_unbound", error.Message);
        Assert.Equal(12, catalog.Read().Revision);
        output.WriteLine($"catalog replay: 12 publications, {enumerations} history enumerations");
        Assert.Equal(0, enumerations);
    }

    [Fact(DisplayName = "Existing Task Keep Saves Read One Credential Snapshot And Extend Verified Publication History")]
    public async Task ExtendsVerifiedKeepHistory()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        var task = Guid.NewGuid();
        var first = Guid.NewGuid();
        const string subject = "fixture:catalog-keep-history";
        var input = new NotificationTaskInput("fixture", "", NotificationTaskKind.Smtp, false, NotificationChannelConfiguration.Default);
        _ = await catalog.SaveAsync(first, subject, 0, task, 0, input, []);
        _ = await catalog.SaveAsync(Guid.NewGuid(), subject, 1, task, 1, input with { Name = "warm" }, []);

        var path = source.Database.DatabasePath;
        var batches = 0;
        var fieldReads = 0;
        var enumerations = 0;
        var checkedBeforeCommit = 0;
        var checkedAfterCommit = 0;
        var writing = false;
        SQLitePCL.strdelegate_trace trace = (_, sql) =>
        {
            if (sql.Contains("SELECT field,revision,secret_id FROM system.secret_fields", StringComparison.Ordinal)) batches++;
            if (sql.Contains("SELECT revision,secret_id FROM system.secret_fields", StringComparison.Ordinal)) fieldReads++;
            if (sql.Contains("FROM notifications.notification_publications ORDER BY after_revision,operation_id", StringComparison.Ordinal)) enumerations++;
        };
        var readFields = Instrument(DatabaseDomain.Runtime | DatabaseDomain.System);
        var readHistory = Instrument(NotificationPublicationInventory.Domains);
        SQLitePCL.strdelegate_trace writeTrace = (state, sql) =>
        {
            trace(state, sql);
            if (sql.StartsWith("BEGIN IMMEDIATE", StringComparison.OrdinalIgnoreCase)) writing = true;
            if (sql.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase) || sql.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase))
                writing = false;
            if (!sql.Contains("SELECT 1 FROM notifications.notification_publications", StringComparison.Ordinal) ||
                !sql.Contains("AND before_revision=", StringComparison.Ordinal) || !sql.Contains("AND after_revision=", StringComparison.Ordinal)) return;
            if (writing) checkedBeforeCommit++;
            else checkedAfterCommit++;
        };
        var writeHistory = Instrument(DatabaseDomain.All, readOnly: false, callback: writeTrace);
        var keep = Enum.GetValues<NotificationSecretField>()
            .Select(field => new NotificationSecretEdit(field, 0, SecretDisposition.Keep, null)).ToArray();
        try
        {
            for (var revision = 2; revision <= 4; revision++)
            {
                var operation = Guid.NewGuid();
                var updated = input with { Name = $"fixture {revision}" };
                var sequence = source.Database.CommitSequence;
                var result = await catalog.SaveAsync(operation, subject, revision, task, revision, updated, keep);
                Assert.Equal((revision + 1L, updated.Name), (result.Revision, Assert.Single(result.Tasks).Name));
                var replay = await catalog.SaveAsync(operation, subject, revision, task, revision, updated, keep);
                Assert.Equal(result.Revision, replay.Revision);
                Assert.Equal(sequence + 1, source.Database.CommitSequence);
            }
        }
        finally
        {
            foreach (var handle in new[] { readFields, readHistory, writeHistory })
                SQLitePCL.raw.sqlite3_trace(handle, (SQLitePCL.strdelegate_trace?)null, null);
        }

        Assert.Equal(12, batches);
        Assert.Equal(0, fieldReads);
        Assert.Equal(0, enumerations);
        Assert.Equal(3, checkedBeforeCommit);
        Assert.Equal(0, checkedAfterCommit);
        using (var writer = DatabaseConnections.Open(path, allowPooling: false, domains: DatabaseDomain.Runtime | DatabaseDomain.System))
        using (var tamper = DatabaseConnections.Command(writer, null,
            "UPDATE system.secret_mutations SET result_readable=1 WHERE operation_id=$0;",
            NotificationPublicationCodec.ChildOperation(first, NotificationSecretField.SmtpPassword).ToString("D")))
            Assert.Equal(1, tamper.ExecuteNonQuery());
        var rejected = await Assert.ThrowsAsync<IOException>(() =>
            catalog.SaveAsync(Guid.NewGuid(), subject, 5, task, 5, input, keep).AsTask());
        Assert.Equal("notification_secret_result_sql_unbound", rejected.Message);
        Assert.Equal(5, catalog.Read().Revision);

        SQLitePCL.sqlite3 Instrument(DatabaseDomain domains, bool readOnly = true, SQLitePCL.strdelegate_trace? callback = null)
        {
            using var reader = DatabaseConnections.Open(path, readOnly: readOnly, domains: domains);
            SQLitePCL.raw.sqlite3_trace(reader.Handle!, callback ?? trace, null);
            return reader.Handle!;
        }
    }

    [Fact(DisplayName = "An Atomic Keep Save Rolls Back Its Acceptance When Catalog Publication Fails")]
    public async Task RollsBackKeepAcceptance()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        const string subject = "fixture:catalog-keep-rollback";
        var task = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var input = new NotificationTaskInput("fixture", "", NotificationTaskKind.Smtp, false, NotificationChannelConfiguration.Default);
        _ = await catalog.SaveAsync(Guid.NewGuid(), subject, 0, task, 0, input, []);
        var path = source.Database.DatabasePath;
        using var writer = DatabaseConnections.Open(path, allowPooling: false,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications);
        using (var fail = DatabaseConnections.Command(writer, null, """
            CREATE TRIGGER notifications.fixture_keep_failure BEFORE INSERT ON notification_publication_outcomes
            BEGIN SELECT RAISE(ABORT,'notification_final_fault'); END;
            """))
            fail.ExecuteNonQuery();
        var renamed = input with { Name = "kept" };
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
            () => catalog.SaveAsync(operation, subject, 1, task, 1, renamed, []).AsTask());
        Assert.Equal(1, catalog.Read().Revision);
        using (var accepted = DatabaseConnections.Command(writer, null, "SELECT status FROM main.operations WHERE operation_id IN ($0,$1);",
            operation.ToString("D"), NotificationPublicationCodec.ChildOperation(operation, NotificationSecretField.SmtpPassword).ToString("D")))
            Assert.Null(accepted.ExecuteScalar());
        using (var drop = DatabaseConnections.Command(writer, null, "DROP TRIGGER notifications.fixture_keep_failure;"))
            drop.ExecuteNonQuery();
        var committed = await catalog.SaveAsync(operation, subject, 1, task, 1, renamed, []);
        Assert.Equal(2, committed.Revision);
        Assert.Equal("kept", Assert.Single(committed.Tasks).Name);
    }

    [Theory(DisplayName = "Journal-Free Catalog Changes Leave No Stranded Acceptance When Their Sole Commit Fails")]
    [InlineData("first")]
    [InlineData("limit")]
    [InlineData("reorder")]
    [InlineData("delete")]
    public async Task RollsBackJournalFreePublication(string change)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease, fixture.Resources, fixture.Index, new());
        const string subject = "fixture:notification-journal-free";
        var input = new NotificationTaskInput("first", "", NotificationTaskKind.Smtp, false, NotificationChannelConfiguration.Default);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        if (change is "reorder" or "delete") _ = await catalog.SaveAsync(Guid.NewGuid(), subject, 0, first, 0, input, []);
        if (change == "reorder") _ = await catalog.SaveAsync(Guid.NewGuid(), subject, 1, second, 0, input with { Name = "second" }, []);
        var operation = Guid.NewGuid();
        var revision = catalog.Read().Revision;
        var sequence = source.Database.CommitSequence;
        Task<NotificationTaskCatalog> Save() => (change switch
        {
            "limit" => catalog.SetMaximumAsync(operation, subject, revision, 11),
            "reorder" => catalog.ReorderAsync(operation, subject, revision, [second, first]),
            "delete" => catalog.DeleteAsync(operation, subject, revision, first, 1),
            _ => catalog.SaveAsync(operation, subject, revision, first, 0, input, [])
        }).AsTask();
        using var connection = DatabaseConnections.Open(source.Database.DatabasePath, allowPooling: false,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications);
        using (var interrupt = DatabaseConnections.Command(connection, null, """
            CREATE TRIGGER notifications.fixture_journal_free_failure BEFORE INSERT ON notification_publication_outcomes
            BEGIN SELECT RAISE(ABORT,'fixture_journal_free_commit'); END;
            """)) interrupt.ExecuteNonQuery();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(Save);
        Assert.Equal(revision, catalog.Read().Revision);
        Assert.Equal(sequence, source.Database.CommitSequence);
        using (var status = DatabaseConnections.Command(connection, null, "SELECT status FROM main.operations WHERE operation_id=$0;", operation.ToString("D")))
            Assert.Null(status.ExecuteScalar());
        using (var ready = DatabaseConnections.Command(connection, null, "DROP TRIGGER notifications.fixture_journal_free_failure;")) ready.ExecuteNonQuery();
        Assert.Equal(revision + 1, (await Save()).Revision);
        Assert.Equal(sequence + 1, source.Database.CommitSequence);
        Assert.Equal(revision + 1, (await Save()).Revision);
        Assert.Equal(sequence + 1, source.Database.CommitSequence);
    }

    [Theory(DisplayName = "Publication Validation Binds Every Saved Task In Its Original Order")]
    [InlineData("order")]
    [InlineData("configuration")]
    public void RejectsChangedPublicationMembers(string change)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var instance = fixture.Source.Instance;
        using var protectedBlobs = BlobReadScope.Hold(instance);
        using var plans = NotificationPlanAccess.Open(instance, new(), fixture.Source.Database.DatabasePath);
        using (var connection = DatabaseConnections.Open(fixture.Source.Database.DatabasePath, readOnly: true, domains: NotificationPublicationInventory.Domains))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            plans.ProtectActive(connection, transaction);
            transaction.Commit();
        }
        plans.Draft = new(plans);
        var codec = new NotificationCatalogCodec(instance, new());
        var first = new NotificationTaskDefinition(Guid.NewGuid(), 1, "first", "", NotificationTaskKind.Smtp, false,
            NotificationChannelConfiguration.Default);
        var second = first with { Id = Guid.NewGuid(), Name = "second" };
        var before = codec.Persist(new(2, 10, [first, second]));
        var request = new NotificationCatalogRequest(NotificationCatalogChange.Limit, 2, null, null, null, [], 11);
        var expected = NotificationPublicationCodec.Apply(before.Catalog, request);
        var expectedAfter = codec.Persist(expected, before);
        var modified = first with { Configuration = first.Configuration with { SmtpSubjectPrefix = "[changed]" } };
        var after = codec.Persist(expected with { Tasks = change == "order" ? [second, first] : [modified, second] }, before);
        const string subject = "fixture:catalog-publication-members";
        var fields = ImmutableArray<NotificationSecretChange>.Empty;
        var document = new NotificationPublicationDocument("nexus.notification.publication", 1, instance.InstanceId,
            Guid.NewGuid(), subject, NotificationPublicationCodec.Digest(instance.InstanceId, subject, request, fields),
            request, before.Reference, expectedAfter.Reference, fields);
        var publication = new NotificationPublicationCodec(instance, new());
        Assert.Equal(3, publication.Persist(document, before, expectedAfter, protectedBlobs).After.Catalog.Revision);
        var error = Assert.Throws<IOException>(() =>
            publication.Persist(document with { After = after.Reference }, before, after, protectedBlobs));
        Assert.Equal("notification_publication_catalog_unbound", error.Message);
    }

    [Fact(DisplayName = "Compacted History Rejects A Corrupted Earlier Publication Even After More Than 128 Records")]
    public async Task RevalidatesHistoryBeyondFileProtectionLimit()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        const string subject = "fixture:catalog-protection-limit";
        var task = Guid.NewGuid();
        var first = Guid.NewGuid();
        var input = new NotificationTaskInput("fixture", "", NotificationTaskKind.Smtp, false, NotificationChannelConfiguration.Default);
        _ = await catalog.SaveAsync(first, subject, 0, task, 0, input, []);
        BlobReference original;
        using (var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, domains: NotificationPublicationInventory.Domains))
        using (var command = DatabaseConnections.Command(connection, null,
            "SELECT relative_path,size_bytes,sha256 FROM notifications.notification_publications WHERE operation_id=$0;", first.ToString("D")))
        using (var row = command.ExecuteReader())
        {
            Assert.True(row.Read());
            original = new(row.GetString(0), row.GetInt64(1), row.GetString(2));
        }
        var initial = ActivePackPath(source.Instance, source.Database, original);
        using (NotificationPlanAccess.Hold(source.Instance, new(), original))
        {
            for (var revision = 1; revision < 43; revision++)
                _ = await catalog.SaveAsync(Guid.NewGuid(), subject, revision, task, revision, input with { Name = $"name-{revision}" }, []);
            Assert.ThrowsAny<IOException>(() => File.OpenWrite(initial).Dispose());
        }
        using (File.OpenWrite(initial)) { }
        var old = ActivePackPath(source.Instance, source.Database, original);
        Assert.NotEqual(initial, old);
        Assert.True(File.Exists(initial));
        Assert.ThrowsAny<IOException>(() => File.OpenWrite(old).Dispose());
        source.Lease.NotificationPublications.Invalidate();
        var damaged = File.ReadAllBytes(old);
        damaged[0] ^= 1;
        File.WriteAllBytes(old, damaged);
        _ = await Assert.ThrowsAnyAsync<IOException>(() => catalog.SaveAsync(Guid.NewGuid(), subject, 43, task, 43, input, []).AsTask());
        Assert.Equal(43, catalog.Read().Revision);
    }

    [Theory(DisplayName = "Catalog Acceptance Protects Audited Files And Rejects Changes To Historical Rows")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuardsHistoryThroughAcceptance(bool changeDatabase)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        const string subject = "fixture:catalog-acceptance-history";
        var first = Guid.NewGuid();
        var revision = changeDatabase ? 2 : 65;
        BlobReference original;
        _ = await catalog.SetMaximumAsync(first, subject, 0, 11);
        var path = source.Database.DatabasePath;
        using (var connection = DatabaseConnections.Open(path, readOnly: true, domains: NotificationPublicationInventory.Domains))
            original = NotificationCatalogRows.ReadCurrent(connection, null)!.Reference;
        for (var current = 1; current < revision; current++)
            _ = await catalog.SetMaximumAsync(Guid.NewGuid(), subject, current, current % 2 == 0 ? 11 : 12);
        var old = ActivePackPath(source.Instance, source.Database, original);
        source.Lease.NotificationPublications.Invalidate();

        var bytes = File.ReadAllBytes(old);
        bytes[0] ^= 1;
        if (!changeDatabase) using (File.OpenWrite(old)) { }
        using var external = DatabaseConnections.Open(path, allowPooling: false, domains: NotificationPublicationInventory.Domains);
        var changed = false;
        var denied = false;
        var writes = 0;
        Exception? error = null;
        SQLitePCL.strdelegate_trace trace = (_, sql) =>
        {
            if (!sql.StartsWith("BEGIN IMMEDIATE", StringComparison.OrdinalIgnoreCase) || ++writes != 1) return;
            try
            {
                if (changeDatabase)
                {
                    using var remove = DatabaseConnections.Command(external, null,
                        "DELETE FROM notifications.notification_publication_outcomes WHERE operation_id=$0;", first.ToString("D"));
                    changed = remove.ExecuteNonQuery() == 1;
                }
                else File.WriteAllBytes(old, bytes);
            }
            catch (IOException) when (!changeDatabase) { denied = true; }
            catch (Exception failure) { error = failure; }
        };
        SQLitePCL.sqlite3 writer;
        using (var connection = DatabaseConnections.Open(path, domains: DatabaseDomain.All))
        {
            writer = connection.Handle!;
            SQLitePCL.raw.sqlite3_trace(writer, trace, null);
        }
        var operation = Guid.NewGuid();
        try
        {
            if (changeDatabase)
            {
                await Assert.ThrowsAsync<IOException>(() => catalog.SetMaximumAsync(operation, subject, revision, 13).AsTask());
                using var accepted = DatabaseConnections.Command(external, null,
                    "SELECT status FROM main.operations WHERE operation_id=$0;", operation.ToString("D"));
                Assert.Null(accepted.ExecuteScalar());
                using var published = DatabaseConnections.Command(external, null,
                    "SELECT 1 FROM notifications.notification_publication_outcomes WHERE operation_id=$0;", operation.ToString("D"));
                Assert.Null(published.ExecuteScalar());
            }
            else Assert.Equal(revision + 1, (await catalog.SetMaximumAsync(operation, subject, revision, 13)).Revision);
        }
        finally { SQLitePCL.raw.sqlite3_trace(writer, (SQLitePCL.strdelegate_trace?)null, null); }
        Assert.Equal(1, writes);
        Assert.Null(error);
        Assert.True(changeDatabase ? changed : denied);
        Assert.Equal(changeDatabase ? revision : revision + 1, catalog.Read().Revision);
        if (!changeDatabase)
        {
            Assert.ThrowsAny<IOException>(() => File.OpenWrite(old).Dispose());
            source.Lease.NotificationPublications.Invalidate();
            using (File.OpenWrite(old)) { }
        }
    }

    [Fact(DisplayName = "A Cached Parsed History Plan Still Requires The Exact Current File Bytes")]
    public void ReusesParsedHistoryOnlyAfterRecheckingBytes()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var instance = fixture.Source.Instance;
        var codec = new NotificationCatalogCodec(instance, new(), new());
        var initial = NotificationCatalogCodec.EmptyPlan(instance.InstanceId).Reference;
        var path = ActivePackPath(instance, fixture.Source.Database, initial);
        var first = codec.ReadDocument<NotificationCatalogDocument>(initial);
        Assert.Same(first, codec.ReadDocument<NotificationCatalogDocument>(initial));
        var damaged = File.ReadAllBytes(path);
        damaged[^1] ^= 1;
        File.WriteAllBytes(path, damaged);
        Assert.ThrowsAny<IOException>(() => codec.ReadDocument<NotificationCatalogDocument>(initial));
    }

    [Fact(DisplayName = "Cold Publication Reads Keep Their First Verified Segment Through The Catalog Snapshot")]
    public async Task KeepsColdPublicationSegmentThroughSnapshot()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        for (var revision = 0; revision < 12; revision++)
            await catalog.SetMaximumAsync(Guid.NewGuid(), "fixture:catalog-cold-snapshot", revision, revision % 2 == 0 ? 11 : 12);

        source.Lease.NotificationPublications.Invalidate();
        BlobReference reference;
        string activePack;
        SQLitePCL.sqlite3 handle;
        const DatabaseDomain domains = DatabaseDomain.Runtime | DatabaseDomain.Notifications;
        var lookups = 0;
        var readTransactions = 0;
        string? openedForWrite = null;
        using (var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, domains: domains))
        {
            using (var snapshot = DatabaseConnections.BeginRead(connection))
            {
                reference = NotificationCatalogRows.ReadPublishedReference(connection, snapshot, 1);
                snapshot.Commit();
            }
            activePack = ActivePackPath(source.Instance, source.Database, reference);
            var initial = NotificationCatalogCodec.EmptyPlan(source.Instance.InstanceId).Reference;
            Assert.Equal(activePack, ActivePackPath(source.Instance, source.Database, initial));
            handle = connection.Handle!;
            SQLitePCL.raw.sqlite3_trace(handle, (_, sql) =>
            {
                if (sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase)) readTransactions++;
                if (!sql.Contains("WHERE m.sha256=", StringComparison.Ordinal) || ++lookups != 2) return;
                try { using var write = File.OpenWrite(activePack); openedForWrite = activePack; }
                catch (IOException) { }
            }, null);
        }
        try
        {
            var publication = new NotificationPublicationCodec(source.Instance, new()).Read(reference);
            Assert.Equal((0L, 1L, 11), (publication.Before.Catalog.Revision, publication.After.Catalog.Revision,
                publication.After.Catalog.MaximumTasks));
        }
        finally { SQLitePCL.raw.sqlite3_trace(handle, (SQLitePCL.strdelegate_trace?)null, null); }
        Assert.Equal(3, lookups);
        Assert.Null(openedForWrite);
        Assert.Equal(1, readTransactions);
        using (File.OpenWrite(activePack)) { }
    }

    [Fact(DisplayName = "An Independent Notification Plan Hold Protects The Exact Packed Member Through Reader Disposal")]
    public void ReusesOnlyRetainedPlanEvidence()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var instance = fixture.Source.Instance;
        var initial = NotificationCatalogCodec.EmptyPlan(instance.InstanceId).Reference;
        var path = ActivePackPath(instance, fixture.Source.Database, initial);
        IDisposable retained;
        using (var access = NotificationPlanAccess.Open(instance, new(), fixture.Source.Database.DatabasePath))
        {
            Assert.Throws<IOException>(() => access.Read(initial with { SizeBytes = initial.SizeBytes + 1 }));
            _ = access.Read(initial);
            retained = NotificationPlanAccess.Hold(instance, new(), initial);
        }
        using (retained)
        {
            Assert.ThrowsAny<IOException>(() => File.OpenWrite(path).Dispose());
            Assert.ThrowsAny<IOException>(() => Directory.Move(Path.GetDirectoryName(path)!, Path.GetDirectoryName(path)! + "-moved"));
        }
        var damage = File.ReadAllBytes(path);
        damage[0] ^= 1;
        File.WriteAllBytes(path, damage);
        Assert.Throws<IOException>(() => new NotificationCatalogCodec(instance, new()).Read(initial));
    }

    private static string ActivePackPath(RuntimeInstance instance, StateDatabase database, BlobReference reference)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: NotificationPublicationInventory.Domains);
        var segment = NotificationPlanRows.Locate(connection, null, reference)!.Segment;
        return Path.Combine(instance.RuntimeRoot, segment.RelativePath);
    }

    [Theory(DisplayName = "Consecutive Catalog Changes Extend Protected History And Detect An Independent Historical Mutation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtendsVerifiedLimitHistory(bool reorder)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        var first = Guid.NewGuid();
        const string subject = "fixture:catalog-limit-history";
        var id = Guid.NewGuid(); var next = Guid.NewGuid();
        var start = 0;
        if (reorder)
        {
            var task = new NotificationTaskInput("fixture", "", NotificationTaskKind.Webhook, false, NotificationChannelConfiguration.Default);
            _ = await catalog.SaveAsync(Guid.NewGuid(), subject, 0, id, 0, task, []);
            _ = await catalog.SaveAsync(Guid.NewGuid(), subject, 1, next, 0, task with { Name = "fixture second" }, []);
            start = 2;
        }
        for (var revision = start; revision < 12; revision++)
            _ = await catalog.SetMaximumAsync(revision == start ? first : Guid.NewGuid(), subject, revision, revision % 2 == 0 ? 11 : 12);
        Assert.Equal(start + 1, (await catalog.SetMaximumAsync(first, subject, start, 11)).Revision);

        var path = source.Database.DatabasePath;
        var enumerations = 0;
        var appends = 0;
        SQLitePCL.strdelegate_trace trace = (_, sql) =>
        {
            if (sql.Contains("FROM notifications.notification_publications ORDER BY after_revision,operation_id", StringComparison.Ordinal))
                enumerations++;
            if (sql.Contains("WHERE operation_id=", StringComparison.Ordinal) && sql.Contains("AND before_revision=", StringComparison.Ordinal)) appends++;
        };
        var readerHandle = Instrument(readOnly: true,
            DatabaseDomain.Runtime | DatabaseDomain.Notifications | DatabaseDomain.Extensions | DatabaseDomain.System);
        var writerHandle = Instrument(readOnly: false, DatabaseDomain.All);
        try
        {
            var changed = reorder ? await catalog.ReorderAsync(Guid.NewGuid(), subject, 12, [next, id]) :
                await catalog.SetMaximumAsync(Guid.NewGuid(), subject, 12, 13);
            Assert.Equal(13, changed.Revision);
            if (reorder) Assert.Equal([next, id], changed.Tasks.Select(task => task.Id));
            Assert.Equal(14, (await catalog.SetMaximumAsync(Guid.NewGuid(), subject, 13, 14)).Revision);
        }
        finally
        {
            foreach (var handle in new[] { readerHandle, writerHandle })
                SQLitePCL.raw.sqlite3_trace(handle, (SQLitePCL.strdelegate_trace?)null, null);
        }

        using (var writer = DatabaseConnections.Open(path, allowPooling: false,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications))
        using (var remove = DatabaseConnections.Command(writer, null,
            "DELETE FROM notifications.notification_publication_outcomes WHERE operation_id=$0;", first.ToString("D")))
            Assert.Equal(1, remove.ExecuteNonQuery());
        var error = await Assert.ThrowsAsync<IOException>(() => catalog.SetMaximumAsync(Guid.NewGuid(), subject, 14, 15).AsTask());
        Assert.Equal("notification_publication_outcome_unbound", error.Message);
        Assert.Equal(14, catalog.Read().Revision);
        output.WriteLine($"catalog changes: 12 historical publications plus 2 actual changes, {enumerations} history enumerations, {appends} verified append rows");
        Assert.Equal(2, appends);
        Assert.Equal(0, enumerations);

        SQLitePCL.sqlite3 Instrument(bool readOnly, DatabaseDomain domains)
        {
            using var connection = DatabaseConnections.Open(path, readOnly: readOnly, domains: domains);
            var handle = connection.Handle!;
            SQLitePCL.raw.sqlite3_trace(handle, trace, null);
            return handle;
        }
    }

    [Theory(DisplayName = "An Unregistered Notification Work Source Still Stops A Catalog Change")]
    [InlineData("notification.manual-source", "host:manual-provider")]
    [InlineData("notification.scheduled-source", "host:scheduled-provider")]
    public async Task RejectsUnregisteredWorkSource(string kind, string subject)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        using (var connection = DatabaseConnections.Open(source.Database.DatabasePath))
        using (var insert = DatabaseConnections.Command(connection, null, """
            INSERT INTO main.operations(operation_id,subject_id,request_digest,operation_kind,status,created_at)
            VALUES($0,$1,$2,$3,'completed','2026-01-01T00:00:00Z');
            """, Guid.NewGuid().ToString("D"), subject, new string('a', 64), kind))
            Assert.Equal(1, insert.ExecuteNonQuery());

        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Index, new());
        var error = await Assert.ThrowsAsync<IOException>(() => catalog.SetMaximumAsync(Guid.NewGuid(), subject, 0, 11).AsTask());
        Assert.Equal("notification_publication_inventory_unknown", error.Message);
        Assert.Equal(0, catalog.Read().Revision);
    }
}
