using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.Platform.Automation;

internal static class AutomationRoutingDocument
{
    internal static readonly JsonSerializerOptions DefinitionsJson = new(RuntimeDocumentFile.Json)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RemoveRoutingFields } }
    };

    internal static ImmutableArray<NotificationConfigRoute> Routes(AutomationCatalog catalog) =>
        catalog.Users.Where(user => user.BindingOverrides.Notification is
            { SyncEnabled: true } or { NotifyEnabled: false } or { NotificationTaskIds.IsEmpty: false }).Select(user =>
        {
            var route = user.BindingOverrides.Notification;
            return new NotificationConfigRoute(NotificationRouteOwner.Account, user.Id, route.NotifyEnabled, route.SyncEnabled, route.NotificationTaskIds);
        }).Concat(catalog.Bindings.Where(binding => !binding.NotifyEnabled || !binding.NotificationTaskIds.IsEmpty).Select(binding =>
            new NotificationConfigRoute(NotificationRouteOwner.Binding, binding.Id, binding.NotifyEnabled, null, binding.NotificationTaskIds)))
        .Concat(catalog.Queues.Where(queue => queue.NotifyEnabled || !queue.NotificationTaskIds.IsEmpty).Select(queue =>
            new NotificationConfigRoute(NotificationRouteOwner.Queue, queue.Id, queue.NotifyEnabled, null, queue.NotificationTaskIds)))
        .OrderBy(route => route.Owner).ThenBy(route => route.SourceId).ToImmutableArray();

    internal static AutomationCatalog Apply(AutomationCatalog catalog, NotificationConfigDocument notifications)
    {
        var routes = notifications.Routes.ToDictionary(route => (route.Owner, route.SourceId));
        var users = catalog.Users.Select(user => routes.Remove((NotificationRouteOwner.Account, user.Id), out var route)
            ? user with { BindingOverrides = user.BindingOverrides with
                { Notification = new(route.SyncEnabled!.Value, route.Enabled, route.TaskIds) } } : user).ToImmutableArray();
        var bindings = catalog.Bindings.Select(binding => routes.Remove((NotificationRouteOwner.Binding, binding.Id), out var route)
            ? binding with { NotifyEnabled = route.Enabled, NotificationTaskIds = route.TaskIds } : binding).ToImmutableArray();
        var queues = catalog.Queues.Select(queue => routes.Remove((NotificationRouteOwner.Queue, queue.Id), out var route)
            ? queue with { NotifyEnabled = route.Enabled, NotificationTaskIds = route.TaskIds } : queue).ToImmutableArray();
        if (routes.Count != 0) throw new JsonException("notification_route_source_missing");
        return catalog with { Users = users, Bindings = bindings, Queues = queues };
    }

    internal static bool SameRoutes(ImmutableArray<NotificationConfigRoute> left, ImmutableArray<NotificationConfigRoute> right) =>
        left.Length == right.Length && left.Zip(right).All(item => item.First.Owner == item.Second.Owner &&
            item.First.SourceId == item.Second.SourceId && item.First.Enabled == item.Second.Enabled &&
            item.First.SyncEnabled == item.Second.SyncEnabled && item.First.TaskIds.SequenceEqual(item.Second.TaskIds));

    private static void RemoveRoutingFields(JsonTypeInfo type)
    {
        if (type.Type == typeof(AutomationBinding) || type.Type == typeof(AutomationQueue))
        {
            Remove("notifyEnabled");
            Remove("notificationTaskIds");
        }
        if (type.Type == typeof(AutomationBindingOverrides)) Remove("notification");

        void Remove(string name) => type.Properties.Remove(type.Properties.Single(property => property.Name == name));
    }
}
