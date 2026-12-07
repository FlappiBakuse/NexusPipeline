using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Settings;

internal static class DebugSimulationExtensions
{
    internal const string ReadOnly = "debug_simulation_readonly";
    private const int RunningSpecialistReserve = 4;

    private sealed record Sample(bool Enabled, string? Reason);

    internal static bool ProjectsStates(DebugProfile? profile) => profile is DebugProfile.Light or DebugProfile.Heavy;

    internal static string[] ReadAvailable(RuntimeInstance instance, NexusStateDatabase database, DebugProfile profile)
    {
        var contracts = new ContractReader();
        var roots = new PayloadApplyRoots(PhysicalPathPolicy.RuntimeApplicationDirectory(),
            Path.Combine(instance.RuntimeRoot, "extensions"));
        var evidence = new ExtensionInstalledEvidence(instance, database, contracts, roots);
        var specialized = new List<string>();
#if NEXUS_FAST_BUILD
        var development = FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts);
        foreach (var (id, payload) in development)
            if (IsSpecialized(payload.Manifest.Kind, payload.Manifest.Capabilities)) specialized.Add(id);
#endif
        foreach (var id in ExtensionInstalledRows.ReadIds(database, installedOnly: true))
        {
#if NEXUS_FAST_BUILD
            if (development.ContainsKey(id)) continue;
#endif
            var saved = evidence.ReadCurrent(id) ?? throw new IOException("extension_runtime_installation_missing");
            var manifest = ExtensionDetailsReader.ReadArchivedListing(instance, saved, contracts);
            if (IsSpecialized(manifest.Kind, manifest.Capabilities)) specialized.Add(id);
        }
        var ordered = OrderSpecialized(specialized);
        var samples = SelectSamples(profile, ordered);
        return ordered.Where(id => !samples.ContainsKey(id)).ToArray();
    }

    internal static IReadOnlyList<ExtensionRuntimeState> Project(DebugProfile? profile, IReadOnlyList<ExtensionRuntimeState> states)
    {
        if (!ProjectsStates(profile)) return states;
        var installed = states.Where(item => item.IsInstalled).ToArray();
        var specialized = OrderSpecialized(installed.Where(item => IsSpecialized(item.Kind, item.Capabilities))
            .Select(item => item.ExtensionId));
        var ids = specialized.ToHashSet(StringComparer.Ordinal);
        var samples = SelectSamples(profile, specialized);
        var unofficialCount = Math.Min(2, (installed.Length - 1) / 2);
        var unofficial = installed.Select(item => item.ExtensionId)
            .Where(id => !ids.Contains(id) && !DebugExtensionFixtures.MayActivate(id))
            .Order(StringComparer.Ordinal).Concat(specialized.Skip(RunningSpecialistReserve))
            .TakeLast(unofficialCount).ToHashSet(StringComparer.Ordinal);
        return Array.AsReadOnly(states.Select(item =>
        {
            if (!item.IsInstalled) return item;
            var id = item.ExtensionId;
            if (samples.TryGetValue(id, out var sample))
                return item with { DesiredEnabled = sample.Enabled, UnavailableReason = sample.Reason, IsUnofficial = unofficial.Contains(id) };
            var enabled = ids.Contains(id) || item.DesiredEnabled;
            return item with
            {
                DesiredEnabled = enabled,
                UnavailableReason = enabled && item.ActivationId is null ? ReadOnly : null,
                IsUnofficial = unofficial.Contains(id)
            };
        }).ToArray());
    }

    private static bool IsSpecialized(string? kind, IReadOnlyList<string> capabilities) =>
        kind == "data-specialized" || (capabilities.Contains("task.adapt") && capabilities.Contains("execution.drive"));

    private static string[] OrderSpecialized(IEnumerable<string> ids) => ids.OrderBy(DebugGameProfiles.Priority)
        .ThenBy(id => id, StringComparer.Ordinal).ToArray();

    private static Dictionary<string, Sample> SelectSamples(DebugProfile? profile, string[] ordered)
    {
        // Preserve four running specialists when present, including any installed core specialists.
        var surplus = ordered.AsSpan(Math.Min(RunningSpecialistReserve, ordered.Length));
        var samples = new Dictionary<string, Sample>(StringComparer.Ordinal);
        if (surplus.Length > 0) samples.Add(surplus[0], new(false, null));
        if (surplus.Length > 1) samples.Add(surplus[1], new(true, "extension_startup_activation_failed"));
        if (profile == DebugProfile.Heavy && surplus.Length > 2)
            samples.Add(surplus[2], new(true, "extension_files_changed"));
        var secondDisabled = profile == DebugProfile.Heavy ? 3 : 2;
        if (surplus.Length > secondDisabled && samples.Count + 1 <= (ordered.Length - 1) / 2)
            samples.Add(surplus[secondDisabled], new(false, null));
        return samples;
    }
}
