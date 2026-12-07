using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal static class ProjectInputStates
{
    internal static ProjectInputState[] Read(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, string provider, Guid binding)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT operation_id FROM main.extension_documents WHERE extension_id=$provider AND name=$name;";
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$name", ProjectChoicePublication.Name(binding));
        var store = new SecretFieldStore(instance, database, null);
        if (command.ExecuteScalar() is not string operation)
        {
            using var published = connection.CreateCommand();
            published.CommandText = """
                SELECT f.field FROM main.secrets f WHERE f.owner_kind='extension' AND f.owner_id=$provider AND f.subject_id=$binding
                AND EXISTS (SELECT 1 FROM main.operations o WHERE o.operation_kind=$kind AND o.status='completed'
                AND o.subject_id='extension/' || f.owner_id || '/' || f.subject_id || '/' || f.field) ORDER BY f.field;
                """;
            published.Parameters.AddWithValue("$provider", provider);
            published.Parameters.AddWithValue("$binding", binding.ToString("D"));
            published.Parameters.AddWithValue("$kind", DraftProjectSecrets.PublicationKind);
            using var reader = published.ExecuteReader();
            var states = new List<ProjectInputState>();
            while (reader.Read()) states.Add(Read(reader.GetString(0)));
            return states.ToArray();
        }
        var source = SecretDocumentRows.Find(connection, null, Guid.ParseExact(operation, "D")) ?? throw new IOException("project_secret_state_unbound");
        if (source.ProjectChoice?.Change.Address != ProjectChoiceStore.Address(binding) || source.ExtensionId != provider ||
            source.Name != ProjectChoicePublication.Name(binding))
            throw new IOException("project_secret_state_unbound");
        _ = SecretDocumentRows.ReadCommit(connection, null, source);
        return source.Secrets.Select(input =>
        {
            if (input.SubjectId != binding) throw new IOException("project_secret_state_unbound");
            return Read(input.Field);
        }).ToArray();
        ProjectInputState Read(string name)
        {
            var state = store.GetStateAsync(new(provider, binding, name), default).GetAwaiter().GetResult();
            return new(name, state.Revision, state.IsConfigured, state.IsReadable);
        }
    }
}
