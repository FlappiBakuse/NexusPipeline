using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.CSharp.RuntimeBinder;
using NexusPipeline.Platform.Windows;

namespace NexusPipeline.Platform.Networking;

internal sealed record LanCheck(string State, string? Adapter = null, string? Address = null, bool CanRepair = false,
    IReadOnlyDictionary<string, string>? Adapters = null);

[SupportedOSPlatform("windows")]
internal sealed class LanFirewall(int port, Func<bool> listening, ILocalConfirmationDialog confirmation)
{
    private const int Private = 2, Inbound = 1, Tcp = 6, Allow = 1;
    private readonly string program = Environment.ProcessPath!;
    private int running;

    internal sealed record Target(string Name, string Ip, string Subnet);
    internal sealed record Plan(Target Target, string State, bool CanRepair)
    {
        internal LanCheck Result => new(State, Target.Name, Target.Ip, CanRepair);
    }

    public async Task<LanCheck> CheckAsync(bool repair, CancellationToken cancellation)
    {
        if (!listening()) return new("inactive");
        if (Interlocked.Exchange(ref running, 1) != 0) return new("busy");
        try
        {
            var adapters = new Dictionary<string, string>(StringComparer.Ordinal);
            var plan = Inspect(null, adapters);
            if (plan is null) return new("unavailable", Adapters: adapters);
            if (!repair || !plan.CanRepair) return plan.Result with { Adapters = adapters };
            var target = plan.Target;
            var prompt = new LocalConfirmationPrompt(Guid.NewGuid(), "NexusPipeline · Windows 防火墙",
                $"{program}\n{target.Name} · {target.Ip} · TCP {port}\n" +
                $"仅允许专用网络中 {target.Subnet} 访问此 Web 端口。将更新本程序的专用网络 TCP 规则，保留公用网络和 UDP 规则。",
                "允许局域网访问");
            if (!await confirmation.ShowAsync(prompt, TimeSpan.FromSeconds(22), cancellation))
                return plan.Result with { State = "cancelled", Adapters = adapters };
            cancellation.ThrowIfCancellationRequested();
            if (!listening()) return new("inactive");
            // Never apply an approval to another adapter, subnet or rule state.
            if (Inspect(plan) != plan) return new("changed");
            adapters.Clear();
            var result = Inspect(null, adapters)?.Result ?? new("unavailable");
            return result with { Adapters = adapters };
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or NetworkInformationException
            or RuntimeBinderException or InvalidCastException or TypeLoadException)
        {
            return new("unavailable");
        }
        finally { Volatile.Write(ref running, 0); }
    }

    private Plan? Inspect(Plan? approved, Dictionary<string, string>? adapters = null)
    {
        var interfaces = NetworkAccessAddresses.Interfaces().ToArray();
        if (adapters is not null)
            foreach (var entry in interfaces.Take(32))
                adapters.TryAdd(entry.Address.Address.ToString(), entry.Network.Name);
        var item = interfaces.FirstOrDefault(i =>
            NetworkAccessAddresses.IsLanAdapter(i.Network) && i.Network.GetIPProperties().GatewayAddresses.Count > 0 &&
            i.Address.PrefixLength is >= 8 and <= 30 && IsPrivate(i.Address.Address));
        if (item.Network is null) return null;
        var target = new Target(item.Network.Name, item.Address.Address.ToString(), Subnet(item.Address));
        if (!PrivateProfile(item.Network.GetIPProperties().GetIPv4Properties().Index)) return new(target, "public", false);
        try { return InspectPolicy(target, approved); }
        catch (COMException e) when (e.HResult == unchecked((int)0x800706D9)) { return new(target, "unavailable", false); }
    }

    private Plan InspectPolicy(Target target, Plan? approved)
    {
        object policy = Create("HNetCfg.FwPolicy2");
        object rules = ((dynamic)policy).Rules;
        var matches = new List<object>();
        try
        {
            dynamic firewall = policy;
            if (!(bool)firewall.FirewallEnabled[Private]) return new(target, "disabled", false);
            if ((bool)firewall.BlockAllInboundTraffic[Private] || (int)firewall.DefaultInboundAction[Private] != 0 ||
                (int)firewall.LocalPolicyModifyState != 0) return new(target, "policy", false);
            foreach (object entry in (System.Collections.IEnumerable)rules)
            {
                dynamic rule = entry;
                if (string.Equals((string?)rule.ApplicationName, program, StringComparison.OrdinalIgnoreCase) &&
                    (int)rule.Direction == Inbound && ((int)rule.Profiles & Private) != 0 &&
                    (int)rule.Protocol is Tcp or 256 && (bool)rule.Enabled) matches.Add(entry);
                else Marshal.FinalReleaseComObject(entry);
            }
            var plan = Evaluate(target, program, port, matches, out var owned, out var block);
            if (approved == plan && plan.CanRepair) Apply(target, rules, owned, block);
            return plan;
        }
        finally
        {
            foreach (var rule in matches) Marshal.FinalReleaseComObject(rule);
            Marshal.FinalReleaseComObject(rules);
            Marshal.FinalReleaseComObject(policy);
        }
    }

    internal static bool IsPrivate(IPAddress ip) => ip.GetAddressBytes() is
        [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _];

    private static string Subnet(UnicastIPAddressInformation address)
    {
        var bytes = address.Address.GetAddressBytes();
        var mask = address.IPv4Mask.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++) bytes[i] &= mask[i];
        return new IPAddress(bytes) + "/" + address.IPv4Mask;
    }

    private static object Create(string id) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(id, throwOnError: true)!)!;

    private static bool PrivateProfile(int index)
    {
        object locator = Create("WbemScripting.SWbemLocator");
        dynamic service = ((dynamic)locator).ConnectServer(".", @"root\StandardCimv2");
        object profiles = service.ExecQuery(FormattableString.Invariant(
            $"SELECT NetworkCategory FROM MSFT_NetConnectionProfile WHERE InterfaceIndex={index}"));
        try
        {
            foreach (object profile in (System.Collections.IEnumerable)profiles)
            {
                try { return (int)((dynamic)profile).Properties_.Item("NetworkCategory").Value == 1; }
                finally { Marshal.FinalReleaseComObject(profile); }
            }
            return false;
        }
        finally
        {
            Marshal.FinalReleaseComObject(profiles);
            Marshal.FinalReleaseComObject(service);
            Marshal.FinalReleaseComObject(locator);
        }
    }

    internal static Plan Evaluate(Target target, string program, int port, List<object> matches,
        out object? owned, out object? block)
    {
        block = owned = null;
        var name = "NexusPipeline Web · " + program;
        var allowed = false;
        foreach (dynamic rule in matches)
        {
            if ((int)rule.Action == Allow)
            {
                if ((string)rule.Name != name || (int)rule.Profiles != Private || (int)rule.Protocol != Tcp || owned is not null)
                    return new(target, "manual", false);
                owned = rule;
                allowed = (string)rule.LocalPorts == port.ToString(CultureInfo.InvariantCulture) &&
                    ((string)rule.LocalAddresses).Split('/')[0] == target.Ip && (string)rule.RemoteAddresses == target.Subnet;
                continue;
            }
            // Only the Windows-generated whole-program denial can be narrowed automatically.
            if (block is not null || (int)rule.Protocol != Tcp || (string)rule.Name != "NexusPipeline.Host" ||
                (string)rule.Description != "NexusPipeline.Host" || (int)rule.Profiles is not (2 or 6) ||
                (string)rule.LocalPorts != "*" || (string)rule.RemotePorts != "*" ||
                (string)rule.LocalAddresses != "*" || (string)rule.RemoteAddresses != "*" ||
                (string)rule.InterfaceTypes != "All" || rule.Interfaces is not null ||
                !string.IsNullOrEmpty((string?)rule.Grouping) || !string.IsNullOrEmpty((string?)rule.ServiceName))
                return new(target, "manual", false);
            block = rule;
        }
        if (block is null && allowed) return new(target, "allowed", false);
        return new Plan(target, block is null ? "missing" : "blocked",
            string.Equals(Path.GetFileName(program), "NexusPipeline.exe", StringComparison.OrdinalIgnoreCase));
    }

    internal static void Configure(object entry, Target target, string program, int port, bool create)
    {
        dynamic rule = entry;
        if (create)
        {
            rule.Name = "NexusPipeline Web · " + program;
            rule.ApplicationName = program;
            rule.Direction = Inbound;
            rule.Protocol = Tcp;
            rule.Profiles = Private;
            rule.Action = Allow;
        }
        else rule.Enabled = false;
        rule.LocalPorts = port.ToString(CultureInfo.InvariantCulture);
        rule.LocalAddresses = target.Ip;
        rule.RemoteAddresses = target.Subnet;
        rule.Interfaces = new object[] { target.Name };
        rule.Enabled = true;
    }

    internal static void NarrowBlock(object block)
    {
        dynamic deny = block;
        if ((int)deny.Profiles == Private) deny.Enabled = false;
        else deny.Profiles = (int)deny.Profiles & ~Private;
    }

    private void Apply(Target target, object rules, object? owned, object? block)
    {
        object entry = owned ?? Create("HNetCfg.FWRule");
        try
        {
            Configure(entry, target, program, port, owned is null);
            if (owned is null) ((dynamic)rules).Add(entry);
            // Install the bounded allow first. Never remove by name: UDP can share the same name.
            if (block is not null) NarrowBlock(block);
        }
        finally { if (owned is null) Marshal.FinalReleaseComObject(entry); }
    }
}
