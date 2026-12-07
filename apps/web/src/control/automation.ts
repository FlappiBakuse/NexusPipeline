import type { AutomationBundle, ControlAutomationChange, ControlAutomationImport } from './wire.generated';
import { ControlFailure } from './client';

type ImportState = 'accepted' | 'published' | 'cancelled' | 'quarantined';

export function acceptedCatalogRevision(value: unknown, change: Pick<ControlAutomationChange, 'operationId' | 'expectedCatalogRevision'>): number {
  const { operationId, catalogRevision } = value as { operationId: string; catalogRevision: number };
  if (operationId !== change.operationId || catalogRevision !== change.expectedCatalogRevision + 1)
    throw new TypeError('automation_result_invalid');
  return catalogRevision;
}

export function automationImportState(value: unknown, command: Pick<ControlAutomationImport, 'operationId' | 'expectedRevision'>): ImportState {
  const { operationId, state, catalogRevision } = value as { operationId: string; state: ImportState; catalogRevision?: number | null };
  const catalog = catalogRevision ?? null;
  if (operationId !== command.operationId ||
      state === 'published' && catalog !== command.expectedRevision + 1 ||
      state === 'cancelled' && (catalog === null || catalog < command.expectedRevision) ||
      (state === 'accepted' || state === 'quarantined') && catalog !== null)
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
  const snapshot = value as AccountSummarySnapshot;
  const expected = new Set(users);
  for (const item of snapshot.items) {
    if (!expected.delete(item.userId) || (item.nextRunAt === null) !== (item.queueId === null) ||
        item.summaryReason === 'record_deleted' && item.runId !== null)
      throw new TypeError('account_summary_unbound');
  }
  if (expected.size || snapshot.items.length !== users.length) throw new TypeError('account_summary_identity_invalid');
  return snapshot;
}

export type ScriptDraft = AutomationBundle['scripts'][number];
export type UserDraft = AutomationBundle['users'][number];
export type QueueDraft = AutomationBundle['queues'][number];
export type AutomationEntity = ScriptDraft | UserDraft | QueueDraft;
type Mutable<T> = { -readonly [K in keyof T]: T[K] };
export type AutomationDraft = Partial<Mutable<ScriptDraft & UserDraft & QueueDraft>>;
