import type { AutomationBundle } from './wire.generated';
import type { AttemptFacts } from './records';

export interface RunTask {
  taskId: string;
  title: string;
  titleLocales?: Readonly<Record<string, string>>;
  isSelected: boolean;
  isEnabled: boolean;
  dependencies: string[];
  state: 'succeeded' | 'partial' | 'failed' | 'unknown' | 'running' | 'pending';
  reasonCode?: string;
  workflowRole?: 'business' | 'technical' | 'cleanup';
  completionKind?: 'completed' | 'satisfied' | 'inapplicable' | 'notExecuted';
}

export interface ActiveStep {
  stepId: string;
  scriptId: string;
  userId: string | null;
  bindingId: string | null;
  dependsOn: string[];
  phase: string;
  tasks: RunTask[];
  logRoles: string[];
  maximumInvocations?: number;
  invocationOrdinal?: number;
  invocations?: { ordinal: number; engine: string; business: string; reasonCode: string;
    startedAt: string | null; endedAt: string | null; durationMilliseconds: number | null }[];
  engine?: string;
  business?: string;
  reasonCode?: string;
}

interface RunDisplay {
  targetKind: string;
  targetId: string;
  targetName: string;
  mode: string;
  maximumAttempts: number;
}

export interface ActiveRun {
  operationId: string;
  runId: string;
  attemptId: string;
  ordinal: number;
  phase: string;
  canCancel: boolean;
  cancellationRequested: boolean;
  steps: ActiveStep[];
  accounts?: { userId: string; facts: AttemptFacts }[];
  display?: RunDisplay;
}

export function executionRun(value: unknown): ActiveRun {
  const run = value as ActiveRun;
  if (run.accounts?.some(({ facts }) => facts.runId !== run.runId || facts.attemptId !== run.attemptId))
    throw new TypeError('execution_account_unbound');
  return run;
}

export const executionStep = (value: unknown): ActiveStep => value as ActiveStep;

export interface ExecutionPreview {
  hasRunnable: boolean;
  hasBlockedItems: boolean;
  reasonCode: string | null;
  completionAction: AutomationBundle['queues'][number]['completionAction'];
  groups: { scriptId: string; reasonCode: string }[];
  disabledBindings: { scriptId: string; userId: string; bindingId: string }[];
  items: { ordinal: number; bindingId: string; scriptId: string; userId: string; disposition: 'runnable' | 'skipped' | 'blocked'; reasonCode: string;
    successfulRunsToday?: number; maximumSuccessfulRunsPerDay?: number }[];
}
export function executionPreview(value: unknown): ExecutionPreview {
  const preview = value as Omit<ExecutionPreview, 'completionAction'> & {
    completionAction: ExecutionPreview['completionAction'] | 'exitHost';
  };
  const { completionAction } = preview;
  return { ...preview, completionAction: completionAction === 'exitHost' ? 'exit' : completionAction };
}

export function currentStep(run: ActiveRun): ActiveStep | undefined {
  return (
    run.steps.find((step) => !['pending', 'restored', 'skipped'].includes(step.phase)) ?? run.steps.at(-1)
  );
}

export function finishedSteps(run: ActiveRun): number {
  return run.steps.filter((step) => step.phase === 'restored' || step.phase === 'skipped').length;
}
