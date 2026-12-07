using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

internal sealed record InstallerReadyRuntime(NexusStateDatabase Database, RecoveryIndex Recovery, HostSettingsSnapshot Settings);

[SupportedOSPlatform("windows")]
internal sealed class InstallerRuntimeAdmission(RuntimeInstance instance)
    : IDatabaseStartupAdmission
{
    private long _verifiedRevision;
    private HostSettingsSnapshot? _settings;

    internal InstallerReadyRuntime? Open(InstanceLease lease, string workRoot, InstallationIdentity? retained)
    {
        lease.VerifyHeld(instance);
        var output = PhysicalPathPolicy.NormalizeWithoutLinks(workRoot);
        var runtime = instance.RuntimeRoot;
        if (output == runtime || output.StartsWith(runtime + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            runtime.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw InstallationIdentityCodec.Invalid();
        var layout = new RuntimeLayout(instance);
        if (retained is not null)
        {
            if (retained.State != "retained-data" || retained.RuntimeId != instance.InstanceId ||
                PhysicalObjectIdentity.Read(runtime) != retained.RuntimeIdentity) throw InstallationIdentityCodec.Invalid();
            if (OwnedDirectoryTree.Attributes(PhysicalPathPolicy.NormalizeWithoutLinks(layout.State)) is null)
                return null;
        }
        if (!File.Exists(layout.StateReceipt))
        {
            var names = Directory.EnumerateFileSystemEntries(runtime).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
            if (!names.SequenceEqual(new[] { "instance.json", "instance.lock" })) throw new IOException("installer_runtime_unrecognized");
            return null;
        }
        var database = NexusStateDatabase.OpenExisting(instance, output, this, lease);
        var recovery = new RecoveryIndex();
        recovery.PublishVerified(0, _verifiedRevision, []);
        return new(database, recovery, _settings ?? throw InstallationIdentityCodec.Invalid());
    }

    public void Verify(DatabaseInspection inspection)
    {
        using var connection = DatabaseConnections.Open(Path.Combine(inspection.DiagnosticCopyRoot, "nexus.db"), readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var clean = DatabaseConnections.Command(connection, transaction, """
            SELECT revision FROM recovery_index_state WHERE singleton=1 AND ready=1 AND revision>=1
              AND NOT EXISTS(SELECT 1 FROM resource_isolations)
              AND NOT EXISTS(SELECT 1 FROM operation_journals WHERE phase<>'committed')
              AND NOT EXISTS(SELECT 1 FROM active_backups WHERE backup_complete=0)
              AND NOT EXISTS(SELECT 1 FROM operations WHERE operation_kind='maintenance.update' AND status='accepted');
            """);
        if (clean.ExecuteScalar() is not long revision || StartupRegistrationCoordinator.HasPending(connection, transaction))
            throw new IOException("installer_runtime_recovery_pending");
        using var configuration = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        _settings = HostSettingsRows.ReadHead(connection, transaction, configuration).Settings;
        transaction.Commit();
        _verifiedRevision = revision;
    }
}
