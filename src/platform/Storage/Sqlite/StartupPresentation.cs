using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Storage.Settings;

namespace NexusPipeline.Platform.Storage.Sqlite;

public sealed record StartupPresentation(DesktopPreferences Desktop, HostLocale Locale, string Theme)
{
    public static StartupPresentation Read(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        using var config = new RuntimeConfigStore(instance, watch: false);
        var snapshot = config.Read();
        var settings = snapshot.Settings ?? HostSettings.Default;
        var preferences = snapshot.Files.TryGetValue("interface.json", out var appearance)
            ? InterfacePreferences.ParseValues(appearance, instance.InstanceId) : null;
        var locale = preferences is { Revision: > 0 }
            ? preferences.Values.Locale == "en-US" ? HostLocale.EnUs : HostLocale.ZhCn : settings.Locale;
        return new(settings.Desktop, locale, preferences?.Values.Theme ?? InterfacePreferences.DefaultTheme);
    }
}
