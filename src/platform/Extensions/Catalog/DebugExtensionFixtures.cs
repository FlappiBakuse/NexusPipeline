using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

internal static class DebugExtensionFixtures
{
    internal static bool MayActivate(string id) => id is "game-checkin" or "game-activities" or "custom-wallpaper";

    private sealed record Fixture(string Format, int Version, string ExtensionId, Document[] Documents, Image[] Images);
    private sealed record Document(string Name, JsonElement Content);
    private sealed record Image(string AssetId, string ContentType, string File);

    internal static void ProjectInstallations(RuntimeInstance instance, NexusStateDatabase database, string archiveDatabase)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: false, allowPooling: false);
        var source = new Uri(archiveDatabase).AbsoluteUri + "?mode=ro&immutable=1";
        using (var attach = DatabaseConnections.Command(connection, null, "ATTACH DATABASE $0 AS archived;", source)) attach.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction();
        using (var installed = DatabaseConnections.Command(connection, transaction, "SELECT count(*) FROM archived.extension_installations;"))
            if ((long)installed.ExecuteScalar()! == 0) return;
        using (var query = DatabaseConnections.Command(connection, transaction, """
            PRAGMA defer_foreign_keys=ON;
            INSERT INTO main.operations SELECT o.* FROM archived.operations o
              WHERE o.operation_id IN (SELECT first_operation_id FROM archived.extension_catalog_acceptances UNION
                SELECT operation_id FROM archived.operation_journals WHERE journal_id IN
                  (SELECT journal_id FROM archived.extension_installation_revisions));
            INSERT INTO main.operation_journals SELECT j.* FROM archived.operation_journals j
              JOIN archived.extension_installation_revisions e USING(journal_id);
            INSERT INTO main.extension_catalog_acceptances SELECT * FROM archived.extension_catalog_acceptances;
            INSERT INTO main.extension_catalog_heads SELECT * FROM archived.extension_catalog_heads;
            INSERT INTO main.extension_installation_revisions SELECT * FROM archived.extension_installation_revisions;
            INSERT INTO main.extension_installations SELECT * FROM archived.extension_installations;
            """)) query.ExecuteNonQuery();
        foreach (var table in new[] { "journal_resources", "journal_resource_claims", "journal_effect_gates", "file_effects",
            "operation_state_versions", "journal_writers", "journal_writer_jobs", "journal_writer_job_roots", "journal_writer_job_closures" })
        {
            using var rows = DatabaseConnections.Command(connection, transaction,
                $"INSERT INTO main.{table} SELECT a.* FROM archived.{table} a JOIN main.operation_journals j USING(journal_id);");
            rows.ExecuteNonQuery();
        }
        CopyInstallationResources(connection, transaction, instance, archiveDatabase);
        transaction.Commit();
    }

    private static void CopyInstallationResources(SqliteConnection connection, SqliteTransaction transaction,
        RuntimeInstance instance, string archiveDatabase)
    {
        var references = new Queue<string>();
        var settings = new HashSet<long>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using (var command = DatabaseConnections.Command(connection, transaction, "SELECT plan_path FROM main.operation_journals;"))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) references.Enqueue(rows.GetString(0));
        using (var command = DatabaseConnections.Command(connection, transaction, "SELECT document_json FROM main.operation_state_versions;"))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) ReadReferences((byte[])rows.GetValue(0));

        string archiveRoot = Path.GetDirectoryName(Path.GetDirectoryName(archiveDatabase)!)!;
        while (references.TryDequeue(out var reference))
        {
            if (!seen.Add(reference)) continue;
            var bytes = Payload(reference);
            if (bytes is not null) ReadReferences(bytes);
        }
        foreach (var revision in settings.Where(revision => revision != 0))
        {
            DatabaseConnections.Execute(connection, transaction,
                "INSERT INTO main.settings_snapshots SELECT * FROM archived.settings_snapshots WHERE revision=$0;", revision);
            DatabaseConnections.Execute(connection, transaction,
                "INSERT INTO main.settings_extensions SELECT * FROM archived.settings_extensions WHERE revision=$0;", revision);
        }

        byte[]? Payload(string reference)
        {
            using var lookup = DatabaseConnections.Command(connection, transaction,
                "SELECT bytes FROM archived.runtime_payloads WHERE reference=$0;", reference);
            if (lookup.ExecuteScalar() is byte[] bytes)
            {
                DatabaseConnections.Execute(connection, transaction,
                    "INSERT INTO main.runtime_payloads SELECT * FROM archived.runtime_payloads WHERE reference=$0;", reference);
                return bytes;
            }
            if (reference.Split('/') is not ["blobs", "content", var file] || !RuntimeFileNames.IsLeaf(file)) return null;
            var archivePath = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(archiveRoot, "temp", "payload-files", file));
            if (!File.Exists(archivePath)) return null;
            var directory = RuntimeFilePayloads.DirectoryFor(instance);
            Directory.CreateDirectory(directory);
            File.Copy(archivePath, PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(directory, file)));
            DatabaseConnections.Execute(connection, transaction,
                "INSERT INTO main.file_payload_catalog SELECT * FROM archived.file_payload_catalog WHERE relative_path=$0;", reference);
            return null;
        }

        void ReadReferences(byte[] bytes)
        {
            if (bytes.Length == 0 || bytes[0] is not ((byte)'{' or (byte)'[')) return;
            using var json = JsonDocument.Parse(bytes);
            Visit(json.RootElement);
        }

        void Visit(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in item.EnumerateObject())
                {
                    if (field.Name is "settingsRevision" or "settingsAfterRevision" &&
                        field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt64(out var revision)) settings.Add(revision);
                    Visit(field.Value);
                }
            }
            else if (item.ValueKind == JsonValueKind.Array)
                foreach (var member in item.EnumerateArray()) Visit(member);
            else if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value &&
                (value.StartsWith("blobs/plans/", StringComparison.Ordinal) || value.StartsWith("blobs/content/", StringComparison.Ordinal)))
                references.Enqueue(value);
        }
    }

    internal static void Load(RuntimeInstance instance, NexusStateDatabase database, DebugProfile profile)
    {
#if NEXUS_FAST_BUILD
        var development = FastExtensionPayloads.ForApplication(PhysicalPathPolicy.RuntimeApplicationDirectory(), new ContractReader());
        var fixture = profile == DebugProfile.Heavy ? "heavy.json" : "light.json";
        foreach (var (id, payload) in development)
        {
            if (!MayActivate(id) || !payload.Contains("debug-fixtures/" + fixture)) continue;
            using var held = payload.Hold();
            LoadFixture(database, id, Path.Combine(payload.Evidence.TargetPath, "debug-fixtures"), profile);
        }
#endif
        foreach (var id in ExtensionInstalledRows.ReadIds(database, installedOnly: true))
        {
#if NEXUS_FAST_BUILD
            if (development.ContainsKey(id)) continue;
#endif
            var root = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(instance.RuntimeRoot, "extensions", id, "debug-fixtures"));
            LoadFixture(database, id, root, profile);
        }
    }

    internal static void LoadFixture(NexusStateDatabase database, string id, string root, DebugProfile profile)
    {
        var file = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, profile == DebugProfile.Heavy ? "heavy.json" : "light.json"));
        if (!File.Exists(file)) return;
        using var json = StrictJson.Parse(ReadBounded(file, StrictJson.MaximumBytes));
        var fixture = json.Deserialize<Fixture>(RuntimeDocumentFile.Json);
        if (fixture is not { Format: "nexus.extension.debug-fixtures", Version: 1, Documents.Length: <= 64, Images.Length: <= 32 } ||
            fixture.ExtensionId != id || fixture.Documents.Any(item => item is null) || fixture.Images.Any(item => item is null))
            throw Invalid();
        Publish(database, root, fixture);
    }

    private static void Publish(NexusStateDatabase database, string root, Fixture fixture)
    {
        var id = fixture.ExtensionId;
        var assets = fixture.Images.ToDictionary(image => image.AssetId, image => ReadImage(root, image), StringComparer.Ordinal);
        var files = database.ExtensionAssets;
        database.Write((connection, transaction) =>
        {
            if (assets.Count != 0)
            {
                var operation = Guid.NewGuid();
                DatabaseConnections.Execute(connection, transaction, "INSERT INTO operations VALUES($0,$1,$2,'extension.document.write','completed',$3,NULL);",
                    operation, "debug:fixture:" + id, ExtensionDocumentRows.Digest(operation.ToByteArray()), DateTimeOffset.UtcNow.ToString("O"));
                foreach (var asset in assets.Values.DistinctBy(item => item.Info.Id))
                {
                    var info = asset.Info;
                    files.Stage(connection, transaction, operation, ExtensionAssetFiles.Image(id, info.Id, info.ContentType), null, info.Id, asset.Bytes);
                    DatabaseConnections.Execute(connection, transaction, "INSERT INTO extension_images VALUES($0,$1,$2,$3,$4,$5,$6);",
                        id, info.Id, info.ContentType, info.SizeBytes, operation, info.Width, info.Height);
                }
            }
            foreach (var document in fixture.Documents)
            {
                var links = new HashSet<string>(StringComparer.Ordinal);
                using var buffer = new MemoryStream();
                using (var writer = new Utf8JsonWriter(buffer)) Transform(document.Content, writer, assets, links);
                var bytes = buffer.ToArray();
                var digest = ExtensionDocumentRows.Digest(bytes);
                var identity = ExtensionDocumentRows.Identity(Guid.NewGuid(), "debug:fixture:" + id, id, document.Name, 0, digest);
                _ = ExtensionDocumentRows.Write(connection, transaction, identity, id, document.Name, 0, bytes, digest, files);
                files.StageImageLinks(connection, transaction, identity.OperationId, id, document.Name, links.ToArray());
                foreach (var link in links)
                    DatabaseConnections.Execute(connection, transaction, "INSERT INTO extension_image_references VALUES($0,$1,$2);", id, document.Name, link);
            }
            return 0;
        }, durable: false);
    }

    private static (ExtensionImageInfo Info, byte[] Bytes) ReadImage(string root, Image image)
    {
        if (image.AssetId is not { Length: > 0 and <= 128 } || image.File?.Split('/') is not ["images", var name] ||
            !RuntimeFileNames.IsLeaf(name)) throw Invalid();
        var bytes = ReadBounded(PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, "images", name)), 8388608);
        return (ExtensionImageBytes.Inspect(image.ContentType, bytes), bytes);
    }

    private static void Transform(JsonElement item, Utf8JsonWriter writer,
        Dictionary<string, (ExtensionImageInfo Info, byte[] Bytes)> assets, HashSet<string> links)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var member in item.EnumerateObject())
            {
                writer.WritePropertyName(member.Name);
                Transform(member.Value, writer, assets, links);
            }
            writer.WriteEndObject();
        }
        else if (item.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var member in item.EnumerateArray()) Transform(member, writer, assets, links);
            writer.WriteEndArray();
        }
        else if (item.ValueKind == JsonValueKind.String && assets.TryGetValue(item.GetString()!, out var image))
        {
            links.Add(image.Info.Id);
            writer.WriteStringValue(image.Info.Id);
        }
        else item.WriteTo(writer);
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > maximum) throw Invalid();
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static IOException Invalid() => new("debug_extension_fixture_invalid");
}
