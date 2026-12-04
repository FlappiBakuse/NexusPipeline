using System.Collections.Immutable;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Storage.Automation;

internal static class AutomationPolicyCodec
{
    internal static AutomationBindingOverrides Read(AutomationBindingPolicyOverrides? value) => value is null ? new() : new()
    {
        General = new(value.General.SyncEnabled, value.General.Enabled, checked((int)value.General.RunDays),
            checked((int)value.General.MaximumSuccessfulRunsPerDay)),
        Notification = new(value.Notification.SyncEnabled, value.Notification.NotifyEnabled,
            value.Notification.NotificationTaskIds.Select(Guid.Parse).ToImmutableArray()),
        Advanced = new(value.Advanced.SyncEnabled, Hook(value.Advanced.PreHook), Hook(value.Advanced.PostHook),
            value.Advanced.PreOnceAfterSuccess, value.Advanced.PostFinalOnly)
    };

    internal static AutomationBindingPolicyOverrides Write(AutomationBindingOverrides value) => new()
    {
        General = new() { SyncEnabled = value.General.SyncEnabled, Enabled = value.General.IsEnabled,
            RunDays = value.General.RunDays, MaximumSuccessfulRunsPerDay = value.General.MaximumSuccessfulRunsPerDay },
        Notification = new() { SyncEnabled = value.Notification.SyncEnabled, NotifyEnabled = value.Notification.NotifyEnabled,
            NotificationTaskIds = value.Notification.NotificationTaskIds.Select(id => id.ToString("D")).ToArray() },
        Advanced = new() { SyncEnabled = value.Advanced.SyncEnabled, PreHook = Hook(value.Advanced.PreHook),
            PostHook = Hook(value.Advanced.PostHook), PreOnceAfterSuccess = value.Advanced.PreOnceAfterSuccess,
            PostFinalOnly = value.Advanced.PostFinalOnly }
    };

    internal static AutomationRelationsBinding Resolve(AutomationRelationsUser user, AutomationRelationsBinding raw)
    {
        var effective = AutomationBindingPolicy.Resolve(Read(user.BindingOverrides), AutomationBundleCodec.Binding(raw));
        return raw with
        {
            Enabled = effective.IsEnabled, RunDays = effective.RunDays,
            MaximumSuccessfulRunsPerDay = effective.MaximumSuccessfulRunsPerDay,
            NotifyEnabled = effective.NotifyEnabled,
            NotificationTaskIds = effective.NotificationTaskIds.Select(id => id.ToString("D")).ToArray(),
            PreHook = Hook(effective.PreHook), PostHook = Hook(effective.PostHook),
            PreOnceAfterSuccess = effective.PreOnceAfterSuccess, PostFinalOnly = effective.PostFinalOnly
        };
    }

    private static AutomationHook? Hook(AutomationRelationsHook? value) => value is null ? null :
        new(new(Guid.Parse(value.Executable.RootId), value.Executable.Relative), value.Arguments.ToImmutableArray());
    private static AutomationRelationsHook? Hook(AutomationHook? value) => value is null ? null :
        new() { Executable = new() { RootId = value.Executable.RootId.ToString("D"), Relative = value.Executable.RelativePath }, Arguments = value.Arguments };
}
