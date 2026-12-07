using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Composition;

internal sealed class RuntimeStateDatabaseHooks : IStateDatabaseHooks
{
    private readonly RuntimeInstance _instance;
    internal ProfileSnapshotService Profiles { get; }
    internal ExtensionAssetFiles ExtensionAssets { get; }
    internal AutomationConfigStore AutomationConfig { get; }
    internal ConfigurationCleanupInbox ConfigurationCleanup { get; } = new();
    internal AttemptReadRegistry? AttemptReads { get; set; }

    internal RuntimeStateDatabaseHooks(RuntimeInstance instance)
    {
        _instance = instance;
        Profiles = new(instance);
        ExtensionAssets = new(instance.RuntimeRoot);
        AutomationConfig = new(instance, new RuntimeConfigStore(instance, watch: false, beforeCapture: null), Profiles);
    }

    public void Initialize(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (OperatingSystem.IsWindows()) CredentialIdentity.Initialize(_instance);
        HostSettingsRows.Insert(connection, transaction, new(0, HostSettings.Default));
        HostSettingsRows.Execute(connection, transaction, "INSERT INTO settings_current(singleton,revision) VALUES(1,0);");
        HostSettingsRows.Execute(connection, transaction, "INSERT INTO startup_registration_current(singleton) VALUES(1);");
    }

    public void Commit(SqliteConnection connection, SqliteTransaction transaction, bool durable, Action commit) =>
        Profiles.Commit(connection, transaction, () => RuntimeConfigStore.Commit(transaction, commit));

    public void PublishCommitted(SqliteConnection connection, SqliteTransaction transaction) =>
        ExtensionAssets.PublishCommitted(connection, transaction);

    public void DiscardUncommitted(SqliteTransaction transaction)
    {
        RuntimeConfigStore.Discard(transaction);
        try { Profiles.DiscardUncommitted(transaction); }
        finally { ExtensionAssets.DiscardUncommitted(transaction); }
    }

    public bool TracksRow(string table) => ConfigurationCleanupInbox.Tracks(table);

    public void RecordRows(IReadOnlyDictionary<string, HashSet<long>> rows) => ConfigurationCleanup.Record(rows);
}

internal static class RuntimeStateDatabaseServices
{
    extension(NexusStateDatabase state)
    {
        private RuntimeStateDatabaseHooks Runtime => (RuntimeStateDatabaseHooks)state.Hooks;
        internal ProfileSnapshotService Profiles => state.Runtime.Profiles;
        internal ExtensionAssetFiles ExtensionAssets => state.Runtime.ExtensionAssets;
        internal AutomationConfigStore AutomationConfig => state.Runtime.AutomationConfig;
        internal ConfigurationCleanupInbox ConfigurationCleanup => state.Runtime.ConfigurationCleanup;
        internal AttemptReadRegistry? AttemptReads { get => state.Runtime.AttemptReads; set => state.Runtime.AttemptReads = value; }
    }
}
