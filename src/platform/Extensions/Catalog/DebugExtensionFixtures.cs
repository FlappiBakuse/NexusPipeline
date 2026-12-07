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
        using (var installed = DatabaseConnections.Command(connection, transaction, "SELECT count(*) FROM archived.extensions;"))
            if ((long)installed.ExecuteScalar()! == 0) return;
        using (var query = DatabaseConnections.Command(connection, transaction, """
            PRAGMA defer_foreign_keys=ON;
            INSERT INTO main.operations SELECT o.* FROM archived.operations o
              WHERE o.operation_id IN (SELECT first_operation_id FROM archived.extension_catalog_acceptances UNION
                SELECT operation_id FROM archived.extensions);
            INSERT INTO main.extension_catalog_acceptances SELECT * FROM archived.extension_catalog_acceptances;
            INSERT INTO main.extensions SELECT * FROM archived.extensions;
            """)) query.ExecuteNonQuery();
        transaction.Commit();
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
        database.Write((connection, transaction) =>
        {
            if (assets.Count != 0)
            {
                var operation = Guid.NewGuid();
                DatabaseConnections.Execute(connection, transaction, "INSERT INTO operations(operation_id,subject_id,request_digest,operation_kind,status,created_at,initial_journal_id) VALUES($0,$1,$2,'extension.document.write','completed',$3,NULL);",
                    operation, "debug:fixture:" + id, ExtensionDocumentRows.Digest(operation.ToByteArray()), DateTimeOffset.UtcNow.ToString("O"));
                foreach (var asset in assets.Values.DistinctBy(item => item.Info.Id))
                {
                    var info = asset.Info;
                    DatabaseConnections.Execute(connection, transaction, "INSERT INTO extension_images VALUES($0,$1,$2,$3,$4,$5,$6,$7);",
                        id, info.Id, info.ContentType, info.SizeBytes, operation, info.Width, info.Height, asset.Bytes);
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
                _ = ExtensionDocumentRows.Write(connection, transaction, identity, id, document.Name, 0, bytes, digest);
                ExtensionImageRows.SetLinks(connection, transaction, id, document.Name, links);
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
