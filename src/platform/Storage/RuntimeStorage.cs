using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Settings;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class RuntimeStorage
{
    internal static NexusStateDatabase Initialize(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        var layout = new RuntimeLayout(instance);
        WindowsSecretDirectory.Initialize(instance);
        layout.CreateUserDirectories();
        var state = lease.OpenState();
        try { new Secrets.SecretBindingManifest(instance).Reconcile(state, (file, code) => state.RecordStorageDiagnostic(file, code)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        { state.RecordStorageDiagnostic("secrets/bindings.json", "secret_binding_manifest_unverified"); }
        using var config = new RuntimeConfigStore(instance, watch: false);
        config.Initialize();
        state.Profiles.Reconcile(state, (file, _) => state.RecordStorageDiagnostic(file, "configuration_profile_recovery_unverified"));
        Extensions.ExtensionAssetRecovery.Reconcile(instance, state);
        using (var connection = state.Open()) state.ExtensionAssets.Recover(connection);
        if (state.StorageDiagnostics.Count == 0 && config.Read().Diagnostics.Count == 0)
            Secrets.SecretPayloadFiles.CollectStartupCandidates(instance, lease);
        return state;
    }
}
