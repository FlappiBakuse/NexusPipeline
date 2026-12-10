using System.Net;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Emulation;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Settings;

internal sealed partial class DebugSimulationData
{
    internal static EmulatorDiscoveryView DiscoverEmulators(RuntimeInstance instance, DebugSessionState session, AutomationCatalog catalog)
    {
        var vendors = Enum.GetValues<EmulatorVendor>();
        if (session.ActiveProfile == DebugProfile.Empty)
            return new("unavailable", catalog.Revision, vendors.Select(vendor =>
                new EmulatorVendorInventory(EmulatorCatalogPolicy.Vendor(vendor), [], [])).ToArray());

        var groups = catalog.EmulatorGroups.ToDictionary(group => group.Id, group => group.Vendor);
        var candidates = catalog.EmulatorInstances.Select(item => Observe(groups[item.GroupId], item.DisplayName, item.Identification)).ToList();
        var heavy = session.ActiveProfile == DebugProfile.Heavy;
        if (heavy) AddMumu("8", "MuMu 9");
        else
        {
            AddMumu("0", "MuMu 1");
            AddMumu("1", "MuMu 2");
        }

        return new("partial", catalog.Revision, vendors.Select(vendor =>
        {
            var key = EmulatorCatalogPolicy.Vendor(vendor);
            return new EmulatorVendorInventory(key, candidates.Where(candidate => candidate.Vendor == key)
                .DistinctBy(candidate => EmulatorCatalogPolicy.RegistrationKey(candidate.Identification)).ToArray(),
                vendor == EmulatorVendor.BlueStacks ? [new(key, null, "emulator_endpoint_unavailable")] : []);
        }).ToArray());

        void AddMumu(string selector, string name)
        {
            var key = $"{session.ActiveProfile}/{session.Seed}/mumu/{selector}";
            candidates.Add(Observe(EmulatorVendor.Mumu, name, new("debug-simulator", "mumu", ScriptRoot(instance),
                selector, Digest(key), Digest(key + "/generation"))));
        }
    }

    private static DiscoveredEmulatorView Observe(EmulatorVendor vendor, string name, EmulatorIdentification identity)
    {
        var online = vendor is EmulatorVendor.LdPlayer or EmulatorVendor.Adb || vendor == EmulatorVendor.Mumu && identity.NativeSelector == "0";
        var port = identity.Endpoint is { } endpoint ? IPEndPoint.Parse(endpoint).Port : vendor switch
        {
            EmulatorVendor.Mumu when online => 16384,
            EmulatorVendor.LdPlayer => 5555,
            _ => (int?)null
        };
        if (identity.Endpoint is null && port.HasValue && identity.ExtensionId == "debug-simulator")
            identity = identity with { Endpoint = $"127.0.0.1:{port.Value}" };
        return new(EmulatorCatalogPolicy.Vendor(vendor), name, identity, online ? "online" : "stopped", port);
    }
}
