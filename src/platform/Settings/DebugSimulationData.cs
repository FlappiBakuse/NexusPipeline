using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using AutomationTarget = NexusPipeline.Core.Automation.AutomationTarget;

namespace NexusPipeline.Platform.Settings;

internal sealed partial class DebugSimulationData
{
    private const string MaaExtensionId = "maa-framework";
    private const string MaaConfigurationPath = "config/mxu.json";
    internal const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGMwzrvzHwAE0gJ9K3LHpAAAAABJRU5ErkJggg==";
    private static readonly string[] AccountNames = ["白榆", "星野未央", "青柠汽水", "深海灯塔", "九月长风", "月见", "霜叶", "晚照", "小满"];
    private static readonly string[] QueueNames = ["待编排清单", "方舟早班", "晚间双端清体", "跨端日常巡检", "夜间全量收尾 · 多账号切换、活动清单补领与客户端关闭"];
    private static readonly string LongNote = string.Join('\n', Enumerable.Range(1, 24).Select(day =>
        $"交接记录 {day:D2} · 夜间优先清理体力，活动奖励在日切前确认。若模拟器掉线，在记录中保留最后完成的关卡和未领取的任务。"));
    private readonly RuntimeInstance _instance;
    private readonly DebugRuntimeCoordinator.Intent _intent;
    private readonly RuntimeLayout _layout;
    private readonly Random _random;
    private bool Heavy => _intent.TargetProfile == DebugProfile.Heavy;

    private DebugSimulationData(RuntimeInstance instance, DebugRuntimeCoordinator.Intent intent)
    {
        _instance = instance;
        _intent = intent;
        _layout = new(instance);
        _random = new(intent.Seed);
    }

    internal static string ScriptRoot(RuntimeInstance instance) => Path.Combine(new RuntimeLayout(instance).Data, "debug-scripts");

    internal static DebugSimulationExtensions? CreateExtensions(DebugProfile profile) =>
        profile is DebugProfile.Light or DebugProfile.Heavy ? new() : null;

    internal static void Populate(RuntimeInstance instance, NexusStateDatabase database, RuntimeConfigStore configuration,
        DebugRuntimeCoordinator.Intent intent, string archiveDatabase)
    {
        DebugExtensionFixtures.ProjectInstallations(instance, database, archiveDatabase);
        if (intent.TargetProfile == DebugProfile.Empty) return;
        var generator = new DebugSimulationData(instance, intent);
        var available = DebugSimulationExtensions.ReadAvailable(database);
        var catalog = generator.WriteDefinitions(available);
        var notifications = generator.WriteNotifications();
        if (configuration.Read(true).Diagnostics is { Count: > 0 } diagnostics)
            throw new IOException("debug_fixture_configuration_invalid", new RuntimeConfigValidationException(diagnostics));
        generator.WriteAdapterProfiles(database, catalog);
        generator.WriteHistory(database, catalog);
        generator.WriteDeliveries(database, notifications);
        DebugExtensionFixtures.Load(instance, database, intent.TargetProfile);
    }

    private AutomationCatalog WriteDefinitions(string[] available)
    {
        var rootPath = ScriptRoot(_instance);
        Directory.CreateDirectory(rootPath);
        var maa = available.Contains(MaaExtensionId, StringComparer.Ordinal);
        if (maa) WriteMaaProject(rootPath);
        var root = new AutomationRoot(Id(1, 0), 1, "游戏日常模拟脚本", AutomationRootKind.Script, rootPath);
        File.WriteAllText(Path.Combine(rootPath, "sample.cmd"), "@echo off\nexit /b 0\n");
        var (groups, emulators) = CreateEmulators(rootPath);
        var android = emulators.First(emulator => emulator.Identification.Endpoint is not null);
        var specialist = 0;
        var scripts = Enumerable.Range(0, Heavy ? 30 : 7).Select(index =>
        {
            var extensionId = index switch
            {
                1 when maa => MaaExtensionId,
                0 or 1 => "debug-plugin-current",
                2 => "debug-plugin-community",
                3 => "debug-plugin-update",
                4 => "debug-plugin-disabled",
                7 => "debug-plugin-damaged",
                8 => "debug-plugin-incompatible",
                10 => "debug-plugin-unavailable",
                >= 7 when index % 4 != 1 => available.Length != 0 && index % 3 == 0
                    ? available[specialist++ % available.Length] : "debug-plugin-current",
                _ => null
            };
            return CreateScript(index, root, android.Id, extensionId);
        }).ToImmutableArray();
        var users = Enumerable.Range(0, Heavy ? 36 : 5).Select(index => new AutomationUser(Id(3, index), 1,
            index < AccountNames.Length ? AccountNames[index] : $"{AccountNames[index % AccountNames.Length]} · {index / AccountNames.Length + 1} 号", index)
            { Notes = index == 1 ? LongNote : index % 3 == 0 ? "" : "工作日晚间清体，周末补领活动奖励。" }).ToImmutableArray();
        int[][] lightAssignments = [[], [0], [1, 2], [1, 3, 5, 6], [4, 6]];
        var bindings = users.SelectMany((user, index) =>
        {
            var assignments = Heavy ? Enumerable.Range(index, index < 2 ? 4 : 3) : lightAssignments[index];
            return assignments.Select((script, number) => new AutomationBinding(Id(4, index * 10 + number), 1, user.Id,
                scripts[script % scripts.Length].Id, number != 3, number)
            {
                MaximumSuccessfulRunsPerDay = index * 10 + number == DailyLimitBinding ? 1 : -1,
                PreHook = script == 0 ? new(new(root.Id, "sample.cmd"), []) : null,
                PostHook = script == 0 ? new(new(root.Id, "sample.cmd"), []) : null
            });
        }).ToImmutableArray();
        var queues = CreateQueues(scripts);
        var schedules = Enumerable.Range(0, Heavy ? 20 : 3).Select(index => new AutomationSchedule(Id(6, index), 1,
            queues[(index + 1) % queues.Length].Id, index % 3 != 1, TimeZoneInfo.Local.Id,
            index % 2 == 0 ? [1, 2, 3, 4, 5] : [0, 6], 360 + index * 51) { Order = index }).ToImmutableArray();
        var catalog = new AutomationCatalog(1, [root], scripts, users, bindings, queues, schedules)
            { EmulatorGroups = groups, EmulatorInstances = emulators };
        AutomationCatalogPolicy.Validate(catalog);
        Write("roots.json", catalog.Roots);
        Write("accounts.json", catalog.Users);
        Write("bindings.json", catalog.Bindings);
        Write("queues.json", catalog.Queues);
        Write("schedules.json", catalog.Schedules);
        Write("emulators.json", AutomationConfigStore.EmulatorDocument.From(catalog));
        Write("scripts.json", scripts.Select(script =>
        {
            if (script.Judgement.Script is not { } source) return AutomationConfigStore.ScriptDocument.From(script, null);
            var filename = JudgementDocument.FileName(script, fullId: true);
            File.WriteAllBytes(Path.Combine(_layout.Judgements, filename), JudgementDocument.Encode(source));
            return AutomationConfigStore.ScriptDocument.From(script, filename);
        }).ToArray());
        return catalog;

        void Write<T>(string name, T value) => File.WriteAllBytes(Path.Combine(_layout.Config, name),
            [.. JsonSerializer.SerializeToUtf8Bytes(value, AutomationRoutingDocument.DefinitionsJson), (byte)'\n']);
    }

    private static void WriteMaaProject(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "config"));
        Directory.CreateDirectory(Path.Combine(root, "resource", "pipeline"));
        File.WriteAllText(Path.Combine(root, "interface.json"), """
            {"interface_version":2,"name":"Offline Maa sample","version":"1.0",
             "controller":[{"name":"Android","type":"Adb"}],"resource":[{"name":"Sample","path":["resource"]}],
             "task":[{"name":"Daily","entry":"DailyEntry","default_check":true}],
             "global_option":["Login"],"option":{"Login":{"label":"Sample credentials","type":"input",
             "inputs":[{"name":"password","label":"Password","password":true}],
             "pipeline_override":{"DailyEntry":{"text":"{password}"}}}}}
            """);
        File.WriteAllText(Path.Combine(root, MaaConfigurationPath), """
            {"version":"1.0","instances":[{"id":"offline","controllerName":"Android","resourceName":"Sample",
             "tasks":[{"id":"daily","taskName":"Daily","enabled":true,"optionValues":{}}]}]}
            """);
        File.WriteAllText(Path.Combine(root, "resource", "pipeline", "daily.json"), """
            {"DailyEntry":{"recognition":"DirectHit","action":"DoNothing"}}
            """);
    }

    private int DailyLimitBinding => Heavy ? 10 : 30;

    private ImmutableArray<AutomationQueue> CreateQueues(ImmutableArray<AutomationScript> scripts)
    {
        int[] lightSizes = [0, 1, 2, 3, 5];
        var ordinary = scripts.Where(script => script.Limits.StallTimeoutSeconds != 0).ToArray();
        return Enumerable.Range(0, Heavy ? 28 : lightSizes.Length).Select(index =>
        {
            var size = index < lightSizes.Length ? lightSizes[index] : index % 12;
            var ids = Enumerable.Range(0, size).Select(number => ordinary[(Math.Max(0, index - 1) + number) % ordinary.Length].Id).ToImmutableArray();
            var action = (index % 5) switch
            {
                3 => AutomationCompletionAction.Hibernate,
                4 => AutomationCompletionAction.Shutdown,
                _ => AutomationCompletionAction.None
            };
            return new AutomationQueue(Id(5, index), 1, index < QueueNames.Length ? QueueNames[index] : $"日常轮值 · 第 {index - 4:D2} 组", ids, action)
            {
                Order = index, ScheduleEnabled = index % 3 != 1, RunOnStartup = index % 4 == 2, NotifyEnabled = index % 3 == 2,
                SuccessDependencies = size >= 3 ? [new(ids[1], [ids[0]])] : []
            };
        }).ToImmutableArray();
    }

    private AutomationScript CreateScript(int index, AutomationRoot root, Guid android, string? extensionId)
    {
        var executable = new AutomationPath(root.Id, "sample.cmd");
        var target = DebugGameProfiles.UsesAndroid(index, extensionId)
            ? new AutomationTarget(AutomationTargetKind.Android, false, 10, false, null, new(android, 10, "invalid.example.game"))
            : new AutomationTarget(AutomationTargetKind.Pc, false, 10, false,
                new(executable, [], new(root.Id, "sample.exe"), AutomationPcReadiness.Process), null);
        var judgement = index == 5 || index > 6 && index % 5 == 0
            ? new AutomationJudgement(AutomationJudgementLanguage.JavaScript, [], [], "true;\n")
            : new AutomationJudgement(AutomationJudgementLanguage.Keywords, ["exitCode=0"], ["exitCode=1", "exitCode=124"], null);
        var paths = (index, extensionId) switch
        {
            (0, _) => ImmutableArray.Create(new AutomationPath(root.Id, "project")),
            (6, _) => ImmutableArray.Create(new AutomationPath(root.Id, "sample.json")),
            (_, MaaExtensionId) => ImmutableArray.Create(new AutomationPath(root.Id, MaaConfigurationPath)),
            _ => []
        };
        return new(Id(2, index), 1, DebugGameProfiles.Name(index, extensionId),
            extensionId is null ? AutomationKind.Generic : AutomationKind.Specialized, root.Id, extensionId,
            executable, [], paths, [], index == 5 ? new(3, 0, 3600) : new(3, 120, 900), judgement)
        {
            Order = index, Target = target,
            AdapterResources = (index, extensionId) switch
            {
                (0, _) => [new(DebugAdapterConfiguration.ResourceId, 0, DebugAdapterConfiguration.RelativePath, 1, ConfigurationSyntax.Json,
                    new([new(DebugAdapterConfiguration.Selector, false)], [new(DebugAdapterConfiguration.Selector, false)], []))],
                (_, MaaExtensionId) => [new("mxu", 0, "", 1, ConfigurationSyntax.Json, new([], [], []))],
                _ => []
            }
        };
    }

    private void WriteAdapterProfiles(NexusStateDatabase database, AutomationCatalog catalog)
    {
        var contracts = new ContractReader();
        var revisions = new ProfileSnapshotService.Revisions(_instance, database, contracts);
        var blobs = new RuntimePayloadStore(_instance, contracts);
        var trees = new Dictionary<string, FileTreeSnapshot>(StringComparer.Ordinal)
        {
            [DebugAdapterConfiguration.ExtensionId] = DebugAdapterConfiguration.CreateTree(blobs, DebugAdapterConfiguration.RelativePath, extraTask: false)
        };
        if (catalog.Scripts.Any(script => script.ExtensionId == MaaExtensionId))
        {
            var content = blobs.PersistContent(File.ReadAllBytes(Path.Combine(ScriptRoot(_instance), MaaConfigurationPath)), default);
            trees.Add(MaaExtensionId, new(FileObjectKind.File, [new("", FileObjectKind.File, content.SizeBytes, content.Sha256)]));
        }
        var definitions = catalog.Scripts.Where(script => !script.AdapterResources.IsEmpty).ToDictionary(script => script.Id);
        foreach (var binding in catalog.Bindings.Where(binding => definitions.ContainsKey(binding.ScriptId)))
        {
            var script = definitions[binding.ScriptId];
            var resource = script.AdapterResources.Single();
            var change = new ConfigurationRevisionChange(new(binding.Id, resource.ResourceId), 0, binding.Revision,
                AdapterConfigurationPolicy.Contract(script, resource), trees[script.ExtensionId!], ConfigurationUpdateKind.Manual);
            var batch = new ConfigurationRevisionBatch([change]);
            using var prepared = revisions.Prepare(batch);
            revisions.Commit(ProfileSnapshotService.Revisions.Identity(Guid.NewGuid(), "debug:fixture", batch), prepared, _intent.RequestedAt);
        }
    }

    private (ImmutableArray<EmulatorGroup>, ImmutableArray<ManagedEmulatorInstance>) CreateEmulators(string root)
    {
        EmulatorVendor[] vendors = [EmulatorVendor.Mumu, EmulatorVendor.LdPlayer, EmulatorVendor.BlueStacks];
        string[] labels = ["MuMu", "雷电", "BlueStacks"];
        int[] sizes = Heavy ? [8, 7, 6, 6, 5, 4, 4, 3, 3, 2, 2, 1, 1, 0] : [0, 1, 2, 4, 6];
        var groups = sizes.Select((_, index) => new EmulatorGroup(Id(7, index), 1, index < 3 ? vendors[index] : EmulatorVendor.Adb,
            index < 3 ? labels[index] : $"ADB 示例组 {index - 2}", index % 4 == 0 ? "模拟器说明" : "", index)).ToImmutableArray();
        var emulators = groups.SelectMany((group, index) => Enumerable.Range(0, sizes[index]).Select(number =>
        {
            var ordinal = index * 10 + number;
            var identity = group.Vendor == EmulatorVendor.Adb
                ? new EmulatorIdentification(Endpoint: $"192.0.2.{ordinal - 19}:5555")
                : new EmulatorIdentification("debug-simulator", group.Vendor.ToString().ToLowerInvariant(), root,
                    number.ToString(CultureInfo.InvariantCulture), Digest($"target-{ordinal}"), Digest($"generation-{ordinal}"));
            return new ManagedEmulatorInstance(Id(8, ordinal), group.Id, 1, $"{group.DisplayName} {number + 1}", "", number, identity);
        })).ToImmutableArray();
        return (groups, emulators);
    }

    private NotificationConfigDocument WriteNotifications()
    {
        NotificationWebhookKind[] types = [NotificationWebhookKind.Feishu, NotificationWebhookKind.Wecom, NotificationWebhookKind.Discord];
        string[] names = ["飞书", "企微", "Discord", "SMTP"];
        var tasks = Enumerable.Range(0, Heavy ? 18 : 4).Select(index => new NotificationConfigTask(Id(9, index), 1,
            $"{names[index % 4]} 示例 {index + 1}", index == 1 ? "离线投递显示样本" : "", index % 4 == 3 ? NotificationTaskKind.Smtp : NotificationTaskKind.Webhook,
            index % 4 != 3, Id(10, index))).ToImmutableArray();
        var channels = tasks.Select((task, index) => new NotificationConfigChannel(task.ChannelId,
            NotificationChannelConfiguration.Default with
            {
                WebhookKind = types[index % 4 % 3], WebhookTemplate = $"https://notify-{index}.example.invalid/webhook",
                SmtpHost = "mail.example.invalid", SmtpFrom = "debug@example.invalid", SmtpTo = "sample@example.invalid"
            }, new Dictionary<string, Guid>())).ToImmutableArray();
        var document = new NotificationConfigDocument(1, Heavy ? 30 : 10, tasks, channels, []);
        File.WriteAllBytes(Path.Combine(_layout.Config, NotificationConfigDocument.FileName), RuntimeDocumentFile.Encode(document));
        return document;
    }

    private void WriteDeliveries(NexusStateDatabase database, NotificationConfigDocument notifications)
    {
        var total = Heavy ? 450 : 27;
        int[] weights = Heavy ? [13, 26, 31, 35, 31, 28, 36, 33, 25, 28, 32, 37, 31, 24, 30] : [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1];
        var baseline = weights.SelectMany((weight, day) => Enumerable.Repeat(day, weight)).ToArray();
        var extra = Enumerable.Range(1, 14).SelectMany(day => new[] { day, day }).ToArray();
        _random.Shuffle(extra);
        var days = baseline.Concat(extra).Take(total);
        var deliveries = days.Select((day, index) =>
        {
            var task = notifications.Tasks[_random.Next(notifications.Tasks.Length)];
            var at = EndTime(day, _random.Next(8 * 60, 23 * 60)).ToString("O", CultureInfo.InvariantCulture);
            var failed = _random.Next(100) < (day is 2 or 3 ? 23 : 8);
            return (Id: Id(18, index).ToString("D"), TaskId: task.Id, At: at, State: failed ? "Failed" : "Succeeded");
        });
        foreach (var batch in deliveries.Chunk(256))
            database.Write((connection, transaction) =>
            {
                foreach (var (id, task, at, state) in batch)
                {
                    DatabaseConnections.Execute(connection, transaction, "INSERT INTO operations(operation_id,subject_id,request_digest,operation_kind,status,created_at,initial_journal_id) VALUES($0,'debug:fixture',$1,'notification.delivery','completed',$2,NULL);",
                        id, new string('0', 64), at);
                    DatabaseConnections.Execute(connection, transaction, """
                        INSERT INTO notification_deliveries(operation_id,source_operation_id,task_id,payload_json,status,updated_at)
                        VALUES($0,$0,$1,'{}',$2,$3);
                        """, id, task.ToString("D"), state, at);
                }
                return 0;
            }, durable: false);
    }

    private DateOnly Today => DateOnly.FromDateTime(_intent.RequestedAt.LocalDateTime);

    private DateTimeOffset EndTime(int daysAgo, int minute)
    {
        var date = Today.AddDays(-daysAgo);
        var start = ScheduleMinutePolicy.LocalDayStart(date, TimeZoneInfo.Local);
        return daysAgo == 0 ? start.AddTicks((_intent.RequestedAt - start).Ticks * minute / (24 * 60)) : start.AddMinutes(minute);
    }

    private Guid Id(int kind, int index)
    {
        Span<byte> value = stackalloc byte[16];
        value.Clear();
        BinaryPrimitives.WriteInt32BigEndian(value, unchecked(_intent.Seed * 16777619 ^ (kind << 16) ^ index));
        BinaryPrimitives.WriteInt32BigEndian(value[4..], _intent.Seed);
        BinaryPrimitives.WriteInt32BigEndian(value[8..], kind);
        value[15] = 1;
        return new(value, bigEndian: true);
    }

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
