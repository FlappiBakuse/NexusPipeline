namespace NexusPipeline.Platform.Storage.Sqlite;

internal readonly record struct DatabaseVersion(long Runtime, long Automation, long Configuration, long Records,
    long Notifications, long Extensions, long System, long Content)
{
    internal static DatabaseVersion Read(NexusStateDatabase database, DatabaseDomain domains)
    {
        long Version(DatabaseDomain domain) => (domains & domain) == 0 ? 0 : database.DomainSequence(domain);
        return new(Version(DatabaseDomain.Runtime), Version(DatabaseDomain.Automation), Version(DatabaseDomain.Configuration),
            Version(DatabaseDomain.Records), Version(DatabaseDomain.Notifications), Version(DatabaseDomain.Extensions),
            Version(DatabaseDomain.System), Version(DatabaseDomain.Content));
    }
}
