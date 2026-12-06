import type {
  AutomationBundle,
  AutomationTarget,
  AutomationBindingPolicyOverrides,
  ControlAutomationChange,
  ControlAutomationImport,
  AutomationPathsPortablePath,
  EmulatorCatalogIdentification,
  ConfigurationSelectorAccess
} from './wire.generated';
import {
  arrayValue,
  booleanValue,
  boundedInteger,
  ControlFailure,
  dateValue,
  enumValue,
  integerValue,
  objectValue,
  stringValue
} from './client';

type Script = AutomationBundle['scripts'][number];
type Binding = AutomationBundle['bindings'][number];
const strings = (value: unknown) => arrayValue(value, stringValue);
const optional = <T>(row: Record<string, unknown>, key: string, decode: (value: unknown) => T): { [key: string]: T } =>
  row[key] === undefined ? {} : { [key]: decode(row[key]) };
const days = (value: unknown) => boundedInteger(value, -1, 36500);

export function emulatorIdentification(value: unknown): EmulatorCatalogIdentification {
  const identity = objectValue(value);
  const text = (key: keyof EmulatorCatalogIdentification) =>
    identity[key] == null ? {} : { [key]: stringValue(identity[key]) };
  return { ...text('extensionId'), ...text('providerId'), ...text('installPath'), ...text('nativeSelector'),
    ...text('targetId'), ...text('generation'), ...text('endpoint'), ...text('adbPath') };
}

export function acceptedCatalogRevision(value: unknown, change: Pick<ControlAutomationChange, 'operationId' | 'expectedCatalogRevision'>): number {
  const result = objectValue(value), catalog = integerValue(result.catalogRevision);
  if (result.operationId !== change.operationId || catalog !== change.expectedCatalogRevision + 1 || typeof result.isNew !== 'boolean')
    throw new TypeError('automation_result_invalid');
  return catalog;
}

export function automationImportState(value: unknown, command: Pick<ControlAutomationImport, 'operationId' | 'expectedRevision'>) {
  const result = objectValue(value), state = enumValue(result.state, ['accepted', 'published', 'cancelled', 'quarantined']);
  const catalog = result.catalogRevision == null ? null : integerValue(result.catalogRevision);
  if (result.operationId !== command.operationId || typeof result.isNew !== 'boolean' ||
    (state === 'published' && catalog !== command.expectedRevision + 1) ||
    (state === 'cancelled' && (catalog === null || catalog < command.expectedRevision)) ||
    ((state === 'accepted' || state === 'quarantined') && catalog !== null))
    throw new TypeError('automation_import_result_invalid');
  return state;
}

export function automationImportResultPath(operationId: string, requestDigest: string): string {
  if (!/^[a-f0-9]{64}$/.test(requestDigest)) throw new TypeError('automation_import_result_invalid');
  return '/control/v1/automation/import/result/' + operationId + '?requestDigest=' + requestDigest;
}

export function automationOutcomeUnknown(reason: unknown): boolean {
  return reason instanceof ControlFailure && (reason.uncertain || reason.status >= 500 ||
    reason.code === 'resource_unavailable' || reason.code === 'control_request_failed');
}
function daily(value: unknown): number {
  const result = boundedInteger(value, -1, 9999);
  if (result === 0) throw new TypeError('automation_daily_limit_invalid');
  return result;
}
export function portablePath(value: unknown): AutomationPathsPortablePath {
  const row = objectValue(value);
  return { rootId: stringValue(row.rootId), relative: stringValue(row.relative) };
}
function hook(value: unknown) {
  const row = objectValue(value);
  return { executable: portablePath(row.executable), arguments: strings(row.arguments) };
}
function advanced(row: Record<string, unknown>) {
  return { ...optional(row, 'preHook', hook), ...optional(row, 'postHook', hook),
    ...optional(row, 'preOnceAfterSuccess', booleanValue), ...optional(row, 'postFinalOnly', booleanValue) };
}
function overrides(value: unknown): AutomationBindingPolicyOverrides {
  const row = objectValue(value), general = objectValue(row.general), notification = objectValue(row.notification),
    extra = objectValue(row.advanced);
  return {
    general: { syncEnabled: booleanValue(general.syncEnabled), enabled: booleanValue(general.enabled),
      runDays: days(general.runDays), maximumSuccessfulRunsPerDay: daily(general.maximumSuccessfulRunsPerDay) },
    notification: { syncEnabled: booleanValue(notification.syncEnabled), notifyEnabled: booleanValue(notification.notifyEnabled),
      notificationTaskIds: strings(notification.notificationTaskIds) },
    advanced: { ...advanced(extra), syncEnabled: booleanValue(extra.syncEnabled),
      preOnceAfterSuccess: booleanValue(extra.preOnceAfterSuccess), postFinalOnly: booleanValue(extra.postFinalOnly) }
  };
}
function target(value: unknown): AutomationTarget {
  const row = objectValue(value), kind = enumValue(row.kind, ['pc', 'android']);
  const common = { kind, launchByHost: booleanValue(row.launchByHost),
    forceCloseAtEnd: booleanValue(row.forceCloseAtEnd) };
  if (kind === 'pc') {
    if (row.android !== undefined) throw new TypeError('automation_target_invalid');
    const pc = objectValue(row.pc);
    return { ...common, waitSeconds: boundedInteger(row.waitSeconds, 0, 604800), pc: { launchExecutable: portablePath(pc.launchExecutable), arguments: strings(pc.arguments),
      readyExecutable: portablePath(pc.readyExecutable), readinessMode: enumValue(pc.readinessMode, ['process', 'visibleWindow']) } };
  }
  if (row.pc !== undefined) throw new TypeError('automation_target_invalid');
  const android = objectValue(row.android);
  return { ...common, android: { emulatorInstanceId: stringValue(android.emulatorInstanceId),
    waitSeconds: boundedInteger(android.waitSeconds, 0, 604800),
    ...optional(android, 'package', value => value === null ? null : stringValue(value)) } };
}

function selector(value: unknown): unknown[] {
  return arrayValue(value, step => {
    if (typeof step === 'string') return step;
    if (typeof step === 'number') return integerValue(step);
    const match = objectValue(objectValue(step).match);
    return { match: { property: stringValue(match.property), value: stringValue(match.value) } };
  });
}
function access(value: unknown): ConfigurationSelectorAccess {
  const row = objectValue(value);
  const grant = (value: unknown) => {
    const row = objectValue(value);
    return { selector: selector(row.selector), descendants: booleanValue(row.descendants) };
  };
  return { read: arrayValue(row.read, grant), write: arrayValue(row.write, grant), protected: arrayValue(row.protected, selector) };
}
function script(value: unknown): Script {
  const row = objectValue(value), limits = objectValue(row.limits), judgement = objectValue(row.judgement);
  const kind = enumValue(row.kind, ['generic', 'specialized']);
  const updateConfigurationAtFinish = booleanValue(row.updateConfigurationAtFinish);
  if (kind === 'generic' && row.extensionId !== undefined || kind === 'specialized' && !updateConfigurationAtFinish)
    throw new TypeError('automation_script_invalid');
  return { id: stringValue(row.id), name: stringValue(row.name), kind, rootId: stringValue(row.rootId),
    ...(kind === 'specialized' ? { extensionId: stringValue(row.extensionId) } : {}),
    executable: portablePath(row.executable), arguments: strings(row.arguments),
    configurationPaths: arrayValue(row.configurationPaths, portablePath), logPaths: arrayValue(row.logPaths, portablePath),
    limits: { maximumAttempts: boundedInteger(limits.maximumAttempts, 1, 99),
      stallTimeoutSeconds: boundedInteger(limits.stallTimeoutSeconds, 0, 86400),
      totalTimeoutSeconds: boundedInteger(limits.totalTimeoutSeconds, 0, 604800) },
    judgement: { successKeywords: strings(judgement.successKeywords), failureKeywords: strings(judgement.failureKeywords),
      language: enumValue(judgement.language, ['keywords', 'javascript', 'python']), ...optional(judgement, 'script', stringValue) },
    updateConfigurationAtFinish, ...optional(row, 'target', target), ...optional(row, 'order', integerValue),
    adapterResources: arrayValue(row.adapterResources, value => {
      const resource = objectValue(value);
      return { resourceId: stringValue(resource.resourceId), declarationIndex: boundedInteger(resource.declarationIndex, 0, 31),
        relativePath: stringValue(resource.relativePath), definitionRevision: boundedInteger(resource.definitionRevision, 1, Number.MAX_SAFE_INTEGER),
        syntax: enumValue(resource.syntax, ['opaque', 'json', 'jsonWithComments', 'yaml']), access: access(resource.access) };
    }) };
}
function binding(value: unknown): Binding {
  const row = objectValue(value), extra = advanced(row);
  if (extra.preOnceAfterSuccess && !extra.preHook || extra.postFinalOnly && !extra.postHook)
    throw new TypeError('automation_hook_invalid');
  return { id: stringValue(row.id), userId: stringValue(row.userId), scriptId: stringValue(row.scriptId),
    enabled: booleanValue(row.enabled), priority: integerValue(row.priority), notifyEnabled: booleanValue(row.notifyEnabled),
    notificationTaskIds: strings(row.notificationTaskIds), ...extra, ...optional(row, 'runDays', days),
    ...optional(row, 'maximumSuccessfulRunsPerDay', daily) };
}
export function automationBundle(value: unknown): AutomationBundle {
  const row = objectValue(value);
  if (row.format !== 'nexus.automation.bundle' || row.version !== 1) throw new TypeError('automation_format_invalid');
  return { format: 'nexus.automation.bundle', version: 1, bundleId: stringValue(row.bundleId), createdAt: dateValue(row.createdAt),
    exportKind: enumValue(row.exportKind, ['definitions', 'scriptTemplate']),
    roots: arrayValue(row.roots, value => {
      const root = objectValue(value);
      return { id: stringValue(root.id), name: stringValue(root.name), kind: enumValue(root.kind, ['script', 'external']) };
    }), scripts: arrayValue(row.scripts, script), bindings: arrayValue(row.bindings, binding),
    users: arrayValue(row.users, value => {
      const user = objectValue(value);
      return { id: stringValue(user.id), name: stringValue(user.name), order: integerValue(user.order),
        ...optional(user, 'notes', stringValue), ...optional(user, 'avatar', stringValue), ...optional(user, 'bindingOverrides', overrides) };
    }), queues: arrayValue(row.queues, value => {
      const queue = objectValue(value);
      return { id: stringValue(queue.id), name: stringValue(queue.name), order: integerValue(queue.order),
        scriptIds: strings(queue.scriptIds), completionAction: enumValue(queue.completionAction, ['none', 'shutdown', 'hibernate', 'restart', 'exit']),
        notifyEnabled: booleanValue(queue.notifyEnabled), notificationTaskIds: strings(queue.notificationTaskIds),
        ...optional(queue, 'runOnStartup', booleanValue), ...optional(queue, 'scheduleEnabled', booleanValue),
        ...optional(queue, 'successDependencies', value => arrayValue(value, value => {
          const dependency = objectValue(value);
          return { scriptId: stringValue(dependency.scriptId), requiredScriptIds: strings(dependency.requiredScriptIds) };
        })) };
    }), schedules: arrayValue(row.schedules, value => {
      const schedule = objectValue(value);
      if (schedule.missedPolicy !== 'skip') throw new TypeError('automation_schedule_invalid');
      return { id: stringValue(schedule.id), queueId: stringValue(schedule.queueId), enabled: booleanValue(schedule.enabled),
        weekdays: arrayValue(schedule.weekdays, value => boundedInteger(value, 0, 6)), localMinute: boundedInteger(schedule.localMinute, 0, 1439),
        timeZoneId: stringValue(schedule.timeZoneId), missedPolicy: 'skip' as const, ...optional(schedule, 'order', integerValue) };
    }), emulatorGroups: arrayValue(row.emulatorGroups, value => {
      const group = objectValue(value);
      return { id: stringValue(group.id), vendor: enumValue(group.vendor, ['mumu', 'ldplayer', 'bluestacks', 'adb']),
        displayName: stringValue(group.displayName), remark: stringValue(group.remark), order: integerValue(group.order) };
    }), emulatorInstances: arrayValue(row.emulatorInstances, value => {
      const instance = objectValue(value);
      return { id: stringValue(instance.id), groupId: stringValue(instance.groupId), displayName: stringValue(instance.displayName),
        remark: stringValue(instance.remark), order: integerValue(instance.order),
        identification: emulatorIdentification(instance.identification) };
    }), attachments: arrayValue(row.attachments, value => {
      const attachment = objectValue(value);
      return { id: stringValue(attachment.id), path: stringValue(attachment.path), sha256: stringValue(attachment.sha256),
        sizeBytes: boundedInteger(attachment.sizeBytes, 0, 8388608) };
    }) };
}

export interface AccountSummary {
  userId: string;
  summaryReason: 'no_bindings' | 'not_run' | 'record_deleted' | 'no_task_report' | 'latest';
  summaryTone: 'bad' | 'warn' | 'muted' | 'ok';
  runId: string | null;
  activeCount: number;
  nextRunAt: string | null;
  queueId: string | null;
}
interface AccountSummarySnapshot {
  catalogRevision: number;
  progressRevision: number;
  observedAt: string;
  items: AccountSummary[];
}
export function accountSummaries(value: unknown, users: readonly string[]): AccountSummarySnapshot {
  const row = objectValue(value);
  const items = arrayValue(row.items, value => {
    const item = objectValue(value);
    const result: AccountSummary = {
      userId: stringValue(item.userId),
      summaryReason: enumValue(item.summaryReason, ['no_bindings', 'not_run', 'record_deleted', 'no_task_report', 'latest']),
      summaryTone: enumValue(item.summaryTone, ['bad', 'warn', 'muted', 'ok']),
      runId: item.runId === null ? null : stringValue(item.runId),
      activeCount: boundedInteger(item.activeCount, 0, 10000),
      nextRunAt: item.nextRunAt === null ? null : dateValue(item.nextRunAt),
      queueId: item.queueId === null ? null : stringValue(item.queueId)
    };
    if (!users.includes(result.userId) || (result.nextRunAt === null) !== (result.queueId === null) ||
        result.summaryReason === 'record_deleted' && result.runId !== null)
      throw new TypeError('account_summary_unbound');
    return result;
  });
  if (items.length !== users.length || new Set(items.map(item => item.userId)).size !== users.length)
    throw new TypeError('account_summary_identity_invalid');
  return { catalogRevision: integerValue(row.catalogRevision), progressRevision: integerValue(row.progressRevision),
    observedAt: dateValue(row.observedAt), items };
}

export type ScriptDraft = AutomationBundle['scripts'][number];
export type UserDraft = AutomationBundle['users'][number];
export type QueueDraft = AutomationBundle['queues'][number];
export type AutomationEntity = ScriptDraft | UserDraft | QueueDraft;
type Mutable<T> = { -readonly [K in keyof T]: T[K] };
export type AutomationDraft = Partial<Mutable<ScriptDraft & UserDraft & QueueDraft>>;
