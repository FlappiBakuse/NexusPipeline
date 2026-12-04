namespace NexusPipeline.Platform.Storage.Sqlite;

[Flags]
internal enum DatabaseDomain
{
    Runtime = 1, Automation = 2, Configuration = 4, Records = 8,
    Notifications = 16, Extensions = 32, System = 64, Content = 128, All = 255
}

internal static class DatabaseLayout
{
    internal static readonly DatabaseDomain[] Domains = [DatabaseDomain.Runtime, DatabaseDomain.Automation,
        DatabaseDomain.Configuration, DatabaseDomain.Records, DatabaseDomain.Notifications,
        DatabaseDomain.Extensions, DatabaseDomain.System, DatabaseDomain.Content];

    internal const string FileName = "nexus.db";

    internal static string RuntimePath(RuntimeInstance instance) => RuntimePath(instance.RuntimeRoot);
    internal static string RuntimePath(string runtimeRoot) => Path.Combine(runtimeRoot, "state", FileName);

    internal static void RequireInstance(NexusStateDatabase database, RuntimeInstance instance)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, RuntimePath(instance)))
            throw new IOException("database_instance_unbound");
    }
}
