using NexusPipeline.Platform.Storage.Settings;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Host.Lifecycle;

internal sealed class StorageAdmission(RuntimeConfigStore config, NexusStateDatabase state)
{
    internal bool AllowsAutomation() => AllowsAutomation(config.Read(refresh: false));
    internal bool AllowsNotifications() => AllowsNotifications(config.Read(refresh: false));

    internal object Read(bool localActions = false)
    {
        var snapshot = config.Read();
        var recovery = state.Recovery;
        var diagnostics = snapshot.Diagnostics.Concat(state.StorageDiagnostics).ToArray();
        return new
        {
            mode = recovery.RequiresConfirmation ? "recovery" : diagnostics.Length > 0 ? "repair" : "ready",
            configurationRevision = snapshot.Revision,
            localActions,
            diagnostics,
            database = new { recovery.Reason, PreservedDatabase = localActions ? recovery.PreservedDatabase : null,
                recovery.RequiresConfirmation, recovery.AcknowledgedAt },
            automaticScheduling = AllowsAutomation(snapshot),
            automaticNotifications = AllowsNotifications(snapshot)
        };
    }

    private bool AllowsAutomation(RuntimeConfigSnapshot snapshot) =>
        !state.Recovery.RequiresConfirmation && !state.HistoryRebuildPending &&
        snapshot.Diagnostics.All(issue => issue.FileName is "interface.json" or "notifications.json");

    private bool AllowsNotifications(RuntimeConfigSnapshot snapshot) =>
        !state.Recovery.RequiresConfirmation && !state.HistoryRebuildPending && !snapshot.SettingsInvalid &&
        !state.StorageDiagnostics.Any(issue => issue.Code == "secret_binding_manifest_unverified") &&
        snapshot.Diagnostics.All(issue => issue.FileName != "notifications.json");
}
