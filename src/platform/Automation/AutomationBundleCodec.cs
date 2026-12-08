using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Configuration;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using System.Buffers.Binary;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

public sealed record AutomationImportAttachment(Guid Id, string PackagePath, long SizeBytes, string Sha256);
public sealed record ParsedAutomationBundle(Guid BundleId, bool IsScriptTemplate, string InputDigest,
    AutomationChanges Definitions, ImmutableArray<AutomationImportAttachment> Attachments);

public sealed class AutomationBundleCodec(ContractReader contracts)
{
    public ParsedAutomationBundle Decode(ReadOnlyMemory<byte> input, IReadOnlyDictionary<Guid, string> selectedRoots, long expectedRevision)
    {
        if (input.Length is 0 or > StrictJson.MaximumBytes) throw new JsonException("invalid_json_size");
        var ownedInput = input.ToArray();
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate an untrusted import bundle before interpreting definitions and freezing input.
        var wire = contracts.Read<AutomationBundle>(ownedInput, "automation-bundle.schema.json");
        var bundleId = Id(wire.BundleId);
        var roots = wire.Roots.Select(value => new AutomationRoot(Id(value.Id), 0, value.Name,
            Enum.Parse<AutomationRootKind>(value.Kind, true), selectedRoots.TryGetValue(Id(value.Id), out var path)
                ? path : throw new AutomationDefinitionException("automation_import_root_required"))).ToImmutableArray();
        if (selectedRoots.Count != roots.Length || selectedRoots.Keys.Any(key => roots.All(value => value.Id != key)))
            throw new AutomationDefinitionException("automation_import_roots_unbound");
        var scripts = wire.Scripts.Select(Script).ToImmutableArray();
        var changes = new AutomationChanges(expectedRevision, roots, scripts,
            wire.Users.Select(User).ToImmutableArray(),
            wire.Bindings.Select(Binding).ToImmutableArray(),
            wire.Queues.Select(Queue).ToImmutableArray(),
            wire.Schedules.Select(Schedule).ToImmutableArray(), [])
        {
            EmulatorGroups = wire.EmulatorGroups.Select(value => EmulatorCatalogCodec.Read(value)).ToImmutableArray(),
            EmulatorInstances = wire.EmulatorInstances.Select(value => EmulatorCatalogCodec.Read(value)).ToImmutableArray()
        };
        _ = AutomationEdits.Apply(AutomationCatalog.Empty, changes with { ExpectedCatalogRevision = 0 });
        var template = wire.ExportKind == "scriptTemplate";
        if (template && (scripts.Length != 1 || scripts[0].Kind != AutomationKind.Generic))
            throw new AutomationDefinitionException("automation_template_requires_generic_script");
        var attachments = wire.Attachments.Select(value => new AutomationImportAttachment(Id(value.Id), value.Path, value.SizeBytes, value.Sha256)).ToImmutableArray();
        if (attachments.Select(value => value.Id).Distinct().Count() != attachments.Length ||
            attachments.Select(value => value.PackagePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != attachments.Length)
            throw new AutomationDefinitionException("automation_attachment_identity_duplicated");
        return new(bundleId, template, Convert.ToHexStringLower(SHA256.HashData(ownedInput)), changes, attachments);
    }

    public byte[] Encode(AutomationCatalog catalog, DateTimeOffset createdAt, Guid? templateScriptId,
        IReadOnlyList<AutomationImportAttachment>? selectedAttachments)
    {
        AutomationCatalogPolicy.Validate(catalog);
        var scripts = templateScriptId is { } selected
            ? catalog.Scripts.Where(value => value.Id == selected).ToImmutableArray() : catalog.Scripts;
        if (templateScriptId.HasValue && (scripts.Length != 1 || scripts[0].Kind != AutomationKind.Generic))
            throw new AutomationDefinitionException("automation_template_requires_generic_script");
        var neededRoots = scripts.SelectMany(value => value.ConfigurationPaths.Concat(value.LogPaths).Append(value.Executable).Concat(AutomationTargetPolicy.Paths(value.Target)))
            .Select(value => value.RootId).Concat(scripts.Select(value => value.RootId)).ToHashSet();
        var roots = (templateScriptId.HasValue ? catalog.Roots.Where(value => neededRoots.Contains(value.Id)) : catalog.Roots).ToList();
        var (groups, instances) = EmulatorClosure(catalog, scripts, templateScriptId.HasValue);
        foreach (var emulator in instances.Where(value => value.Identification.AdbPath is not null))
        {
            var path = PhysicalPathPolicy.NormalizeSyntax(emulator.Identification.AdbPath!);
            if (roots.Any(root => AutomationImportPreviewer.Within(root.Path, path))) continue;
            var directory = System.IO.Path.GetDirectoryName(path)!;
            roots.Add(new(AutomationTemplateIdentity.EmulatorToolRootId(emulator.Id), 0, "Emulator ADB tools", AutomationRootKind.External, directory));
        }
        var wire = new AutomationBundle
        {
            Format = "nexus.automation.bundle", Version = 1, BundleId = Guid.NewGuid().ToString("D"),
            CreatedAt = createdAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"), ExportKind = templateScriptId.HasValue ? "scriptTemplate" : "definitions",
            Roots = roots.Select(value => new AutomationPathsRoot { Id = value.Id.ToString("D"), Name = value.Name, Kind = Lower(value.Kind) }).ToArray(),
            Scripts = scripts.Select(Script).ToArray(),
            EmulatorGroups = groups.Select(EmulatorCatalogCodec.Write).ToArray(),
            EmulatorInstances = instances.Select(EmulatorCatalogCodec.Write).ToArray(),
            Users = templateScriptId.HasValue ? [] : catalog.Users.Select(value => new AutomationRelationsUser
                { Id = value.Id.ToString("D"), Name = value.Name, Order = value.Order, Notes = value.Notes, Avatar = value.Avatar, BindingOverrides = AutomationPolicyCodec.Write(value.BindingOverrides) }).ToArray(),
            Bindings = templateScriptId.HasValue ? [] : catalog.Bindings.Select(value => new AutomationRelationsBinding
            {
                Id = value.Id.ToString("D"), UserId = value.UserId.ToString("D"), ScriptId = value.ScriptId.ToString("D"), Enabled = value.IsEnabled, Priority = value.Priority,
                RunDays = value.RunDays, MaximumSuccessfulRunsPerDay = value.MaximumSuccessfulRunsPerDay,
                Source = BindingSourceCodec.Write(value.Source),
                PreHook = Hook(value.PreHook), PostHook = Hook(value.PostHook),
                PreOnceAfterSuccess = value.PreOnceAfterSuccess, PostFinalOnly = value.PostFinalOnly,
                NotifyEnabled = value.NotifyEnabled, NotificationTaskIds = value.NotificationTaskIds.Select(id => id.ToString("D")).ToArray()
            }).ToArray(),
            Queues = templateScriptId.HasValue ? [] : catalog.Queues.Select(value => new AutomationRelationsQueue
            {
                SuccessDependencies = value.SuccessDependencies.Select(item => new AutomationBindingPolicyDependency
                { ScriptId = item.ScriptId.ToString("D"), RequiredScriptIds = item.RequiredScriptIds.Select(id => id.ToString("D")).ToArray() }).ToArray(),
                Id = value.Id.ToString("D"), Name = value.Name, Order = value.Order, ScriptIds = value.ScriptIds.Select(id => id.ToString("D")).ToArray(), CompletionAction = Lower(value.CompletionAction), RunOnStartup = value.RunOnStartup, ScheduleEnabled = value.ScheduleEnabled,
                NotifyEnabled = value.NotifyEnabled, NotificationTaskIds = value.NotificationTaskIds.Select(id => id.ToString("D")).ToArray()
            }).ToArray(),
            Schedules = templateScriptId.HasValue ? [] : catalog.Schedules.Select(value => new AutomationRelationsSchedule
            {
                Id = value.Id.ToString("D"), Order = value.Order, QueueId = value.QueueId.ToString("D"), Enabled = value.IsEnabled, TimeZoneId = value.TimeZoneId,
                Weekdays = value.Weekdays.Select(day => (long)day).ToArray(), LocalMinute = value.LocalMinute, MissedPolicy = "skip"
            }).ToArray(),
            Attachments = (selectedAttachments ?? []).Select(value => new AutomationPathsAttachment
                { Id = value.Id.ToString("D"), Path = value.PackagePath, SizeBytes = value.SizeBytes, Sha256 = value.Sha256 }).ToArray()
        };
        if (wire.Roots.Count > 128 || wire.Scripts.Count > 4096 || wire.Users.Count > 4096 ||
            wire.Bindings.Count > 4096 || wire.Queues.Count > 4096 || wire.Schedules.Count > 4096 ||
            wire.EmulatorGroups.Count > 4096 || wire.EmulatorInstances.Count > 4096 || wire.Attachments.Count > 256)
            throw ControlRequestJson.Invalid();
        foreach (var attachment in wire.Attachments)
        {
            if (!ControlRequestJson.Digest(attachment.Sha256) || attachment.SizeBytes is < 0 or > 8388608 ||
                !ControlRequestJson.Text(attachment.Path, 1, 240) || attachment.Path.Any(character =>
                    character is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '@' or '/' or '-')))
                throw ControlRequestJson.Invalid();
            PhysicalPathPolicy.ValidateRelativePath(attachment.Path);
        }
        return BoundedJson.Serialize(wire, null);
    }

    internal static (ImmutableArray<EmulatorGroup> Groups, ImmutableArray<ManagedEmulatorInstance> Instances) EmulatorClosure(
        AutomationCatalog catalog, ImmutableArray<AutomationScript> scripts, bool onlyReferenced)
    {
        if (!onlyReferenced) return (catalog.EmulatorGroups, catalog.EmulatorInstances);
        var selected = scripts.Select(value => value.Target?.Android?.EmulatorInstanceId).OfType<Guid>().ToHashSet();
        var instances = catalog.EmulatorInstances.Where(value => selected.Contains(value.Id)).ToImmutableArray();
        var groups = instances.Select(value => value.GroupId).ToHashSet();
        return (catalog.EmulatorGroups.Where(value => groups.Contains(value.Id)).ToImmutableArray(), instances);
    }

    internal static AutomationScript Script(AutomationScriptScript wire) => new(Id(wire.Id), 0, wire.Name,
        Enum.Parse<AutomationKind>(wire.Kind, true), Id(wire.RootId), wire.ExtensionId, Path(wire.Executable), wire.Arguments.ToImmutableArray(),
        wire.ConfigurationPaths.Select(Path).ToImmutableArray(), wire.LogPaths.Select(Path).ToImmutableArray(),
        new(checked((int)wire.Limits.MaximumAttempts), checked((int)wire.Limits.StallTimeoutSeconds), checked((int)wire.Limits.TotalTimeoutSeconds)),
        new(Enum.Parse<AutomationJudgementLanguage>(wire.Judgement.Language, true), wire.Judgement.SuccessKeywords.ToImmutableArray(),
            wire.Judgement.FailureKeywords.ToImmutableArray(), wire.Judgement.Script)) { Order = checked((int)(wire.Order ?? 0)), UpdateConfigurationAtFinish = wire.UpdateConfigurationAtFinish, Target = AutomationTargetCodec.FromWire(wire.Target),
            AdapterResources = wire.AdapterResources.Select(Resource).ToImmutableArray() };

    internal static AutomationAdapterResource Resource(AutomationScriptAdapterResource resource) =>
        new(resource.ResourceId, checked((int)resource.DeclarationIndex), resource.RelativePath, resource.DefinitionRevision,
            Enum.Parse<ConfigurationSyntax>(resource.Syntax, true), ConfigurationSelectorProtocol.Read(resource.Access));

    internal static AutomationScriptAdapterResource Resource(AutomationAdapterResource resource) => new()
    {
        ResourceId = resource.ResourceId, DeclarationIndex = resource.DeclarationIndex, RelativePath = resource.RelativePath,
        DefinitionRevision = resource.DefinitionRevision, Syntax = resource.Syntax == ConfigurationSyntax.JsonWithComments ?
            "jsonWithComments" : resource.Syntax.ToString().ToLowerInvariant(),
        Access = ConfigurationSelectorProtocol.Write(resource.Access)
    };

    internal static AutomationScriptScript Script(AutomationScript value) => new()
    {
        Id = value.Id.ToString("D"), Order = value.Order, Name = value.Name, Kind = Lower(value.Kind), RootId = value.RootId.ToString("D"), ExtensionId = value.ExtensionId,
        Target = AutomationTargetCodec.ToWire(value.Target),
        AdapterResources = value.AdapterResources.Select(Resource).ToArray(),
        UpdateConfigurationAtFinish = value.UpdateConfigurationAtFinish, Executable = Path(value.Executable), Arguments = value.Arguments, ConfigurationPaths = value.ConfigurationPaths.Select(Path).ToArray(),
        LogPaths = value.LogPaths.Select(Path).ToArray(), Limits = new() { MaximumAttempts = value.Limits.MaximumAttempts,
            StallTimeoutSeconds = value.Limits.StallTimeoutSeconds, TotalTimeoutSeconds = value.Limits.TotalTimeoutSeconds },
        Judgement = new() { Language = Lower(value.Judgement.Language), SuccessKeywords = value.Judgement.SuccessKeywords,
            FailureKeywords = value.Judgement.FailureKeywords, Script = value.Judgement.Script }
    };

    internal static AutomationUser User(AutomationRelationsUser value) => new(Id(value.Id), 0, value.Name, checked((int)value.Order))
        { Notes = value.Notes ?? "", Avatar = UserAvatar.Require(value.Avatar ?? ""), BindingOverrides = AutomationPolicyCodec.Read(value.BindingOverrides) };
    internal static AutomationBinding Binding(AutomationRelationsBinding value) => new(Id(value.Id), 0, Id(value.UserId), Id(value.ScriptId), value.Enabled, checked((int)value.Priority))
    {
        RunDays = checked((int)(value.RunDays ?? -1)), MaximumSuccessfulRunsPerDay = checked((int)(value.MaximumSuccessfulRunsPerDay ?? -1)),
        PreHook = Hook(value.PreHook), PostHook = Hook(value.PostHook),
        PreOnceAfterSuccess = value.PreOnceAfterSuccess ?? false, PostFinalOnly = value.PostFinalOnly ?? false,
        NotifyEnabled = value.NotifyEnabled, NotificationTaskIds = value.NotificationTaskIds.Select(Id).ToImmutableArray()
    };
    internal static AutomationQueue Queue(AutomationRelationsQueue value) => new(Id(value.Id), 0, value.Name,
        value.ScriptIds.Select(Id).ToImmutableArray(), Enum.Parse<AutomationCompletionAction>(value.CompletionAction, true))
    {
        Order = checked((int)value.Order),
        SuccessDependencies = (value.SuccessDependencies ?? []).Select(item => new AutomationQueueDependency(Id(item.ScriptId),
            item.RequiredScriptIds.Select(Id).ToImmutableArray())).ToImmutableArray(),
        RunOnStartup = value.RunOnStartup ?? false, ScheduleEnabled = value.ScheduleEnabled ?? true, NotifyEnabled = value.NotifyEnabled,
        NotificationTaskIds = value.NotificationTaskIds.Select(Id).ToImmutableArray()
    };
    internal static AutomationSchedule Schedule(AutomationRelationsSchedule value) => new(Id(value.Id), 0, Id(value.QueueId),
        value.Enabled, value.TimeZoneId, value.Weekdays.Select(day => checked((int)day)).ToImmutableArray(), checked((int)value.LocalMinute))
        { Order = checked((int)(value.Order ?? 0)) };

    private static AutomationHook? Hook(AutomationRelationsHook? hook) => hook is null ? null : new(Path(hook.Executable), hook.Arguments.ToImmutableArray());
    private static AutomationRelationsHook? Hook(AutomationHook? hook) => hook is null ? null : new() { Executable = Path(hook.Executable), Arguments = hook.Arguments };

    private static AutomationPath Path(AutomationPathsPortablePath value) => new(Id(value.RootId), value.Relative);
    private static AutomationPathsPortablePath Path(AutomationPath value) => new() { RootId = value.RootId.ToString("D"), Relative = value.RelativePath };
    private static string Lower<T>(T value) where T : Enum => value.ToString().ToLowerInvariant();
    private static Guid Id(string text)
    {
        if (!Guid.TryParseExact(text, "D", out var value) || value == Guid.Empty || value.ToString("D") != text)
            throw new AutomationDefinitionException("automation_import_identity_invalid");
        return value;
    }
}

internal static class BindingSourceCodec
{
    internal static Core.Automation.BindingScriptSource? Read(NexusPipeline.Platform.Serialization.Protocol.AutomationBindingSource? value) => value is null ? null :
        new(value.CandidateId, Guid.Parse(value.RootId), Path(value.Executable), value.Arguments.ToImmutableArray(),
            value.ConfigurationPaths.Select(Path).ToImmutableArray(), value.LogPaths.Select(Path).ToImmutableArray())
        { AdapterResources = value.AdapterResources?.Select(AutomationBundleCodec.Resource).ToImmutableArray() ?? [] };

    internal static NexusPipeline.Platform.Serialization.Protocol.AutomationBindingSource? Write(Core.Automation.BindingScriptSource? value) => value is null ? null :
        new() { CandidateId = value.CandidateId, RootId = value.RootId.ToString("D"), Executable = Path(value.Executable),
            Arguments = value.Arguments, ConfigurationPaths = value.ConfigurationPaths.Select(Path).ToArray(),
            LogPaths = value.LogPaths.Select(Path).ToArray(), AdapterResources = value.AdapterResources.IsEmpty ?
                null : value.AdapterResources.Select(AutomationBundleCodec.Resource).ToArray() };

    internal static AutomationScriptScript Resolve(AutomationBundle bundle, ExecutionPlanStep step)
        => Resolve(bundle.Scripts.Single(item => item.Id == step.ScriptId), bundle.Bindings.SingleOrDefault(item => item.Id == step.BindingId)?.Source);

    internal static AutomationScriptScript Resolve(AutomationScriptScript script, NexusPipeline.Platform.Serialization.Protocol.AutomationBindingSource? source)
    {
        if (source is null) return script;
        var binding = new AutomationBinding(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.Parse(script.Id), true, 0) { Source = Read(source) };
        return AutomationBundleCodec.Script(Core.Automation.BindingScriptSource.Resolve(AutomationBundleCodec.Script(script), binding));
    }

    private static AutomationPath Path(AutomationPathsPortablePath value) => new(Guid.Parse(value.RootId), value.Relative);
    private static AutomationPathsPortablePath Path(AutomationPath value) => new() { RootId = value.RootId.ToString("D"), Relative = value.RelativePath };
}

internal static class UserAvatar
{
    internal static string Require(string value)
    {
        if (value.Length == 0) return value;
        const string prefix = "data:image/png;base64,";
        try
        {
            if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length > 65536) throw Invalid();
            var bytes = Convert.FromBase64String(value[prefix.Length..]);
            if (bytes.Length is < 57 or > 49152 || Convert.ToBase64String(bytes) != value[prefix.Length..] ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)) is < 1 or > 96 ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)) is < 1 or > 96) throw Invalid();
            using var input = new MemoryStream(bytes, writable: false);
            _ = BoundedCapturePng.Verify(input, allowRgba: true, allowAncillary: true);
            return value;
        }
        catch (Exception error) when (error is IOException or FormatException or ArgumentException or OverflowException)
        {
            throw Invalid();
        }
    }

    private static AutomationDefinitionException Invalid() => new("automation_avatar_invalid");
}
