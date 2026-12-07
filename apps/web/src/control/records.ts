export interface AttemptFacts {
  runId: string;
  attemptId: string;
  ordinal: number;
  engine: 'notStarted' | 'running' | 'succeeded' | 'failed' | 'cancelled' | 'unknown';
  business: 'unverified' | 'succeeded' | 'partial' | 'failed' | 'notApplicable' | 'cancelled';
  lifecycle: 'notStarted' | 'running' | 'completed' | 'cancelled' | 'interrupted' | 'blocked' | 'skipped';
  recovery: 'notRequired' | 'pending' | 'restored' | 'quarantined';
  reasonCode: string;
}
export interface RecordRow {
  runId: string;
  automationId: string;
  userId: string | null;
  endedAt: string;
  durationMilliseconds: number | null;
  durationKind: 'measured' | 'checkpointLowerBound' | 'unknown';
  endTimeKind: 'measuredTerminal' | 'reconciledTerminalObservation' | 'declinedRetryObservation';
  finalAttempt: AttemptFacts;
}
export interface RecordPage { items: RecordRow[]; next?: { endedAt: string; runId: string } }
export interface HistoryAttempt { attemptId: string; ordinal: number; facts: AttemptFacts }
export interface AttemptTiming { attemptId: string; startedAt: string | null; endedAt: string | null; durationMilliseconds: number | null }
export interface HistoryDisplay {
  diagnostics?: { recordedAt: string; stepId: string; userId: string | null; phase: string; reasonCode: string; exceptionType: string }[];
  steps: { stepId: string; scriptName: string }[];
  accounts: { userId: string; name: string; stepIds: string[] }[];
  runId: string;
  targetName: string;
  userName: string | null;
  mode: 'manual' | 'auto' | null;
  maximumAttempts: number;
  startedAt: string | null;
  attempts: AttemptTiming[];
}
export interface HistoryImage {
  outcome: 'captured' | 'unavailable';
  invocationOrdinal: number;
  key: { stepId: string; captureId: string };
  reasonCode: string;
  resultSha256: string;
}
export function historyImage(value: unknown, runId: string, attemptId: string): HistoryImage {
  const image = value as HistoryImage & { key: { runId: string; attemptId: string } };
  if (image.key.runId !== runId || image.key.attemptId !== attemptId) throw new TypeError('history_image_unbound');
  if (!/^[a-f0-9]{64}$/.test(image.resultSha256)) throw new TypeError('history_image_digest_invalid');
  return image;
}

export const attemptFacts = (value: unknown): AttemptFacts => value as AttemptFacts;

export function recordRow(value: unknown, expectedRunId?: string): RecordRow {
  const row = value as Omit<RecordRow, 'runId'>;
  const { runId, lifecycle, recovery } = row.finalAttempt;
  if (expectedRunId && runId !== expectedRunId || lifecycle === 'notStarted' || lifecycle === 'running' || recovery === 'pending')
    throw new TypeError('record_identity_unbound');
  if ((row.durationKind === 'unknown') !== (row.durationMilliseconds === null)) throw new TypeError('record_duration_invalid');
  return { ...row, runId };
}

export function recordPage(value: unknown): RecordPage {
  const row = value as RecordPage;
  const items = row.items.map(item => recordRow(item));
  if (items.length > 200 || new Set(items.map(item => item.runId)).size !== items.length) throw new TypeError('record_page_invalid');
  for (let index = 1; index < items.length; index++) {
    const before = items[index - 1]!, item = items[index]!;
    if (Date.parse(item.endedAt) < Date.parse(before.endedAt) ||
        Date.parse(item.endedAt) === Date.parse(before.endedAt) && item.runId <= before.runId)
      throw new TypeError('record_page_order_invalid');
  }
  if (row.next == null) return { items };
  const next = row.next;
  const last = items.at(-1);
  if (!last || Date.parse(last.endedAt) !== Date.parse(next.endedAt) || last.runId !== next.runId)
    throw new TypeError('history_cursor_invalid');
  return { items, next };
}
export function historyAttempts(value: unknown, runId: string): HistoryAttempt[] {
  const result = value as { items: { facts: AttemptFacts }[]; nextOrdinal?: number };
  const items = result.items.map(({ facts }) => {
    if (facts.runId !== runId) throw new TypeError('history_attempt_identity_invalid');
    return { attemptId: facts.attemptId, ordinal: facts.ordinal, facts };
  });
  if (items.length > 99 || result.nextOrdinal != null || new Set(items.map(item => item.attemptId)).size !== items.length ||
      items.some((item, index) => index > 0 && item.ordinal <= items[index - 1]!.ordinal))
    throw new TypeError('history_attempt_cursor_invalid');
  return items;
}
export function historyDisplay(value: unknown, runId: string): HistoryDisplay {
  const row = value as HistoryDisplay;
  if (row.runId !== runId) throw new TypeError('history_display_unbound');
  if (row.attempts.length > 99 || new Set(row.attempts.map(item => item.attemptId)).size !== row.attempts.length)
    throw new TypeError('history_display_invalid');
  if (new Set(row.accounts.map(account => account.userId)).size !== row.accounts.length) throw new TypeError('record_accounts_invalid');
  return row;
}

export interface OutcomeSeries {
  dates: readonly string[];
  succeeded: readonly number[];
  failed: readonly number[];
}

export type OutcomeTrendState = OutcomeSeries | 'loading' | 'unavailable';

export function dailyOutcomes(value: unknown, idKey: 'scriptId' | 'taskId'): ReadonlyMap<string, OutcomeSeries> {
  const { dates, items } = value as { dates: readonly string[]; items: ({
    scriptId?: string; taskId?: string; succeeded: readonly number[]; failed: readonly number[];
  })[] };
  const map = new Map<string, OutcomeSeries>();
  for (const item of items) {
    const id = item[idKey];
    if (!id || map.has(id)) throw new TypeError('daily_outcome_identity_invalid');
    if (item.succeeded.length !== dates.length || item.failed.length !== dates.length)
      throw new TypeError('daily_outcome_counts_invalid');
    map.set(id, { dates, succeeded: item.succeeded, failed: item.failed });
  }
  return map;
}
