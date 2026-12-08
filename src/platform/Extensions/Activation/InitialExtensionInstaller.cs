using System.Text.Json;
using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
public sealed class InitialExtensionInstaller(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, RecoveryIndex recovery,
    ExtensionRuntimeLifecycle runtime)
{
    private const string Subject = "host:initial-extensions";
    private const string Receipt = "initial-extensions.json";
    private sealed record Member(string Name, string Sha256);
    private sealed record State(string Format, int Version, Guid InstanceId, string Source, bool Complete, Member[] Members);

    internal bool IsPending(string source) => Read() is { } state ? !state.Complete : Directory.Exists(source);

    public async Task InitializeAsync(string source, CancellationToken cancellation)
    {
        lease.VerifyHeld(instance);
        lease.RequireReal();
        if (!resources.UsesRecoveryIndex(recovery)) throw new IOException("initial_extensions_resources_unavailable");
        source = PhysicalPathPolicy.NormalizeWithoutLinks(source);
        var state = Read();
        if (state is { Complete: true })
        {
            Cleanup(source, state);
            return;
        }
        if (!Directory.Exists(source))
        {
            if (state is not null || RequiresSource(source)) throw new IOException("initial_extensions_source_missing");
            return;
        }
        ExtensionInstallService.Recover(instance, database, roots.ExtensionPayloadRoot);
        var selectionBytes = LocalExtensionInstaller.Read(source, "selection.json", 16384);
        using var selection = StrictJson.Parse(selectionBytes);
        var json = selection.RootElement;
        if (json.EnumerateObject().Count() != 3 || json.GetProperty("format").GetString() != "nexus.extensions.initial-selection" ||
            json.GetProperty("version").GetInt32() != 1) throw Invalid();
        var ids = json.GetProperty("extensionIds").EnumerateArray().Select(item => item.GetString()!).ToArray();
        if (ids.Length is < 1 or > 64 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) throw Invalid();
        var catalog = LocalExtensionInstaller.Verify(source, ExtensionStoreChannel.Stable, runtime, contracts);
        var entries = ids.Select(id => catalog.Entries.Single(item => item.ExtensionId == id)).ToArray();
        var members = entries.Select(entry => new Member(LocalExtensionInstaller.ArchiveName(entry), entry.ArtifactSha256))
            .Concat([new("selection.json", Digest(selectionBytes)), new("index.json", Digest(catalog.PointerBytes())),
                new("catalog.json", Digest(catalog.CatalogBytes())), new("catalog.sig.json", Digest(catalog.SignatureBytes()))])
            .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        if (!Directory.EnumerateFileSystemEntries(source).Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .SequenceEqual(members.Select(item => item.Name))) throw Invalid();
        if (state is not null && (state.Source != source || !state.Members.SequenceEqual(members))) throw Invalid();
        state = new("nexus.extensions.initialization", 1, instance.InstanceId, source, false, members);
        Save(state);
        var local = new LocalExtensionInstaller(instance, database, lease, contracts, roots, resources, runtime);
        await local.InstallAsync(source, catalog, entries, Subject, onlyUninstalled: true, deferActivation: true, cancellation)
            .ConfigureAwait(false);
        state = state with { Complete = true };
        Save(state);
        Cleanup(source, state);
    }

    private State? Read()
    {
        var path = PathGuard.Resolve(instance.RuntimeRoot, Receipt);
        if (!File.Exists(path)) return null;
        using var json = StrictJson.Parse(LocalExtensionInstaller.Read(instance.RuntimeRoot, Receipt, 65536));
        var state = json.Deserialize<State>(RuntimeDocumentFile.Json);
        if (state is not { Format: "nexus.extensions.initialization", Version: 1, Members.Length: >= 5 and <= 68 } ||
            state.InstanceId != instance.InstanceId || state.Members.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() != state.Members.Length) throw Invalid();
        return state;
    }

    private void Save(State state) => AtomicFile.Write(instance.RuntimeRoot, Receipt, RuntimeDocumentFile.Encode(state));

    private static void Cleanup(string source, State state)
    {
        if (source != state.Source || !Directory.Exists(source)) return;
        foreach (var member in state.Members)
        {
            if (member.Name != Path.GetFileName(member.Name) || !LocalExtensionEvidence.IsDigest(member.Sha256)) throw Invalid();
            var path = PathGuard.Resolve(source, member.Name);
            if (!File.Exists(path)) continue;
            using (var file = RuntimeFilePayloads.OpenSource(path))
                if (Convert.ToHexStringLower(SHA256.HashData(file)) != member.Sha256)
                    throw new IOException("initial_extensions_cleanup_changed");
            File.Delete(path);
        }
        if (!Directory.EnumerateFileSystemEntries(source).Any()) Directory.Delete(source);
    }

    private static bool RequiresSource(string source)
    {
        var directory = Path.GetDirectoryName(source)!;
        if (!File.Exists(PathGuard.Resolve(directory, "recipe.json"))) return false;
        using var recipe = StrictJson.Parse(LocalExtensionInstaller.Read(directory, "recipe.json", StrictJson.MaximumBytes));
        var root = recipe.RootElement;
        return root.GetProperty("packageKind").GetString() == "portable" &&
            root.GetProperty("bundledFiles").EnumerateArray().Any(item =>
                item.GetProperty("path").GetString()!.StartsWith("package-info/initial-extensions/", StringComparison.Ordinal));
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static IOException Invalid() => new("initial_extensions_state_invalid");
}
