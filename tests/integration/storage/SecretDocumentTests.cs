using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Extensions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class SecretDocumentTests
{
    private const string Extension = "fixture-plugin";
    private const string Document = "tasks";

    [Fact]
    public void ImageLinksCommitAsOneOwnedSet()
    {
        using var fixture = new ExtensionCatalogFixture();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aDXsAAAAASUVORK5CYII=");
        var info = ExtensionImageBytes.Inspect("image/png", png);
        var payload = new ExtensionDocumentRows.Payload(Json(1));
        DocumentCommit Save(string owner, long revision, string[] ids, bool insert = false)
        {
            var identity = ExtensionDocumentRows.Identity(Guid.NewGuid(), "editor", owner, Document, revision, payload.Sha256);
            return fixture.Database.Write((db, tx) => ExtensionImageRows.Write(db, tx, identity, owner, Document, revision,
                payload, ids, insert ? (info, png) : null), durable: true);
        }
        Assert.True(Save(Extension, 0, [info.Id], true).IsNew);
        Assert.Throws<IOException>(() => Save("other-plugin", 0, [info.Id]));
        Assert.Throws<IOException>(() => Save(Extension, 1, [info.Id, new string('a', 64)]));
        Assert.True(Save(Extension, 1, [info.Id]).IsNew);
        Assert.True(Save(Extension, 2, []).IsNew);
        Assert.Throws<IOException>(() => Save(Extension, 3, [info.Id]));
    }

    [Fact]
    public void DocumentIdentityAndReplayUseTheCommittedBytes()
    {
        using var fixture = new ExtensionCatalogFixture();
        var bytes = Json(1);
        var content = new ExtensionDocumentRows.Payload(bytes);
        var operation = Guid.NewGuid();
        var identity = ExtensionDocumentRows.Identity(operation, "editor", Extension, Document, 0, content.Sha256);
        DocumentCommit Save() => fixture.Database.Write((db, tx) =>
            ExtensionDocumentRows.Write(db, tx, identity, Extension, Document, 0, content), durable: true);
        var first = Save();
        Assert.Equal(ExpectedCommit(operation, 1, bytes), first);
        Assert.False(Save().IsNew);
        Assert.ThrowsAny<JsonException>(() => new ExtensionDocumentRows.Payload("{"u8.ToArray()));
        AssertDocument(fixture, Document, 1, bytes);
    }

    [Fact]
    public async Task IsolatesSameNamedFieldsAndRollsBackFailedDocumentCommit()
    {
        using var fixture = new ExtensionCatalogFixture();
        var service = new SecretDocumentService(fixture.Instance, fixture.Database, fixture.Lease, fixture.Resources, new(), null, null);
        var subjects = new[] { Guid.NewGuid(), Guid.NewGuid() };
        using var alpha = new SecretValue("alpha-fixture");
        using var beta = new SecretValue("beta-fixture");
        const string field = "credential";
        var edits = new[] { new SecretDocumentEdit(subjects[0], field, 0, SecretDisposition.Set, alpha),
            new SecretDocumentEdit(subjects[1], field, 0, SecretDisposition.Set, beta) };
        var operation = Guid.NewGuid();
        using (var connection = fixture.Database.Open())
        using (var command = DatabaseConnections.Command(connection, null,
            "CREATE TRIGGER fail_document BEFORE INSERT ON extension_documents BEGIN SELECT RAISE(ABORT,'fixture_failure'); END;"))
            command.ExecuteNonQuery();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => service.WriteAsync(operation, "editor", Extension, Document,
            0, Json(1), edits, () => { }, default, null, null).AsTask());
        var store = new SecretFieldStore(fixture.Instance, fixture.Database, null);
        AssertUnconfigured(store, edits, 0);
        Assert.Null(ReadDocument(fixture, Document));
        Assert.Null(service.ReadCommit(operation, Extension, "editor"));
        using (var connection = fixture.Database.Open())
        using (var command = DatabaseConnections.Command(connection, null, "DROP TRIGGER fail_document;")) command.ExecuteNonQuery();
        await service.WriteAsync(operation, "editor", Extension, Document, 0, Json(1), edits, () => { }, default, null, null);
        using var first = await store.ReadAsync(new(Extension, subjects[0], field), default);
        using var second = await store.ReadAsync(new(Extension, subjects[1], field), default);
        first.Use(chars => Assert.True(chars.SequenceEqual("alpha-fixture")));
        second.Use(chars => Assert.True(chars.SequenceEqual("beta-fixture")));

        var key = new SecretFieldKey(Extension, subjects[0], field);
        var before = await store.GetStateAsync(key, default);
        var previousPath = Path.Combine(fixture.Instance.RuntimeRoot, "secrets", $"{before.SecretId!.Value:D}.dpapi");
        var observed = false;
        var rotating = new SecretDocumentService(fixture.Instance, fixture.Database, fixture.Lease, fixture.Resources, new(),
            new ObservePreparedSecret(() =>
            {
                Assert.True(File.Exists(previousPath));
                Assert.Equal(before, store.GetStateAsync(key, default).GetAwaiter().GetResult());
                AssertDocument(fixture, Document, 1, Json(1));
                observed = true;
            }), null);
        using var rotated = new SecretValue("rotated-fixture");
        var result = await rotating.WriteAsync(Guid.NewGuid(), "editor", Extension, Document, 1, Json(2),
            [new(subjects[0], field, 1, SecretDisposition.Set, rotated)], () => { }, default, null, null);
        Assert.Equal(2, result.Revision);
        Assert.True(observed);
        Assert.False(File.Exists(previousPath));
        AssertDocument(fixture, Document, 2, Json(2));
        using var current = await store.ReadAsync(key, default);
        current.Use(chars => Assert.True(chars.SequenceEqual("rotated-fixture")));
    }

    private static byte[] Json(int revision) => JsonSerializer.SerializeToUtf8Bytes(new { formatVersion = 1, revision, tasks = Array.Empty<object>() });
    internal static DocumentCommit ExpectedCommit(Guid operation, long revision, byte[] json) =>
        new(operation, revision, Convert.ToHexStringLower(SHA256.HashData(json)), true);

    internal static ExtensionDocument? ReadDocument(ExtensionCatalogFixture fixture, string name)
    {
        using var connection = DatabaseConnections.Open(fixture.Database.DatabasePath, readOnly: true, allowPooling: true);
        return ExtensionDocumentRows.Read(connection, null, Extension, name);
    }

    internal static void AssertDocument(ExtensionCatalogFixture fixture, string name, long revision, byte[] json)
    {
        var document = ReadDocument(fixture, name);
        Assert.NotNull(document);
        Assert.Equal(revision, document.Revision);
        Assert.Equal(json, document.Json.ToArray());
    }

    internal static SecretDocumentReceipt? ReadPublication(ExtensionCatalogFixture fixture, Guid operation)
    {
        using var connection = DatabaseConnections.Open(fixture.Database.DatabasePath, readOnly: true, allowPooling: true);
        return SecretDocumentRows.Find(connection, null, operation);
    }

    private static Dictionary<string, SecretFieldStatus> AssertSecrets(SecretFieldStore fields, SecretDocumentEdit[] edits, long revision, string prefix)
    {
        var states = new Dictionary<string, SecretFieldStatus>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            var key = new SecretFieldKey(Extension, edit.SubjectId, edit.Field);
            var state = fields.GetStateAsync(key, default).GetAwaiter().GetResult();
            Assert.Equal(revision, state.Revision);
            Assert.True(state.IsConfigured && state.IsReadable);
            var versioned = fields.ReadVersionedAsync(key, default).GetAwaiter().GetResult();
            using var value = Assert.IsType<SecretValue>(versioned.Content);
            Assert.Equal(revision, versioned.Revision);
            Assert.Equal(state.SecretId, versioned.SecretId);
            var expected = prefix + "-" + edit.Field;
            value.Use(text => Assert.True(text.SequenceEqual(expected)));
            states.Add(edit.Field, state);
        }
        return states;
    }

    private static void AssertUnconfigured(SecretFieldStore fields, SecretDocumentEdit[] edits, long revision)
    {
        foreach (var edit in edits)
            Assert.Equal(new SecretFieldStatus(revision, null, false, false),
                fields.GetStateAsync(new(Extension, edit.SubjectId, edit.Field), default).GetAwaiter().GetResult());
    }

    internal sealed class ObservePreparedSecret(Action check) : ISecretPreparationObserver
    {
        public void Reached(SecretPreparationPoint point, Guid journalId)
        {
            if (point == SecretPreparationPoint.CiphertextFlushed) check();
        }
    }
    private sealed class Edits : IDisposable
    {
        internal SecretDocumentEdit[] Values { get; }
        internal Edits(Guid subject, long revision, string prefix) => Values = new[] { "cn", "os", "skland", "skport", "kuro", "tajiduo" }
            .Select(field => new SecretDocumentEdit(subject, field, revision, SecretDisposition.Set, new SecretValue(prefix + "-" + field))).ToArray();
        public void Dispose() { foreach (var edit in Values) edit.Value?.Dispose(); }
    }
}
