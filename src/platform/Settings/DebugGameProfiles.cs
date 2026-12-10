using NexusPipeline.Platform.Execution;

namespace NexusPipeline.Platform.Settings;

internal enum DebugRunResult { Succeeded, Partial, Failed, TimedOut, UpdateRequired, DeviceUnavailable, Recovered }

internal static class DebugGameProfiles
{
    private sealed record Game(string Client, string ExtensionId, string[] Tasks, string Progress, string Rewards, bool Android);
    private const int OriginalGameCount = 5;

    private static readonly Game[] Games =
    [
        new("MAA", "maa-framework", ["启动登录", "公开招募", "基建换班", "理智刷本 1-7", "信用采购", "周常剿灭"],
            "理智 126 → 6，关卡 1-7 连续代理 20 次", "掉落固源岩 ×28，领取日常任务奖励", Android: true),
        new("BetterGI", "bettergi", ["登录并切换账号", "浓缩树脂", "探索派遣", "每日委托", "祝圣秘境", "尘歌壶采购"],
            "树脂 160 → 0，完成 4 轮祝圣秘境", "领取凯瑟琳每日奖励，圣遗物 ×8", Android: false),
        new("March7th", "march7th", ["启动并登录", "每日实训", "拟造花萼", "模拟宇宙", "领取实训奖励", "历战余响"],
            "开拓力 240 → 0，拟造花萼 4 轮，模拟宇宙首领战结束", "领取沉浸奖励和里程 ×600", Android: true),
        new("OK-WW", "okww", ["启动并检查版本", "领取活跃度", "无音区清体", "声骸巡检", "领取电台奖励", "挑战全息战略"],
            "结晶波片 240 → 0，无音区连续挑战 4 次", "领取活跃度奖励，收录五星声骸 ×3", Android: false),
        new("MAA", "maa-framework", ["启动登录", "检查代理编队", "资源检查", "剿灭委托", "领取周常奖励", "集成战略"],
            "剿灭委托 400/400，周合成玉进度 1800/1800", "领取剿灭周常奖励，保留今天的理智药", Android: true),
        new("MaaEnd 明日方舟：终末地", "maaend", ["启动并登录", "基质采集", "据点物资巡检", "协议空间", "领取日常奖励", "基建调度"],
            "完成 3 轮协议空间并登记掉落", "领取活跃度奖励，回收据点物资", Android: false),
        new("MaaStellaSora 星塔旅人", "maas", ["启动并登录", "旅人互动", "每日商店", "爬塔", "领取任务奖励", "灾厄幸存者"],
            "完成本轮爬塔并保存结算进度", "领取任务奖励与爬塔掉落", Android: true),
        new("BAAH 蔚蓝档案", "baah", ["启动并登录", "咖啡厅互动", "课程表", "任务扫荡", "领取日常奖励", "悬赏通缉"],
            "按任务清单完成扫荡并清理剩余体力", "领取每日任务及咖啡厅收益", Android: true),
        new("绝区零一条龙", "zzzonedragon", ["启动并登录", "录像店营业", "咖啡与刮刮卡", "实战模拟室", "领取丽都日常奖励", "恶名狩猎"],
            "完成模拟室训练并消耗今日电量", "领取丽都日常活跃度及训练材料", Android: false),
        new("OK-NTE 异环", "oknte", ["启动并登录", "检查城市日程", "巡检日常清单", "素材挑战", "领取日常奖励", "经营收益巡检"],
            "按日常配置完成已选素材挑战", "汇总挑战掉落并领取日常奖励", Android: false)
    ];

    internal static readonly string[] Names =
    [
        "MAA 明日方舟 · 日常全清",
        "BetterGI 原神 · 每日委托与体力",
        "March7th 崩铁 · 模拟宇宙与清体",
        "OK-WW 鸣潮 · 声骸与日常巡检",
        "MAA 明日方舟 · 肉鸽与剿灭周常",
        "明日方舟 · 国际服剿灭与集成战略长时托管（多账号切换、跨区服签到、资源上限巡检、活动兑换与夜间自动补录）",
        "BetterGI 原神 · 新账号教程联调",
        "MAA 明日方舟 · 台服公开招募巡检",
        "BetterGI 原神 · 亚服每日委托补签",
        "March7th 崩铁 · 拟造花萼补给号",
        "OK-WW 鸣潮 · 亚服电台与活跃度",
        "MAA 明日方舟 · 国服剿灭代理",
        "MAA 明日方舟 · 日服基建双班轮换",
        "BetterGI 原神 · 世界任务与采集",
        "March7th 崩铁 · 位面饰品提取",
        "OK-WW 鸣潮 · 周本材料清单",
        "MAA 明日方舟 · 理智调度与信用清单",
        "MAA 明日方舟 · 活动商店周末补领",
        "BetterGI 原神 · 洞天宝钱巡检",
        "March7th 崩铁 · 信用点与实训",
        "OK-WW 鸣潮 · 日服无音区",
        "MAA 明日方舟 · 合约演习预约",
        "MAA 明日方舟 · 日常理智与作战记录",
        "BetterGI 原神 · 祝圣秘境联机号",
        "March7th 崩铁 · 差分宇宙周期清算",
        "OK-WW 鸣潮 · 残象素材路线",
        "MAA 明日方舟 · 碳素本周一补刷",
        "MAA 明日方舟 · 美服基建与信用采购",
        "BetterGI 原神 · 突破素材与锻造",
        "March7th 崩铁 · 千星纪游材料清单"
    ];

    internal static int Priority(string extensionId)
    {
        var index = Array.FindIndex(Games, game => game.ExtensionId == extensionId);
        return index < 0 ? int.MaxValue : index;
    }

    internal static string Name(int script, string? extensionId)
    {
        if (extensionId is null || extensionId.StartsWith("debug-plugin-", StringComparison.Ordinal) || For(script).ExtensionId == extensionId)
            return Names[script];
        var game = For(script, extensionId);
        return $"{game.Client} · {game.Tasks[3]}与{game.Tasks[4]} · {script + 1:D2}";
    }

    internal static bool UsesAndroid(int script, string? extensionId) => For(script, extensionId).Android;

    internal static IReadOnlyList<ExecutionTaskView> Tasks(int script, DebugRunResult? result, bool running) =>
        Tasks(script, result, running, null);

    internal static IReadOnlyList<ExecutionTaskView> Tasks(int script, DebugRunResult? result, bool running, string? extensionId, bool extraTask = false)
    {
        var game = For(script, extensionId);
        return game.Tasks.Select((title, index) =>
        {
            var (state, completion, reason) = TaskOutcome(index == 5 && extraTask ? 2 : index, result, running);
            return new ExecutionTaskView($"task-{index + 1}", title, index != 5 || extraTask, true, index == 0 ? [] : ["task-1"], state, reason)
            {
                WorkflowRole = index == 0 ? "technical" : "business",
                CompletionKind = completion
            };
        }).ToArray();
    }

    internal static (string[] Output, string? Error, string ExitCode) Log(int script, DebugRunResult result, bool rich) =>
        Log(script, result, rich, null);

    internal static (string[] Output, string? Error, string ExitCode) Log(int script, DebugRunResult result, bool rich, string? extensionId)
    {
        var game = For(script, extensionId);
        var attach = game.Android
            ? "ADB 连接 192.0.2.11:5555，已选择模拟器画面输入"
            : "绑定游戏窗口句柄 0x0007059C，启用前台图像识别";
        var readiness = "分辨率 1920×1080，OCR 识别主界面锚点，置信度 0.98";
        var error = result switch
        {
            DebugRunResult.Partial => $"{game.Tasks[4]}：奖励面板请求超时，已保留其余模块结果",
            DebugRunResult.Failed => $"{game.Tasks[3]}：网络重连 3 次后仍停在加载界面，检查点已保存",
            DebugRunResult.TimedOut => $"{game.Tasks[3]}：120 秒未收到新进度，已终止脚本进程",
            DebugRunResult.UpdateRequired => "检测到客户端新版本更新弹窗，资源校验未完成，停止进入战斗",
            DebugRunResult.DeviceUnavailable => "ADB 192.0.2.11:5555 无响应，设备重连 3 次达到上限",
            _ => null
        };
        var output = result switch
        {
            DebugRunResult.DeviceUnavailable => new[] { $"{game.Client} 正在重连 ADB 设备 192.0.2.11:5555", "分辨率与 OCR 检查等待设备上线", "已关闭连接探测，保留原任务队列" },
            DebugRunResult.UpdateRequired => [attach, "分辨率 1920×1080，OCR 识别到版本更新确认框", "截图留存后暂停当前任务队列"],
            _ when rich => [attach, readiness, $"[1/4] {game.Tasks[1]}：已进入功能页",
                $"[2/4] {game.Tasks[2]}：已检查资源余额和活动状态",
                $"[3/4] {game.Tasks[3]}：{(error is null ? game.Progress : "已提交当前关卡，等待结果回执")}",
                $"[4/4] {game.Tasks[4]}：{(error is null ? game.Rewards : "写入可恢复的任务检查点")}"],
            _ => [attach, readiness, $"{game.Tasks[3]}：{(error is null ? game.Progress : "等待关卡结果，已记录任务检查点")}"]
        };
        var exitCode = result switch
        {
            DebugRunResult.Succeeded or DebugRunResult.Recovered or DebugRunResult.Partial => "0",
            DebugRunResult.TimedOut => "124",
            _ => "1"
        };
        return (output, error, exitCode);
    }

    private static (string State, string? Completion, string? Reason) TaskOutcome(int index, DebugRunResult? result, bool running) =>
        (index, result, running) switch
        {
            (5, _, _) => ("unknown", null, null),
            (0, null, true) => ("succeeded", null, "adapter_business_tasks_succeeded"),
            (1, null, true) => ("running", null, null),
            (_, null, _) => ("unknown", null, null),
            (0, DebugRunResult.DeviceUnavailable or DebugRunResult.UpdateRequired, _) => ("failed", null, "adapter_business_task_failed"),
            (_, DebugRunResult.DeviceUnavailable or DebugRunResult.UpdateRequired, _) => ("unknown", "notExecuted", "adapter_task_not_executed"),
            (1, _, _) => ("succeeded", "satisfied", "adapter_business_tasks_succeeded"),
            (4, DebugRunResult.Partial, _) => ("partial", null, "adapter_business_task_partial"),
            (3, DebugRunResult.Failed or DebugRunResult.TimedOut, _) => ("failed", null, "adapter_business_task_failed"),
            (4, DebugRunResult.Failed or DebugRunResult.TimedOut, _) => ("unknown", "notExecuted", "adapter_task_not_executed"),
            (4, DebugRunResult.Recovered, _) => ("succeeded", "inapplicable", null),
            _ => ("succeeded", null, "adapter_business_tasks_succeeded")
        };

    private static Game For(int script) => Games[script switch
    {
        < 5 => script,
        5 => 4,
        6 => 1,
        _ => (script - 7) % OriginalGameCount
    }];

    private static Game For(int script, string? extensionId)
    {
        var original = For(script);
        if (extensionId is null || extensionId.StartsWith("debug-plugin-", StringComparison.Ordinal) || original.ExtensionId == extensionId)
            return original;
        var index = Priority(extensionId);
        return index != int.MaxValue ? Games[index] :
            new(extensionId, extensionId, ["启动并连接", "检查环境", "读取任务配置", "执行专项任务", "核对任务结果", "归档运行报告"],
                "已完成本轮选定任务并保存进度", "已核对任务结果并保存回执", Android: false);
    }
}
