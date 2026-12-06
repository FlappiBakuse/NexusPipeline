using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.Host.Control.Automation;

[SupportedOSPlatform("windows")]
internal sealed class AutomationUseCases(AutomationDefinitionService definitions, AutomationBundleCodec bundles)
{
    internal byte[]? ReadScriptIcon(AuthenticatedControlRequest request, Guid id)
    {
        request.Require(ControlCapability.AutomationRead);
        var catalog = definitions.Read();
        var script = catalog.Scripts.SingleOrDefault(item => item.Id == id && item.Kind == AutomationKind.Generic)
            ?? throw new ControlRequestException(404, "automation_script_not_found");
        var root = catalog.Roots.Single(item => item.Id == script.Executable.RootId);
        var bytes = ExecutableIcon.Read(root.Path, script.Executable.RelativePath);
        request.Require(ControlCapability.AutomationRead);
        return bytes;
    }

    internal object Read(AuthenticatedControlRequest request)
    {
        request.Require(ControlCapability.AutomationRead);
        var saved = definitions.Read();
        var bundle = new EncodedControlJson(bundles.Encode(saved, DateTimeOffset.UtcNow, default, null));
        request.Require(ControlCapability.AutomationRead);
        return new
        {
            catalogRevision = saved.Revision, bundle,
            roots = saved.Roots.Select(item => new { item.Id, item.Revision, item.Path }).ToArray(),
            emulatorGroups = saved.EmulatorGroups.Select(item => new { item.Id, item.Revision, vendor = EmulatorCatalogPolicy.Vendor(item.Vendor),
                item.DisplayName, item.Remark, item.Order }),
            emulatorInstances = saved.EmulatorInstances,
            revisions = saved.Roots.Select(item => new { kind = "root", item.Id, item.Revision })
                .Concat(saved.Scripts.Select(item => new { kind = "script", item.Id, item.Revision }))
                .Concat(saved.Users.Select(item => new { kind = "user", item.Id, item.Revision }))
                .Concat(saved.Bindings.Select(item => new { kind = "binding", item.Id, item.Revision }))
                .Concat(saved.Queues.Select(item => new { kind = "queue", item.Id, item.Revision }))
                .Concat(saved.Schedules.Select(item => new { kind = "schedule", item.Id, item.Revision }))
                .Concat(saved.EmulatorGroups.Select(item => new { kind = "emulatorGroup", item.Id, item.Revision }))
                .Concat(saved.EmulatorInstances.Select(item => new { kind = "emulatorInstance", item.Id, item.Revision })).ToArray()
        };
    }

    internal object Resolve(AuthenticatedControlRequest request, string kind, string value)
    {
        request.Require(ControlCapability.AutomationRead);
        if (value.Length is < 1 or > 256 || value.Any(char.IsControl)) throw new ControlRequestException(400, "automation_name_invalid");
        var saved = definitions.Read();
        IEnumerable<(Guid Id, long Revision, string? Name)> entries = kind switch
        {
            "root" => saved.Roots.Select(item => (item.Id, item.Revision, (string?)item.Name)),
            "script" => saved.Scripts.Select(item => (item.Id, item.Revision, (string?)item.Name)),
            "user" => saved.Users.Select(item => (item.Id, item.Revision, (string?)item.Name)),
            "queue" => saved.Queues.Select(item => (item.Id, item.Revision, (string?)item.Name)),
            "binding" => saved.Bindings.Select(item => (item.Id, item.Revision, (string?)null)),
            "emulatorGroup" => saved.EmulatorGroups.Select(item => (item.Id, item.Revision, (string?)item.DisplayName)),
            "emulatorInstance" => saved.EmulatorInstances.Select(item => (item.Id, item.Revision, (string?)item.DisplayName)),
            "schedule" => saved.Schedules.Select(item => (item.Id, item.Revision, (string?)null)),
            _ => throw new ControlRequestException(400, "automation_kind_invalid")
        };
        var matches = Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value
            ? entries.Where(item => item.Id == id).Take(2).ToArray()
            : entries.Where(item => item.Name is not null && item.Name.Equals(value, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) throw new ControlRequestException(matches.Length == 0 ? 404 : 409,
            matches.Length == 0 ? "automation_not_found" : "automation_name_ambiguous");
        return new { kind, matches[0].Id, matches[0].Revision, catalogRevision = saved.Revision };
    }

    internal object BindingEffective(AuthenticatedControlRequest request, Guid bindingId)
    {
        request.Require(ControlCapability.AutomationRead);
        if (bindingId == Guid.Empty) throw new ControlRequestException(400, "automation_binding_invalid");
        var saved = definitions.Read();
        var raw = saved.Bindings.SingleOrDefault(item => item.Id == bindingId)
            ?? throw new ControlRequestException(404, "automation_binding_not_found");
        var user = saved.Users.SingleOrDefault(item => item.Id == raw.UserId)
            ?? throw new IOException("automation_binding_user_missing");
        var effective = AutomationBindingPolicy.Resolve(user, raw);
        var general = user.BindingOverrides.General.SyncEnabled ? "user" : "binding";
        var notification = user.BindingOverrides.Notification.SyncEnabled ? "user" : "binding";
        var advanced = user.BindingOverrides.Advanced.SyncEnabled ? "user" : "binding";
        request.Require(ControlCapability.AutomationRead);
        return new { catalogRevision = saved.Revision, bindingId, userId = raw.UserId, raw, effective,
            sources = new { isEnabled = general, runDays = general, maximumSuccessfulRunsPerDay = general,
                notifyEnabled = notification, notificationTaskIds = notification, preHook = advanced,
                postHook = advanced, preOnceAfterSuccess = advanced, postFinalOnly = advanced } };
    }

    internal object Schedules(AuthenticatedControlRequest request)
    {
        request.Require(ControlCapability.SchedulingRead);
        var saved = definitions.Read();
        return new { catalogRevision = saved.Revision, schedules = saved.Schedules };
    }

    internal object Change(AuthenticatedControlRequest request, AutomationControlChange command,
        IReadOnlyList<Guid>? candidateIds, BindingDrafts? drafts)
    {
        request.Require(ControlCapability.AutomationWrite);
        if (!command.Changes.Removed.IsEmpty) request.Require(ControlCapability.AutomationDelete);
        if (candidateIds is not null) request.Require(ControlCapability.ConfigurationEdit);
        var identity = candidateIds is null ? AutomationDefinitionStore.Identity(command.OperationId, request.SubjectId, command.Changes)
            : AutomationDefinitionStore.DraftIdentity(command.OperationId, request.SubjectId, command.Changes, candidateIds);
        var prior = definitions.ReadAccepted(identity, command.Changes, candidateIds);
        if (prior is not null) return Result(prior);
        RequireLocalDeclarations(request, command.Changes, definitions.ReadDeclarations);
        request.Require(ControlCapability.AutomationWrite);
        if (candidateIds is not null && drafts!.Claims(candidateIds, identity.SubjectId)
                .Contains(new ResourceClaim("secrets:fields", ResourceClaimMode.Mutation)))
            request.Require(ControlCapability.SecretWrite);
        var result = definitions.Change(identity, command.Changes, DateTimeOffset.UtcNow, candidateIds, drafts);
        return Result(result);
    }

    internal object Reorder(AuthenticatedControlRequest request, AutomationControlReorder command)
    {
        request.Require(ControlCapability.AutomationWrite);
        return Result(definitions.Reorder(command.OperationId, request.SubjectId, command.Reorder, DateTimeOffset.UtcNow,
            () => request.Require(ControlCapability.AutomationWrite)));
    }

    internal static void RequireLocalDeclarations(AuthenticatedControlRequest request, AutomationChanges changes,
        Func<Guid[], Guid[], AutomationDeclarations> read)
    {
        if (request.Origin == ControlOrigin.Local) return;
        if (!changes.EmulatorInstances.IsEmpty || !changes.MergeEmulators.IsEmpty)
            request.Require(ControlCapability.AutomationDeclare);
        var queues = changes.Queues.Where(item => item.CompletionAction != AutomationCompletionAction.None).ToArray();
        var removedScripts = changes.Removed.Where(item => item.Kind == AutomationDefinitionKind.Script).Select(item => item.Id).ToArray();
        if (queues.Length == 0 && changes.Scripts.IsEmpty && removedScripts.Length == 0) return;
        var current = read(queues.Select(item => item.Id).Distinct().ToArray(),
            changes.Scripts.Select(item => item.Id).Concat(removedScripts).Distinct().ToArray());
        foreach (var queue in queues)
            if (!current.QueueActions.TryGetValue(queue.Id, out var previous) || previous != queue.CompletionAction)
                request.Require(ControlCapability.CompletionLocal);
        foreach (var script in changes.Scripts)
        {
            var previous = current.ScriptResources.GetValueOrDefault(script.Id, []);
            if (!SameAccess(previous, script.AdapterResources)) request.Require(ControlCapability.AutomationDeclare);
        }
        foreach (var removed in removedScripts)
            if (current.ScriptResources.TryGetValue(removed, out var resources) && !resources.IsEmpty)
                request.Require(ControlCapability.AutomationDeclare);
    }

    private static bool SameAccess(ImmutableArray<AutomationAdapterResource> before, ImmutableArray<AutomationAdapterResource> after)
    {
        if (before.Length != after.Length) return false;
        var previous = before.ToDictionary(item => item.ResourceId, StringComparer.Ordinal);
        foreach (var resource in after)
        {
            if (!previous.TryGetValue(resource.ResourceId, out var old) || old.Syntax != resource.Syntax ||
                !SameAccess(old.Access, resource.Access)) return false;
        }
        return true;
    }

    private static bool SameAccess(ConfigurationDocumentAccess before, ConfigurationDocumentAccess after) =>
        SameGrants(before.Read, after.Read) && SameGrants(before.Write, after.Write) &&
        before.Protected.Length == after.Protected.Length &&
        before.Protected.Zip(after.Protected).All(pair => SameSelector(pair.First, pair.Second));

    private static bool SameGrants(ImmutableArray<ConfigurationAccessGrant> before, ImmutableArray<ConfigurationAccessGrant> after) =>
        before.Length == after.Length && before.Zip(after).All(pair =>
            pair.First.Descendants == pair.Second.Descendants && SameSelector(pair.First.Selector, pair.Second.Selector));

    private static bool SameSelector(ConfigurationSelector before, ConfigurationSelector after) =>
        before.Steps.AsSpan().SequenceEqual(after.Steps.AsSpan());

    private static object Result(AutomationChangeResult value) => new { value.OperationId, value.CatalogRevision, value.IsNew };
}
