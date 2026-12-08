using System.Collections.Immutable;
using System.Security.Cryptography;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

public sealed record AutomationImportRoot(Guid RootId, string Path, PhysicalObjectIdentity Identity);
public sealed record AutomationImportPath(Guid ScriptId, string Role, string ResolvedPath, bool IsAvailable);
public sealed record AutomationImportProblem(Guid ScriptId, string Code, string Path, bool BlocksApply);
public sealed record AutomationImportPreview(Guid OperationId, string InputDigest, string PreviewDigest, long ExpectedRevision,
    ImmutableArray<AutomationImportRoot> Roots, ImmutableArray<AutomationImportPath> Paths,
    ImmutableArray<AutomationImportProblem> Problems, ParsedAutomationBundle Bundle)
{
    public bool CanApply => Problems.All(value => !value.BlocksApply);
}

public sealed class AutomationImportPreviewer(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database)
{
    public AutomationImportPreview Preview(Guid operationId, ReadOnlyMemory<byte> input,
        IReadOnlyDictionary<Guid, string> selectedRoots, long expectedRevision) =>
        Preview(operationId, input, selectedRoots, expectedRevision, null);

    internal AutomationImportPreview Preview(Guid operationId, ReadOnlyMemory<byte> input,
        IReadOnlyDictionary<Guid, string> selectedRoots, long expectedRevision,
        List<IDisposable>? held, ParsedAutomationBundle? parsedBundle = null)
    {
        if (operationId == Guid.Empty || database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new AutomationDefinitionException("automation_import_instance_unbound");
        var current = new AutomationDefinitionStore(database).Read();
        if (current.Revision != expectedRevision) throw new AutomationConflictException();
        if (input.Length is 0 or > StrictJson.MaximumBytes) throw new System.Text.Json.JsonException("invalid_json_size");
        var parsed = parsedBundle ?? new AutomationBundleCodec(contracts).Decode(input, selectedRoots, expectedRevision);
        parsed = AutomationTemplateIdentity.Remap(parsed, operationId);
        parsed = parsed with { Definitions = BindCurrentRevisions(current, parsed.Definitions, parsed.IsScriptTemplate) };
        _ = AutomationEdits.Apply(current, parsed.Definitions);
        var notificationSelections = Notifications.PreparedNotificationSelections.Capture(database);
        notificationSelections.RequireChanges(current, parsed.Definitions);
        var roots = VerifyRoots(parsed.Definitions.Roots);
        var paths = ImmutableArray.CreateBuilder<AutomationImportPath>();
        var problems = ImmutableArray.CreateBuilder<AutomationImportProblem>();
        var byId = roots.ToDictionary(value => value.RootId);
        foreach (var script in parsed.Definitions.Scripts)
        {
            InspectPath(script.Id, "executable", script.Executable, byId, paths, problems);
            foreach (var path in script.ConfigurationPaths) InspectPath(script.Id, "configuration", path, byId, paths, problems);
            foreach (var path in AutomationTargetPolicy.Paths(script.Target)) InspectPath(script.Id, "targetExecutable", path, byId, paths, problems);
            foreach (var path in script.LogPaths) InspectPath(script.Id, "log", path, byId, paths, problems);
        }
        var emulatorTools = InspectEmulatorTools(current, parsed.Definitions, roots, paths, problems, held);
        var frozenPaths = paths.ToImmutable();
        var frozenProblems = problems.ToImmutable();
        var digest = Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new
        {
            operationId, parsed.InputDigest, expectedRevision, roots, paths = frozenPaths, problems = frozenProblems,
            parsed.Definitions, parsed.Attachments, emulatorTools
        }, null)));
        return new(operationId, parsed.InputDigest, digest, expectedRevision, roots, frozenPaths, frozenProblems, parsed);
    }

    public static void RequireSamePreview(AutomationImportPreview actual, string expectedInputDigest, string expectedPreviewDigest)
    {
        if (actual.InputDigest != expectedInputDigest || actual.PreviewDigest != expectedPreviewDigest)
            throw new AutomationDefinitionException("automation_import_preview_changed");
        if (!actual.CanApply) throw new AutomationDefinitionException("automation_import_source_unavailable");
    }

    private static AutomationChanges BindCurrentRevisions(AutomationCatalog current, AutomationChanges changes, bool template)
    {
        if (template) changes = ReuseTemplateEmulators(current, changes);
        var roots = current.Roots.ToDictionary(value => value.Id, value => value.Revision);
        var scripts = current.Scripts.ToDictionary(value => value.Id, value => value.Revision);
        var users = current.Users.ToDictionary(value => value.Id, value => value.Revision);
        var bindings = current.Bindings.ToDictionary(value => value.Id, value => value.Revision);
        var queues = current.Queues.ToDictionary(value => value.Id, value => value.Revision);
        var schedules = current.Schedules.ToDictionary(value => value.Id, value => value.Revision);
        var groups = current.EmulatorGroups.ToDictionary(value => value.Id);
        var instances = current.EmulatorInstances.ToDictionary(value => value.Id);
        return changes with
        {
            EmulatorGroups = changes.EmulatorGroups.Select(value => groups.TryGetValue(value.Id, out var prior)
                ? value with { Revision = prior.Revision } : value).ToImmutableArray(),
            EmulatorInstances = changes.EmulatorInstances.Select(value => instances.TryGetValue(value.Id, out var prior)
                ? value with { Revision = prior.Revision } : value).ToImmutableArray(),
            Roots = changes.Roots.Select(value => value with { Revision = roots.GetValueOrDefault(value.Id) }).ToImmutableArray(),
            Scripts = changes.Scripts.Select(value => value with { Revision = scripts.GetValueOrDefault(value.Id) }).ToImmutableArray(),
            Users = changes.Users.Select(value => value with { Revision = users.GetValueOrDefault(value.Id) }).ToImmutableArray(),
            Bindings = changes.Bindings.Select(value => value with { Revision = bindings.GetValueOrDefault(value.Id) }).ToImmutableArray(),
            Queues = changes.Queues.Select(value => value with { Revision = queues.GetValueOrDefault(value.Id) }).ToImmutableArray(),
            Schedules = changes.Schedules.Select(value => value with { Revision = schedules.GetValueOrDefault(value.Id) }).ToImmutableArray()
        };
    }

    internal static AutomationChanges ReuseTemplateEmulators(AutomationCatalog current, AutomationChanges changes)
    {
        var existingGroups = current.EmulatorGroups.ToDictionary(group => group.Id);
        var existingVendorGroups = current.EmulatorGroups.Where(group => group.Vendor != EmulatorVendor.Adb).ToDictionary(group => group.Vendor);
        var existingInstances = current.EmulatorInstances.ToDictionary(value => value.Id);
        var existingKeys = current.EmulatorInstances.ToDictionary(value => EmulatorCatalogPolicy.RegistrationKey(value.Identification));
        var groups = new Dictionary<Guid, Guid>();
        var instanceIds = new Dictionary<Guid, Guid>();
        foreach (var group in changes.EmulatorGroups)
        {
            var prior = existingGroups.GetValueOrDefault(group.Id) ?? existingVendorGroups.GetValueOrDefault(group.Vendor);
            if (prior is not null && prior.Vendor != group.Vendor) throw Conflict();
            groups.Add(group.Id, prior?.Id ?? group.Id);
        }
        var instances = ImmutableArray.CreateBuilder<ManagedEmulatorInstance>();
        foreach (var value in changes.EmulatorInstances)
        {
            var key = EmulatorCatalogPolicy.RegistrationKey(value.Identification);
            var prior = existingInstances.GetValueOrDefault(value.Id) ?? existingKeys.GetValueOrDefault(key);
            if (prior is not null && EmulatorCatalogPolicy.RegistrationKey(prior.Identification) != key) throw Conflict();
            instanceIds.Add(value.Id, prior?.Id ?? value.Id);
            if (prior is null) instances.Add(value with { GroupId = groups[value.GroupId] });
        }
        var needed = instances.Select(value => value.GroupId).ToHashSet();
        return changes with
        {
            EmulatorGroups = changes.EmulatorGroups.Where(group => needed.Contains(group.Id) && !existingGroups.ContainsKey(group.Id)).ToImmutableArray(),
            EmulatorInstances = instances.ToImmutable(),
            Scripts = changes.Scripts.Select(script => script.Target is { Android: { } android } target &&
                instanceIds.TryGetValue(android.EmulatorInstanceId, out var id)
                    ? script with { Target = target with { Android = android with { EmulatorInstanceId = id } } }
                    : script).ToImmutableArray()
        };

        static AutomationDefinitionException Conflict() => new("emulator_template_identity_conflict");
    }

    private static IReadOnlyList<AutomationImportTool> InspectEmulatorTools(AutomationCatalog current, AutomationChanges changes,
        ImmutableArray<AutomationImportRoot> roots, ImmutableArray<AutomationImportPath>.Builder paths,
        ImmutableArray<AutomationImportProblem>.Builder problems, List<IDisposable>? held)
    {
        var previous = current.EmulatorInstances.ToDictionary(value => value.Id, value => value.Identification.AdbPath);
        var inspected = new Dictionary<string, AutomationImportTool>(StringComparer.OrdinalIgnoreCase);
        foreach (var emulator in changes.EmulatorInstances)
        {
            if (emulator.Identification.AdbPath is not { } requested || requested == previous.GetValueOrDefault(emulator.Id)) continue;
            if (paths.Count >= 8192) throw new AutomationDefinitionException("automation_import_path_limit");
            var path = PhysicalPathPolicy.NormalizeSyntax(requested);
            var scriptId = changes.Scripts.FirstOrDefault(script => script.Target?.Android?.EmulatorInstanceId == emulator.Id)?.Id ?? Guid.Empty;
            var available = false;
            if (roots.Any(root => !StringComparer.OrdinalIgnoreCase.Equals(root.Path, path) && Within(root.Path, path)))
            {
                path = PhysicalPathPolicy.NormalizeWithoutLinks(path);
                if (!inspected.ContainsKey(path) && File.Exists(path))
                {
                    FileStream? file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    try
                    {
                        PhysicalObjectIdentity.RequireSingleLink(path);
                        if (file.Length is > 0 and <= 64 * 1024 * 1024)
                        {
                            inspected.Add(path, new(path, PhysicalObjectIdentity.Read(file.SafeFileHandle),
                                Convert.ToHexStringLower(SHA256.HashData(file))));
                            if (held is not null) { held.Add(file); file = null; }
                        }
                    }
                    finally { file?.Dispose(); }
                }
                available = inspected.ContainsKey(path);
            }
            paths.Add(new(scriptId, "emulatorAdbExecutable", path, available));
            if (!available) problems.Add(new(scriptId, "automation_import_emulator_tool_unavailable", path, true));
        }
        return inspected.Values.ToArray();
    }

    private sealed record AutomationImportTool(string Path, PhysicalObjectIdentity Identity, string Sha256);

    private ImmutableArray<AutomationImportRoot> VerifyRoots(ImmutableArray<AutomationRoot> definitions)
    {
        var result = ImmutableArray.CreateBuilder<AutomationImportRoot>();
        foreach (var root in definitions.OrderBy(value => value.Id))
        {
            var path = PhysicalPathPolicy.NormalizeWithoutLinks(root.Path);
            if (!Directory.Exists(path) || path != root.Path || Within(path, instance.RuntimeRoot) || Within(instance.RuntimeRoot, path))
                throw new AutomationDefinitionException("automation_import_root_unavailable");
            result.Add(new(root.Id, path, PhysicalObjectIdentity.Read(path)));
        }
        return result.ToImmutable();
    }

    private static void InspectPath(Guid scriptId, string role, AutomationPath requested,
        Dictionary<Guid, AutomationImportRoot> roots, ImmutableArray<AutomationImportPath>.Builder paths,
        ImmutableArray<AutomationImportProblem>.Builder problems)
    {
        if (paths.Count >= 8192) throw new AutomationDefinitionException("automation_import_path_limit");
        PhysicalPathPolicy.ValidateRelativePath(requested.RelativePath);
        var root = roots[requested.RootId];
        var resolved = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root.Path, requested.RelativePath));
        if (resolved == root.Path || !Within(root.Path, resolved)) throw new AutomationDefinitionException("automation_import_path_escape");
        var available = role is "executable" or "targetExecutable" ? File.Exists(resolved) : File.Exists(resolved) || Directory.Exists(resolved);
        paths.Add(new(scriptId, role, resolved, available));
        if (!available) problems.Add(new(scriptId, "automation_import_path_unavailable", resolved, role is "executable" or "targetExecutable"));
    }

    internal static bool Within(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
