using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Serialization.Protocol;
using static NexusPipeline.Platform.Serialization.ControlRequestJson;

namespace NexusPipeline.Platform.Serialization;

internal static class AutomationControlRequests
{
    internal static AutomationImportBody Validate(this AutomationImportBody body)
    {
        Envelope(body.Format, body.Version, "automation-import");
        Require(body.Action is "preview" or "apply" && IsUuid(body.OperationId) &&
            Revision(body.ExpectedRevision) && Digest(body.PreviewDigest) && body.Bundle.ValueKind == JsonValueKind.Object);
        Require(Paths(body.Roots) && Paths(body.Attachments));
        return body;
    }

    internal static AutomationControlChange Decode(this ControlAutomationChange body)
    {
        Envelope(body.Format, body.Version, "automation-change");
        Require(Revision(body.ExpectedCatalogRevision));
        var id = Id(body.OperationId);
        return new(id, new(body.ExpectedCatalogRevision,
            Rows(body.Roots, item => new AutomationRoot(Id(item.Id), Expected(item.ExpectedRevision),
                CheckName(item.Name), item.Kind switch
                { "script" => AutomationRootKind.Script, "external" => AutomationRootKind.External, _ => throw Invalid() },
                CheckPath(item.Path))),
            Rows(body.Scripts, item => Script(item.Value) with { Revision = Expected(item.ExpectedRevision) }),
            Rows(body.Users, item => User(item.Value) with { Revision = Expected(item.ExpectedRevision) }),
            Rows(body.Bindings, item => Binding(item.Value) with { Revision = Expected(item.ExpectedRevision) }),
            Rows(body.Queues, item => Queue(item.Value) with { Revision = Expected(item.ExpectedRevision) }),
            Rows(body.Schedules, item => Schedule(item.Value) with { Revision = Expected(item.ExpectedRevision) }),
            Rows(body.Removed, item => new RemoveAutomationDefinition(Definition(item.Kind), Id(item.Id), Expected(item.ExpectedRevision))))
        {
            EmulatorGroups = Rows(body.EmulatorGroups, item =>
            {
                Require(Vendor(item.Value.Vendor) && EmulatorName(item.Value.DisplayName, item.Value.Remark, item.Value.Order));
                return EmulatorCatalogCodec.Read(item.Value, Expected(item.ExpectedRevision));
            }),
            EmulatorInstances = Rows(body.EmulatorInstances, item =>
            {
                Require(EmulatorName(item.Value.DisplayName, item.Value.Remark, item.Value.Order));
                return EmulatorCatalogCodec.Read(item.Value, Expected(item.ExpectedRevision));
            }),
            MergeEmulators = Rows(body.MergeEmulators, item =>
            {
                Require(Vendor(item.Vendor) && Text(item.DisplayName, 1, 512));
                return EmulatorCatalogCodec.Read(item);
            }),
            RestoreRemovedEmulators = body.RestoreRemovedEmulators ?? false
        });
    }

    private static AutomationScript Script(AutomationScriptScript value)
    {
        Require(Text(value.Name, 1, 120) && (value.Order is null || Order(value.Order.Value)) &&
            value.Kind is "generic" or "specialized" && value.Judgement.Language is "keywords" or "javascript" or "python" &&
            (value.Kind == "generic" ? value.ExtensionId is null : ExtensionId(value.ExtensionId) && value.UpdateConfigurationAtFinish));
        Require(value.Arguments.Count <= 128 && value.Arguments.All(item => Text(item, 0, 4096)) &&
            value.ConfigurationPaths.Count <= 64 && value.ConfigurationPaths.All(item => item is not null) &&
            value.LogPaths.Count <= 16 && value.LogPaths.All(item => item is not null) && value.AdapterResources.Count <= 32 &&
            value.AdapterResources.All(resource => resource is not null && resource.Syntax is "opaque" or "json" or "jsonWithComments" or "yaml"));
        Require(value.Limits.MaximumAttempts is >= 1 and <= 99 && value.Limits.StallTimeoutSeconds is >= 0 and <= 86400 &&
            value.Limits.TotalTimeoutSeconds is >= 0 and <= 604800);
        var judgement = value.Judgement;
        Require(judgement.SuccessKeywords.Count <= 64 && judgement.SuccessKeywords.All(item => Text(item, 1, 4096)) &&
            judgement.FailureKeywords.Count <= 64 && judgement.FailureKeywords.All(item => Text(item, 1, 4096)) &&
            (judgement.Script is null || Text(judgement.Script, 0, 65536)));
        if (value.Target is { } target)
            Require(target.Kind switch
            {
                "pc" => target.Android is null && target.WaitSeconds is >= 0 and <= 604800 && target.Pc is { } pc &&
                    pc.ReadinessMode is "process" or "visibleWindow" && pc.Arguments.Count <= 128 &&
                    pc.Arguments.All(item => Text(item, 0, 4096)),
                "android" => target.Pc is null && target.WaitSeconds is null && target.Android is { } android &&
                    IsUuid(android.EmulatorInstanceId) && android.WaitSeconds is >= 0 and <= 604800,
                _ => false
            });
        return AutomationBundleCodec.Script(value);
    }

    private static AutomationUser User(AutomationRelationsUser value)
    {
        Require(Text(value.Name, 1, 120) && Order(value.Order) &&
            (value.Notes is null || Text(value.Notes, 0, 4000)) &&
            (value.Avatar is null || Text(value.Avatar, 0, 65536)));
        return AutomationBundleCodec.User(value);
    }

    private static AutomationBinding Binding(AutomationRelationsBinding value)
    {
        Require(value.Priority is >= 0 and <= 9999 &&
            ControlRequestValidation.ValidIds(value.NotificationTaskIds, 0, 99) &&
            (value.PreOnceAfterSuccess is not true || value.PreHook is not null) &&
            (value.PostFinalOnly is not true || value.PostHook is not null));
        return AutomationBundleCodec.Binding(value);
    }

    private static AutomationQueue Queue(AutomationRelationsQueue value)
    {
        Require(Text(value.Name, 1, 120) && Order(value.Order) &&
            value.CompletionAction is "none" or "shutdown" or "hibernate" or "restart" or "exit" &&
            ControlRequestValidation.ValidIds(value.ScriptIds, 0, 4096) &&
            ControlRequestValidation.ValidIds(value.NotificationTaskIds, 0, 99));
        return AutomationBundleCodec.Queue(value);
    }

    private static AutomationSchedule Schedule(AutomationRelationsSchedule value)
    {
        Require(value.MissedPolicy == "skip" && Text(value.TimeZoneId, 1, 128) &&
            value.LocalMinute is >= 0 and <= 1439 && (value.Order is null || Order(value.Order.Value)) &&
            value.Weekdays.Count is >= 1 and <= 7 && value.Weekdays.All(day => day is >= 0 and <= 6) &&
            value.Weekdays.Distinct().Count() == value.Weekdays.Count);
        return AutomationBundleCodec.Schedule(value);
    }

    private static AutomationDefinitionKind Definition(string value)
    {
        Require(value is "root" or "script" or "user" or "binding" or "queue" or "schedule" or "emulatorGroup" or "emulatorInstance");
        return Enum.Parse<AutomationDefinitionKind>(value, ignoreCase: true);
    }

    private static ImmutableArray<T> Rows<TWire, T>(IReadOnlyList<TWire>? rows, Func<TWire, T> decode) where TWire : class
    {
        if (rows is null) return [];
        Require(rows.Count <= 4096);
        return rows.Select(row => decode(row ?? throw Invalid())).ToImmutableArray();
    }

    private static long Expected(long value) => Revision(value) ? value : throw Invalid();
    private static bool Order(long value) => value is >= 0 and <= 4095;
    private static bool Vendor(string value) => value is "mumu" or "ldplayer" or "bluestacks" or "adb";
    private static bool EmulatorName(string name, string remark, long order) => Text(name, 1, 512) && Text(remark, 0, 4000) && Order(order);
    private static Guid Id(string value) => CanonicalUuid(value, out var id) ? id : throw Invalid();
    private static string CheckName(string name) => Text(name, 1, 120) ? name : throw Invalid();
    private static string CheckPath(string path) => Text(path, 1, 32767) ? path : throw Invalid();
    private static bool Paths(IReadOnlyList<AutomationImportPathBody> paths) =>
        paths.Count <= 4096 && paths.All(item => item is not null && IsUuid(item.Id) && Text(item.Path, 1, 32700));
}
