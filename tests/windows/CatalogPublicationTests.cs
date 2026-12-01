using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class CatalogPublicationTests
{
    [Theory(DisplayName = "The Final Catalog And All Five Credential References Have One Sql Commit Or No Result")]
    [InlineData("last-field")]
    [InlineData("final-outcome")]
    [InlineData("field-membership")]
    public void CommitsCatalogAtomically(string fault)
    {
        using var runtime = SecretTestRuntime.Create();
        using var access = NotificationPlanAccess.Open(runtime.Instance, new(), runtime.Database.DatabasePath);
        using (var reader = DatabaseConnections.Open(runtime.Database.DatabasePath, readOnly: true, domains: NotificationPublicationInventory.Domains))
        using (var transaction = DatabaseConnections.BeginRead(reader))
        {
            access.ProtectActive(reader, transaction);
            transaction.Commit();
        }
        var draft = new NotificationPlanDraft(access);
        access.Draft = draft;
        var publication = PrepareClear(runtime);
        draft.Seal();
        var last = publication.Document.Secrets[^1].OperationId.ToString("D");
        var sql = fault switch
        {
            "last-field" => $"CREATE TRIGGER system.notification_fault BEFORE INSERT ON secret_mutations WHEN NEW.operation_id='{last}' BEGIN SELECT RAISE(ABORT,'notification_fault'); END;",
            "field-membership" => $"CREATE TRIGGER notifications.notification_fault AFTER INSERT ON notification_publication_fields WHEN NEW.child_operation_id='{last}' BEGIN DELETE FROM notification_publication_fields WHERE child_operation_id=NEW.child_operation_id; END;",
            _ => "CREATE TRIGGER notifications.notification_fault BEFORE INSERT ON notification_publication_outcomes BEGIN SELECT RAISE(ABORT,'notification_fault'); END;"
        };
        using (var connection = DatabaseConnections.Open(runtime.Database.DatabasePath, domains: DatabaseDomain.Runtime | DatabaseDomain.Configuration | DatabaseDomain.Records | DatabaseDomain.Notifications | DatabaseDomain.Extensions | DatabaseDomain.System | DatabaseDomain.Content))
        using (var command = connection.CreateCommand()) { command.CommandText = sql; command.ExecuteNonQuery(); }
        if (fault == "field-membership")
            Assert.Equal("notification_publication_field_membership_unbound", Assert.Throws<IOException>(() => Commit(runtime, publication, draft)).Message);
        else Assert.Throws<SqliteException>(() => Commit(runtime, publication, draft));
        using (var connection = DatabaseConnections.Open(runtime.Database.DatabasePath, readOnly: true, domains: DatabaseDomain.Runtime | DatabaseDomain.Configuration | DatabaseDomain.Records | DatabaseDomain.Notifications | DatabaseDomain.Extensions | DatabaseDomain.System | DatabaseDomain.Content))
        {
            Assert.Null(NotificationCatalogRows.ReadCurrent(connection, null));
            foreach (var table in new[] { "notification_publications", "notification_publication_fields",
                         "notification_publication_outcomes", "notification_task_ids", "secret_fields", "secret_mutations", "operations" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT count(*) FROM " + table + ";";
                Assert.Equal(0L, (long)command.ExecuteScalar()!);
            }
        }
        using (var connection = DatabaseConnections.Open(runtime.Database.DatabasePath, domains: DatabaseDomain.Runtime | DatabaseDomain.Configuration | DatabaseDomain.Records | DatabaseDomain.Notifications | DatabaseDomain.Extensions | DatabaseDomain.System | DatabaseDomain.Content))
        using (var command = connection.CreateCommand()) { command.CommandText = "DROP TRIGGER " + (fault == "last-field" ? "system" : "notifications") + ".notification_fault;"; command.ExecuteNonQuery(); }
        Commit(runtime, publication, draft);
        using (var connection = DatabaseConnections.Open(runtime.Database.DatabasePath, readOnly: true, domains: DatabaseDomain.Runtime | DatabaseDomain.Configuration | DatabaseDomain.Records | DatabaseDomain.Notifications | DatabaseDomain.Extensions | DatabaseDomain.System | DatabaseDomain.Content))
        {
            var replay = NotificationCatalogRows.Lookup(connection, null, NotificationPublicationCodec.Identity(publication.Document))
                ?? throw new IOException("notification_replay_missing");
            Assert.Equal("completed", replay.Status);
            Assert.Equal(publication.After.Reference, NotificationCatalogRows.ReadCurrent(connection, null)!.Reference);
            foreach (var item in publication.Document.Secrets)
            {
                var key = SecretFieldKey.NotificationTask(runtime.Instance.InstanceId, publication.Document.Request.TaskId!.Value, item.Field);
                Assert.Equal(new SecretFieldReference(1, null), SecretFieldRows.ReadField(connection, null, key));
                NotificationCatalogRows.RequireFieldProvenance(connection, null, runtime.Instance.InstanceId, key.SubjectId, key.Field, item.After);
            }
        }
    }

    [Fact(DisplayName = "Ninety Nine Maximum Templates Use Separate Immutable Task Definitions Within The Metadata Limit")]
    public void BoundsMaximumTemplates()
    {
        using var runtime = SecretTestRuntime.Create();
        var configuration = NotificationChannelConfiguration.Default with { WebhookTemplate = new string('x', 65536) };
        var catalog = new NotificationTaskCatalog(99, 99, Enumerable.Range(0, 99).Select(index =>
            new NotificationTaskDefinition(Guid.NewGuid(), 1, $"task-{index}", "", NotificationTaskKind.Webhook, true, configuration))
            .ToImmutableArray());
        var taskPlans = catalog.Tasks.Select(task => Record(new NotificationTaskDocument("nexus.notification.task", 1,
            runtime.Instance.InstanceId, task))).ToArray();
        var catalogPlan = Record(new NotificationCatalogDocument("nexus.notification.catalog", 1, runtime.Instance.InstanceId,
            catalog.Revision, catalog.MaximumTasks, catalog.Tasks.Zip(taskPlans).Select(pair =>
                new NotificationCatalogEntry(pair.First.Id, pair.First.Revision, pair.Second.Reference)).ToImmutableArray()));
        foreach (var group in taskPlans.Append(catalogPlan).Chunk(NotificationPlanSegment.MaximumMembers)) Seed(runtime, group);
        var snapshot = new NotificationCatalogCodec(runtime.Instance, new()).Read(catalogPlan.Reference);
        Assert.True(snapshot.Reference.SizeBytes < StrictJson.MaximumBytes);
        Assert.All(snapshot.Document.Tasks, entry => Assert.True(entry.Definition.SizeBytes < StrictJson.MaximumBytes));
        Assert.True(snapshot.Document.Tasks.Sum(entry => entry.Definition.SizeBytes) > StrictJson.MaximumBytes);
        Assert.Equal(catalog.Revision, snapshot.Catalog.Revision);
        Assert.Equal(catalog.MaximumTasks, snapshot.Catalog.MaximumTasks);
        Assert.Equal(catalog.Tasks.ToArray(), snapshot.Catalog.Tasks.ToArray());
        Assert.Equal(99, snapshot.Catalog.Tasks.Length);
        Assert.All(snapshot.Catalog.Tasks, task => Assert.Equal(configuration, task.Configuration));
    }

    [Theory(DisplayName = "Saved Catalog Metadata Does Not Accept Unknown Or Missing Members")]
    [InlineData("unknown")]
    [InlineData("missing")]
    public void RejectsUnknownMetadata(string damage)
    {
        using var runtime = SecretTestRuntime.Create();
        var codec = new NotificationCatalogCodec(runtime.Instance, new());
        var text = Encoding.UTF8.GetString(NotificationCatalogCodec.EmptyPlan(runtime.Instance.InstanceId).Bytes.Span);
        text = damage == "unknown" ? text.Replace("{", "{\"unknown\":0,", StringComparison.Ordinal)
            : text.Replace("\"maximumTasks\":10,", "", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(text);
        var record = new NotificationPlanRecord(NotificationPlanSegment.ReferenceFor(bytes), bytes);
        Seed(runtime, [record]);
        Assert.Throws<JsonException>(() => codec.Read(record.Reference));
    }

    private static NotificationPublicationSnapshot PrepareClear(SecretTestRuntime runtime)
    {
        using var blobs = BlobReadScope.Hold(runtime.Instance);
        var codec = new NotificationCatalogCodec(runtime.Instance, new());
        var before = codec.Persist(NotificationTaskCatalog.Empty);
        var operationId = Guid.NewGuid();
        var request = new NotificationCatalogRequest(NotificationCatalogChange.Save, 0, Guid.NewGuid(), 0,
            new("task", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default), [], null);
        var after = codec.Persist(NotificationPublicationCodec.Apply(before.Catalog, request));
        var fields = Enum.GetValues<NotificationSecretField>().Select(field => new NotificationSecretChange(field,
            NotificationPublicationCodec.ChildOperation(operationId, field), SecretDisposition.Clear,
            new(0, null), new(1, null), false, null, null, null)).ToImmutableArray();
        var document = new NotificationPublicationDocument("nexus.notification.publication", 1, runtime.Instance.InstanceId,
            operationId, "local:fixture", NotificationPublicationCodec.Digest(runtime.Instance.InstanceId, "local:fixture", request, fields),
            request, before.Reference, after.Reference, fields);
        return new NotificationPublicationCodec(runtime.Instance, new()).Persist(document, before, after, blobs);
    }

    private static NotificationPlanRecord Record<T>(T document)
    {
        var bytes = NotificationCatalogCodec.Encode(document);
        return new(NotificationPlanSegment.ReferenceFor(bytes), bytes);
    }

    private static void Seed(SecretTestRuntime runtime, NotificationPlanRecord[] records)
    {
        using var segment = new NotificationPlanSegmentStore(runtime.Instance, new()).PersistAndHold(records, out var reference);
        runtime.Database.Write((connection, transaction) =>
        {
            NotificationPlanRows.AddSegment(connection, transaction, reference, segment.Members);
            return true;
        });
    }

    private static void Commit(SecretTestRuntime runtime, NotificationPublicationSnapshot publication, NotificationPlanDraft draft)
    {
        runtime.Database.Write((connection, transaction) =>
        {
            Assert.True(NotificationCatalogRows.AcceptInside(connection, transaction, publication, DateTimeOffset.UtcNow));
            draft.Register(connection, transaction);
            foreach (var field in publication.Document.Secrets)
            {
                var key = SecretFieldKey.NotificationTask(runtime.Instance.InstanceId, publication.Document.Request.TaskId!.Value, field.Field);
                var operation = SecretFieldStore.Identity(field.OperationId, key, field.Before.Revision, field.Disposition);
                _ = OperationRows.Accept(connection, transaction, operation, DateTimeOffset.UtcNow);
                SecretFieldStore.WriteResult(connection, transaction, field.OperationId, key, field.After, null, false, null);
            }
            NotificationCatalogRows.CommitCatalogInside(connection, transaction, publication);
            return true;
        });
    }
}
