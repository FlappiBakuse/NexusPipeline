using System.Text.Json;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Storage;
using static NexusPipeline.Platform.Serialization.ControlRequestJson;

namespace NexusPipeline.Platform.Serialization;

public sealed class AutomationBundleReader(ContractReader reader)
{
    public AutomationBundle Read(ReadOnlyMemory<byte> bytes)
    {
        var bundle = reader.Read<AutomationBundle>(bytes);
        Require(bundle.Format == "nexus.automation.bundle" && bundle.Version == 1 &&
            IsUuid(bundle.BundleId) && StrictJson.ReadUtc(bundle.CreatedAt, out _) &&
            bundle.ExportKind is "definitions" or "scriptTemplate");
        Require(Rows(bundle.Roots, 128) && Rows(bundle.Scripts, 4096) && Rows(bundle.Users, 4096) &&
            Rows(bundle.Bindings, 4096) && Rows(bundle.Queues, 4096) && Rows(bundle.Schedules, 4096) &&
            Rows(bundle.EmulatorGroups, 4096) && Rows(bundle.EmulatorInstances, 4096) && Rows(bundle.Attachments, 256));
        if (bundle.ExportKind == "scriptTemplate")
            Require(bundle.Scripts.Count == 1 && bundle.Scripts[0].Kind == "generic" && bundle.Users.Count == 0 &&
                bundle.Bindings.Count == 0 && bundle.Queues.Count == 0 && bundle.Schedules.Count == 0);
        Require(bundle.Roots.All(root => Text(root.Name, 1, 120) && root.Kind is "script" or "external"));
        ValidateAttachments(bundle.Attachments);
        var roots = UniqueIds(bundle.Roots.Select(item => item.Id));
        var emulatorGroups = UniqueIds(bundle.EmulatorGroups.Select(item => item.Id));
        var emulatorInstances = UniqueIds(bundle.EmulatorInstances.Select(item => item.Id));
        foreach (var instance in bundle.EmulatorInstances) RequireReference(emulatorGroups, instance.GroupId);
        var scripts = UniqueIds(bundle.Scripts.Select(item => item.Id));
        var users = UniqueIds(bundle.Users.Select(item => item.Id));
        var bindings = UniqueIds(bundle.Bindings.Select(item => item.Id));
        var queues = UniqueIds(bundle.Queues.Select(item => item.Id));
        _ = UniqueIds(bundle.Schedules.Select(item => item.Id));
        _ = UniqueIds(bundle.Attachments.Select(item => item.Id));
        foreach (var script in bundle.Scripts)
        {
            Require(Text(script.Name, 1, 120) && (script.Kind switch
            {
                "generic" => script.ExtensionId is null,
                "specialized" => ExtensionId(script.ExtensionId) && script.UpdateConfigurationAtFinish,
                _ => false
            }));
            Require(script.Arguments.Count <= 128 && script.Arguments.All(value => Text(value, 0, 4096)) &&
                Rows(script.ConfigurationPaths, 64) && Rows(script.LogPaths, 16) && Rows(script.AdapterResources, 32) &&
                script.Limits.MaximumAttempts is >= 1 and <= 99 && script.Limits.StallTimeoutSeconds is >= 0 and <= 86400 &&
                script.Limits.TotalTimeoutSeconds is >= 0 and <= 604800 &&
                script.Judgement.Language is "keywords" or "javascript" or "python");
            RequireReference(roots, script.RootId);
            foreach (var path in script.ConfigurationPaths.Concat(script.LogPaths).Prepend(script.Executable))
                RequirePath(roots, path);
            if (script.Target is { } target)
                Require(target.Kind switch
                {
                    "pc" => target.Pc is not null && target.Android is null,
                    "android" => target.Android is not null && target.Pc is null,
                    _ => false
                });
            if (script.Target?.Pc is { } pc)
            {
                RequirePath(roots, pc.LaunchExecutable);
                RequirePath(roots, pc.ReadyExecutable);
            }
            if (script.Target?.Android is { } android) RequireReference(emulatorInstances, android.EmulatorInstanceId);
        }
        foreach (var binding in bundle.Bindings)
        {
            RequireReference(users, binding.UserId);
            RequireReference(scripts, binding.ScriptId);
            foreach (var hook in new[] { binding.PreHook, binding.PostHook }.OfType<AutomationRelationsHook>())
                RequirePath(roots, hook.Executable);
            if (binding.Source is { } source)
            {
                RequireReference(roots, source.RootId);
                Require(Rows(source.ConfigurationPaths, 64) && Rows(source.LogPaths, 16));
                foreach (var path in source.ConfigurationPaths.Concat(source.LogPaths).Prepend(source.Executable))
                    RequirePath(roots, path);
            }
        }
        foreach (var queue in bundle.Queues)
            foreach (var scriptId in queue.ScriptIds)
                RequireReference(scripts, scriptId);
        foreach (var schedule in bundle.Schedules)
        {
            Require(schedule.MissedPolicy == "skip");
            RequireReference(queues, schedule.QueueId);
        }
        return bundle;
    }

    internal static void ValidateAttachments(IReadOnlyList<AutomationPathsAttachment> attachments)
    {
        foreach (var attachment in attachments)
        {
            Require(Digest(attachment.Sha256) && attachment.SizeBytes is >= 0 and <= 8388608 &&
                Text(attachment.Path, 1, 240) && attachment.Path.All(character =>
                    character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '@' or '/' or '-'));
            PhysicalPathPolicy.ValidateRelativePath(attachment.Path);
        }
    }

    private static bool Rows<T>(IReadOnlyList<T> values, int maximum) where T : class =>
        values.Count <= maximum && values.All(value => value is not null);

    private static void RequirePath(HashSet<Guid> roots, AutomationPathsPortablePath path)
    {
        RequireReference(roots, path.RootId);
        Require(Text(path.Relative, 1, 1024));
        RequireRelativePath(path.Relative);
    }

    private static void RequireRelativePath(string path) =>
        Require(!path.Any(character => character is ':' or '\\' or < ' ') &&
            path.Split('/').All(segment => segment is not ("" or "." or "..")));

    private static HashSet<Guid> UniqueIds(IEnumerable<string> identities)
    {
        var result = new HashSet<Guid>();
        foreach (var identity in identities)
            if (!CanonicalUuid(identity, out var id) || !result.Add(id))
                throw new JsonException("duplicate_definition_id");
        return result;
    }

    private static void RequireReference(HashSet<Guid> known, string identity)
    {
        if (!CanonicalUuid(identity, out var id) || !known.Contains(id))
            throw new JsonException("unresolved_definition_reference");
    }
}
