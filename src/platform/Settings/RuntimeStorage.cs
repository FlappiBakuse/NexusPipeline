using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Runtime.CompilerServices;

namespace NexusPipeline.Platform.Settings;

internal sealed class RuntimeConfigValidationException(IReadOnlyList<RuntimeConfigDiagnostic> diagnostics)
    : IOException("config_validation_failed")
{
    internal IReadOnlyList<RuntimeConfigDiagnostic> Diagnostics { get; } = diagnostics;
}

internal static class DatabaseConfiguration
{
    private static readonly ConditionalWeakTable<SQLitePCL.sqlite3, RuntimeConfigStore> Stores = new();

    internal static RuntimeConfigStore Open(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var handle = DatabaseConnections.RequireHandle(connection);
        return Stores.GetValue(handle, _ => Bind(connection, transaction, handle));
    }

    private static RuntimeConfigStore Bind(SqliteConnection connection, SqliteTransaction? transaction, SQLitePCL.sqlite3 handle)
    {
        var path = PhysicalPathPolicy.NormalizeSyntax(SQLitePCL.raw.sqlite3_db_filename(handle, "main").utf8_to_string()
            ?? throw new IOException("config_database_unbound"));
        var root = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path)!)!;
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT instance_id FROM state_identity WHERE singleton=1;");
        var id = Guid.Parse(command.ExecuteScalar() as string ?? throw new IOException("config_database_unbound"));
        return new(new(id, root, default), watch: false, beforeCapture: null);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class RuntimeStorage
{
    internal static NexusStateDatabase Initialize(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        var layout = new RuntimeLayout(instance);
        WindowsSecretDirectory.Initialize(instance);
        layout.CreateUserDirectories(lease.IsSimulation ? Path.Combine(instance.RuntimeRoot, "debug-backup", "desktop-profile") : null);
        var state = lease.OpenState();
        using var config = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        config.Initialize();
        state.Profiles.Reconcile(state, (file, _) => state.RecordStorageDiagnostic(file, "configuration_profile_recovery_unverified", null));
        Extensions.ExtensionAssetRecovery.Reconcile(instance, state);
        using (var connection = state.Open()) state.ExtensionAssets.Recover(connection);
        return state;
    }
}

public sealed record StartupPresentation(DesktopPreferences Desktop, HostLocale Locale, string Theme)
{
    public static StartupPresentation Read(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        using var config = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        var snapshot = config.Read(true);
        var settings = snapshot.Settings ?? HostSettings.Default;
        var preferences = snapshot.Files.TryGetValue("interface.json", out var appearance)
            ? InterfacePreferences.ParseValues(appearance, instance.InstanceId) : null;
        var locale = preferences is { Revision: > 0 }
            ? preferences.Values.Locale == "en-US" ? HostLocale.EnUs : HostLocale.ZhCn : settings.Locale;
        return new(settings.Desktop, locale, preferences?.Values.Theme ?? InterfacePreferences.DefaultTheme);
    }
}
