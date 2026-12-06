import type { ExecutionPreview } from '../control/execution';
import type { AutomationBundle } from '../control/wire.generated';
import { locale, registerMessages, t } from '../app/locale';

export type PlanTargetKind = 'queue' | 'script';

interface PlanAccount {
  ordinal?: number;
  bindingId: string;
  scriptId: string;
  userId: string;
  reasonCode: string;
  state: 'ready' | 'attention' | 'blocked';
  skipped: boolean;
  reason: string;
  successfulRunsToday?: number;
  maximumSuccessfulRunsPerDay?: number;
}

const reasons: Record<string, string> = {
  execution_binding_missing: '账号绑定已移除，请重新选择账号绑定。',
  execution_user_missing: '账号已移除，请重新选择账号。',
  execution_inputs_required: '需要检查运行所需的文件与配置。',
  execution_has_runnable_items: '此计划包含可运行的任务。',
  execution_group_partial: '此组仅有部分账号符合运行条件。',
  execution_extension_provider_unavailable: '专项插件的执行能力不可用，请检查插件是否已安装并启用。',
  execution_configuration_resource_limit: '配置资源超过数量上限，请减少此脚本实例声明的配置资源。',
  execution_mumu_discovery_required: '请先在目标设置中检测并选择 MuMu 模拟器实例。',
  execution_provider_configuration_unavailable: '专项插件配置不可用，请在账号与配置中检查此绑定。',
  execution_input_unavailable: '无法准备运行输入，请检查脚本实例的程序路径、配置来源和目标设置。',
  execution_journal_capacity_exceeded: '计划超出单次运行容量，请减少任务或拆分队列。',
  automation_queue_mixed_run_modes: '队列混用了标准运行和长时运行脚本，请将其中一类移到另一个队列。',
  configuration_owner_changed: '配置与当前脚本或账号绑定不匹配，请重新保存此绑定的配置。',
  configuration_adapter_owner_unbound: '配置与当前脚本或账号绑定不匹配，请重新保存此绑定的配置。',
  configuration_provider_owner_unbound: '配置与当前脚本或账号绑定不匹配，请重新保存此绑定的配置。',
  configuration_generic_definition_unbound: '配置与当前脚本或账号绑定不匹配，请重新保存此绑定的配置。',
  configuration_adapter_resource_unbound: '配置资源与脚本声明不匹配，请检查脚本配置路径并重新保存绑定配置。',
  configuration_adapter_source_missing: '配置资源与脚本声明不匹配，请检查脚本配置路径并重新保存绑定配置。',
  configuration_run_task_resource_missing: '配置资源与脚本声明不匹配，请检查脚本配置路径并重新保存绑定配置。',
  configuration_provider_declaration_coverage: '配置资源与脚本声明不匹配，请检查脚本配置路径并重新保存绑定配置。',
  configuration_generic_path_invalid: '配置资源与脚本声明不匹配，请检查脚本配置路径并重新保存绑定配置。',
  configuration_document_empty: '配置文件无法用于任务选择，请修复文件格式后重新导入。',
  configuration_document_invalid: '配置文件无法用于任务选择，请修复文件格式后重新导入。',
  configuration_span_invalid: '配置文件无法用于任务选择，请修复文件格式后重新导入。',
  configuration_document_duplicate_key: '配置文件无法用于任务选择，请修复文件格式后重新导入。',
  configuration_yaml_reference_unsupported: '配置文件无法用于任务选择，请修复文件格式后重新导入。',
  configuration_yaml_key_unsupported: '配置文件无法用于任务选择，请修复文件格式后重新导入。',
  configuration_number_invalid: '配置文件无法用于任务选择，请修复文件格式后重新导入。',
  configuration_resource_opaque: '配置文件无法用于任务选择，请修复文件格式后重新导入。',
  configuration_document_limit: '配置文件超出大小或结构限制，请精简文件后重新导入。',
  configuration_document_node_limit: '配置文件超出大小或结构限制，请精简文件后重新导入。',
  configuration_scalar_limit: '配置文件超出大小或结构限制，请精简文件后重新导入。',
  configuration_read_set_limit: '配置文件超出大小或结构限制，请精简文件后重新导入。',
  configuration_selector_not_found: '任务选择规则无法匹配配置，请检查脚本声明与绑定配置。',
  configuration_selector_ambiguous: '任务选择规则无法匹配配置，请检查脚本声明与绑定配置。',
  configuration_patch_absence_invalid: '任务选择规则无法匹配配置，请检查脚本声明与绑定配置。',
  configuration_patch_expected_mismatch: '任务选择规则无法匹配配置，请检查脚本声明与绑定配置。',
  configuration_address_invalid: '配置来源已失效或有变更，请重新打开并保存此绑定的配置。',
  configuration_contract_invalid: '配置来源已失效或有变更，请重新打开并保存此绑定的配置。',
  configuration_instance_selection_required: '配置来源已失效或有变更，请重新打开并保存此绑定的配置。',
  configuration_source_changed: '配置来源已失效或有变更，请重新打开并保存此绑定的配置。',
  configuration_revision_conflict: '配置来源已失效或有变更，请重新打开并保存此绑定的配置。',
  execution_inputs_verified: '符合当前运行条件',
  execution_capture_runtime_unbound: '截图助手校验失败，请检查 Host 安装文件。',
  execution_binding_disabled: '账号绑定未启用',
  execution_run_days_exhausted: '运行天数已用完',
  execution_daily_success_limit: '今日成功运行次数已达上限',
  execution_extension_disabled: '专项插件未启用',
  configuration_original_lost: '脚本实例配置丢失，请重新编辑或导入。',
  configuration_recovery_pending: '此脚本实例的配置还在恢复。',
  execution_queue_dependency_not_successful: '前置任务未满足成功条件',
  execution_no_enabled_bindings: '没有可用的账号绑定，请启用账号及其脚本实例。',
  execution_script_missing: '脚本实例不存在',
  execution_queue_missing: '调度队列不存在',
  execution_no_runnable_targets: '此计划没有可执行的任务。',
  configuration_required: '此脚本实例尚未保存配置。',
  configuration_access_denied: '此脚本实例的配置资源缺少写入权限，无法应用任务选择。',
  execution_queue_empty: '此计划没有可执行的任务。'
};

const nextSteps: Record<string, string> = {
  execution_input_unavailable: '修正脚本路径、配置或目标后，重新检查运行计划。',
  execution_extension_provider_unavailable: '在插件中心检查专项插件及其执行能力。',
  execution_journal_capacity_exceeded: '在计划与队列中减少任务或拆分队列。',
  automation_queue_mixed_run_modes: '在计划与队列中按运行模式拆分脚本。',
  execution_daily_success_limit: '今天无需重复运行，可等到下次计划。',
  execution_extension_disabled: '在插件中心启用对应的专项插件后重新检查。',
  execution_binding_disabled: '在账号与配置中核对该脚本实例的绑定状态。',
  configuration_original_lost: '在账号与配置中重新编辑或导入该绑定的配置。',
  configuration_required: '在账号与配置中完成该绑定的配置。',
  configuration_access_denied: '检查脚本的配置资源写入声明，或重新绑定可写的配置来源。',
  configuration_recovery_pending: '在系统诊断中查看配置恢复状态，恢复后重新检查。'
};

export function planReason(code: string): string {
  return t(Object.hasOwn(reasons, code) ? reasons[code] : '无法检查运行条件，请查看系统诊断。');
}

export function planAccounts(preview: ExecutionPreview): PlanAccount[] {
  return [...preview.items].sort((left, right) => left.ordinal - right.ordinal).map((item) => {
    const { disposition, successfulRunsToday: successes, maximumSuccessfulRunsPerDay: maximum } = item;
    const reason = planReason(item.reasonCode);
    const count =
      item.reasonCode === 'execution_daily_success_limit' && successes != null && maximum != null
        ? locale.value === 'zh-CN'
          ? `（${successes}/${maximum}）`
          : ` (${successes}/${maximum})`
        : '';
    return {
      ordinal: item.ordinal,
      bindingId: item.bindingId,
      scriptId: item.scriptId,
      userId: item.userId,
      reasonCode: item.reasonCode,
      state: disposition === 'runnable' ? 'ready' : disposition === 'skipped' ? 'attention' : 'blocked',
      skipped: disposition === 'skipped',
      reason: reason + count,
      ...(successes == null ? {} : { successfulRunsToday: successes }),
      ...(maximum == null ? {} : { maximumSuccessfulRunsPerDay: maximum })
    };
  });
}

interface PlanGroup {
  order: number;
  scriptId: string;
  name: string;
  round?: number;
  members: PlanAccount[];
  dependencies: { order: number; name: string }[];
  dependencySkipped: boolean;
  reasonCode: string | null;
  state: PlanAccount['state'];
}

export function planGroups(preview: ExecutionPreview, bundle: AutomationBundle | undefined, targetKind: PlanTargetKind, targetId: string): PlanGroup[] {
  const queue = targetKind === 'queue' ? bundle?.queues.find(item => item.id === targetId) : undefined;
  const declared = targetKind === 'queue' ? preview.groups : preview.reasonCode === 'execution_script_missing'
    ? [] : [{ scriptId: targetId, reasonCode: preview.reasonCode }];
  const accounts = new Map<string, PlanAccount[]>();
  for (const account of planAccounts(preview)) {
    const matching = accounts.get(account.scriptId);
    if (matching) matching.push(account);
    else accounts.set(account.scriptId, [account]);
  }
  const disabled = new Map<string, PlanAccount[]>();
  for (const binding of preview.disabledBindings) {
    const reasonCode = 'execution_binding_disabled';
    const account: PlanAccount = { ...binding, reasonCode, state: 'attention', skipped: true, reason: planReason(reasonCode) };
    const matching = disabled.get(binding.scriptId);
    if (matching) matching.push(account);
    else disabled.set(binding.scriptId, [account]);
  }
  const repetitions = new Map<string, number>();
  for (const { scriptId } of declared) repetitions.set(scriptId, (repetitions.get(scriptId) ?? 0) + 1);
  const prerequisites = new Map<string, ReadonlySet<string>>();
  for (const item of queue?.successDependencies ?? [])
    if (!prerequisites.has(item.scriptId)) prerequisites.set(item.scriptId, new Set(item.requiredScriptIds));
  const names = new Map(bundle?.scripts.map(item => [item.id, item.name]));
  const groups: PlanGroup[] = [];
  const priorGroups = new Map<string, PlanGroup[]>();
  for (const descriptor of declared) {
    const id = descriptor.scriptId;
    const instances = repetitions.get(id)!;
    const previous = priorGroups.get(id) ?? [];
    const prior = previous.length;
    const matching = accounts.get(id) ?? [];
    const size = matching.length / instances;
    const selected = matching.slice(prior * size, (prior + 1) * size);
    const members = targetKind === 'queue' ? [...selected, ...(disabled.get(id) ?? [])] : [
      ...selected.filter(item => item.reasonCode !== 'execution_binding_disabled'),
      ...selected.filter(item => item.reasonCode === 'execution_binding_disabled')
    ];
    const dependencies: PlanGroup['dependencies'] = [];
    for (const required of prerequisites.get(id) ?? [])
      for (const { order, name } of priorGroups.get(required) ?? []) dependencies.push({ order, name });
    dependencies.sort((left, right) => left.order - right.order);
    const group = { order: groups.length + 1, scriptId: id, name: names.get(id) ?? id,
      ...(instances > 1 ? { round: prior + 1 } : {}), members, dependencies, state: planState(members),
      dependencySkipped: selected.some(item => item.reasonCode === 'execution_queue_dependency_not_successful'),
      reasonCode: descriptor.reasonCode };
    previous.push(group);
    priorGroups.set(id, previous);
    groups.push(group);
  }
  return groups;
}

export function planState(accounts: readonly PlanAccount[]): PlanAccount['state'] {
  if (
    !accounts.length ||
    (accounts.every((item) => item.state !== 'ready') && accounts.some((item) => item.state === 'blocked'))
  )
    return 'blocked';
  return accounts.some((item) => item.state !== 'ready') ? 'attention' : 'ready';
}

export const planLabel = (state: PlanAccount['state']) =>
  t(state === 'ready' ? '可正常运行' : state === 'attention' ? '需要留意' : '无法运行');
export const planTone = (state: PlanAccount['state']) =>
  state === 'ready' ? 'success' : state === 'attention' ? 'warning' : 'danger';
export const planAccountLabel = (account: PlanAccount) => t(account.skipped ? '将跳过' : account.state === 'ready' ? '可运行' : '无法运行');
export const planNextStep = (code: string) => Object.hasOwn(nextSteps, code) ? t(nextSteps[code]) : '';
export const planRound = (round: number) => t('第 {number} 轮').replace('{number}', String(round));
export const planDependency = (order: number, name: string) => t('第 {number} 组「{name}」').replace('{number}', String(order)).replace('{name}', name);

export const completionLabels: Record<ExecutionPreview['completionAction'], string> = {
  none: '', shutdown: '关机', hibernate: '休眠', restart: '重启', exit: '退出程序'
};

registerMessages({
  '账号绑定已移除，请重新选择账号绑定。': 'The account binding was removed. Select an account binding again.',
  '账号已移除，请重新选择账号。': 'The account was removed. Select an account again.',
  '需要检查运行所需的文件与配置。': 'The required files and configuration need to be checked.',
  '此计划包含可运行的任务。': 'This plan has runnable tasks.',
  '此组仅有部分账号符合运行条件。': 'Only some accounts in this group are eligible to run.',
  '专项插件的执行能力不可用，请检查插件是否已安装并启用。': 'The specialized plugin’s execution provider is unavailable. Check that the plugin is installed and enabled.',
  '配置资源超过数量上限，请减少此脚本实例声明的配置资源。': 'This script instance declares too many configuration resources. Reduce the number of resources.',
  '请先在目标设置中检测并选择 MuMu 模拟器实例。': 'Detect and select a MuMu emulator instance in the target settings.',
  '专项插件配置不可用，请在账号与配置中检查此绑定。': 'The specialized plugin configuration is unavailable. Check this binding in Accounts and Configuration.',
  '无法准备运行输入，请检查脚本实例的程序路径、配置来源和目标设置。': 'Run inputs could not be prepared. Check the script instance’s executable path, configuration source, and target settings.',
  '计划超出单次运行容量，请减少任务或拆分队列。': 'The plan exceeds the capacity of one run. Reduce the task count or split the queue.',
  '队列混用了标准运行和长时运行脚本，请将其中一类移到另一个队列。': 'This queue mixes standard and long-running scripts. Move one run mode to a separate queue.',
  '配置与当前脚本或账号绑定不匹配，请重新保存此绑定的配置。': 'The configuration does not match the current script or account binding. Save the binding’s configuration again.',
  '配置资源与脚本声明不匹配，请检查脚本配置路径并重新保存绑定配置。': 'The configuration resources do not match the script declarations. Check the configuration paths and save the binding configuration again.',
  '配置文件无法用于任务选择，请修复文件格式后重新导入。': 'The configuration file cannot be used for task selection. Correct the file format and import it again.',
  '配置文件超出大小或结构限制，请精简文件后重新导入。': 'The configuration exceeds size or structure limits. Simplify the file and import it again.',
  '任务选择规则无法匹配配置，请检查脚本声明与绑定配置。': 'Task selection rules could not match the configuration. Check the script declarations and the binding configuration.',
  '配置来源已失效或有变更，请重新打开并保存此绑定的配置。': 'The configuration source changed or is invalid. Reopen and save this binding’s configuration.',
  '修正脚本路径、配置或目标后，重新检查运行计划。': 'Correct the script path, configuration, or target, then check the run plan again.',
  '在插件中心检查专项插件及其执行能力。': 'Check the specialized plugin and its execution capability in Extensions.',
  '在计划与队列中减少任务或拆分队列。': 'Reduce the task count or split the queue in Schedules & queues.',
  '在计划与队列中按运行模式拆分脚本。': 'Separate the scripts by run mode in Schedules & queues.',
  '无法检查运行条件，请查看系统诊断。': 'Run conditions could not be checked. See System Diagnostics.',
  休眠: 'Hibernate',
  重启: 'Restart',
  退出程序: 'Exit application',
  运行完成操作: 'After completion',
  符合当前运行条件: 'Eligible under current conditions',
  '截图助手校验失败，请检查 Host 安装文件。': 'The capture helper failed verification. Check the Host installation files.',
  账号绑定未启用: 'The account binding is disabled',
  运行天数已用完: 'No run days remain',
  今日成功运行次数已达上限: 'The daily successful-run limit has been reached',
  专项插件未启用: 'The specialized plugin is disabled',
  '脚本实例配置丢失，请重新编辑或导入。': 'The script instance lost its configuration. Edit or import it again.',
  '此脚本实例的配置还在恢复。': 'This script instance still has configuration recovery pending.',
  前置任务未满足成功条件: 'A prerequisite has not succeeded',
  '没有可用的账号绑定，请启用账号及其脚本实例。':
    'No eligible account bindings. Enable an account and its script.',
  脚本实例不存在: 'The script instance is unavailable',
  调度队列不存在: 'The dispatch queue is unavailable',
  '此脚本实例尚未保存配置。': 'This script instance has no saved configuration.',
  '此脚本实例的配置资源缺少写入权限，无法应用任务选择。':
    'Task selection requires write access to this script instance’s configuration resource.',
  '此计划没有可执行的任务。': 'This plan has no executable tasks.',
  '在计划与队列中加入脚本实例，再重新检查。': 'Add a script instance in Plans and Queues, then check again.',
  可正常运行: 'Ready',
  可运行: 'Runnable',
  需要留意: 'Needs attention',
  无法运行: 'Blocked',
  将跳过: 'Will skip',
  本次全部跳过: 'All entries will skip',
  '处理阻断项后重新检查计划。': 'Resolve the blocked entries and check the plan again.',
  账号运行顺序: 'Account execution order',
  脚本组顺序: 'Script group order',
  计划状态汇总: 'Plan status summary',
  需以下脚本组全部成功: 'Requires these script groups to succeed',
  未满足: 'Not met',
  '前置成功条件未满足，受影响的账号将跳过。': 'The prerequisite is not met. Affected accounts will be skipped.',
  尚未绑定账号: 'No account bindings',
  '请在账号与配置中添加绑定。': 'Add a binding in Accounts and Configuration.',
  '第 {number} 轮': 'Round {number}',
  '第 {number} 组「{name}」': 'Group {number} · {name}',
  '今天无需重复运行，可等到下次计划。': 'No repeat run is needed today. Wait for the next scheduled run.',
  '在插件中心启用对应的专项插件后重新检查。': 'Enable the specialized extension in Extensions, then check again.',
  '在账号与配置中核对该脚本实例的绑定状态。': 'Check the script’s binding in Accounts and Configuration.',
  '在账号与配置中重新编辑或导入该绑定的配置。': 'Edit or import the binding’s configuration in Accounts and Configuration.',
  '在账号与配置中完成该绑定的配置。': 'Finish the binding’s configuration in Accounts and Configuration.',
  '检查脚本的配置资源写入声明，或重新绑定可写的配置来源。':
    'Check the script’s configuration write permissions or bind a writable configuration source.',
  '在系统诊断中查看配置恢复状态，恢复后重新检查。': 'Check recovery in System Diagnostics, then check the plan again.',
  原因: 'Reason',
  运行计划检查: 'Run plan check',
  '当前检查通过，各账号符合运行条件。': 'The check passed. All accounts are eligible.',
  '部分任务将跳过或存在需要留意的事项，请查看下方原因。':
    'Some tasks will be skipped or need attention. Review the reasons below.',
  '当前没有可正常执行的计划，请先处理下方问题。': 'No runnable plan is available. Resolve the issues below.',
  '当前任务将被终止；如果这是调度队列，后续任务也不会继续执行。确定取消吗？':
    'The current task will be terminated. If this is a queue, subsequent tasks will not run. Cancel it?'
});
