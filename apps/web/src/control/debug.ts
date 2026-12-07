import { ControlFailure, booleanValue, enumValue, integerValue, objectValue, stringValue, type ControlClient } from './client';

export const debugProfiles = ['off', 'empty', 'light', 'heavy'] as const;
export const debugScenes = ['mid', 'retry', 'finish'] as const;
export const debugHistoryScales = [600, 2000] as const;
export const debugSeedModes = ['fixed', 'random'] as const;
export type DebugProfile = typeof debugProfiles[number];
export type DebugScene = typeof debugScenes[number];
export type DebugHistoryScale = typeof debugHistoryScales[number];
export type DebugSeedMode = typeof debugSeedModes[number];
export type DebugProfileSelection = { profile: DebugProfile; historyScale: DebugHistoryScale; seedMode: DebugSeedMode };

export type DebugBackup = {
  createdAt: string;
  accountCount: number;
  scriptCount: number;
  bindingCount: number;
  historyCount: number;
};
export type DebugRunning = { enabled: false; scene: null; runId: null } | { enabled: true; scene: DebugScene; runId: string };
export type EnabledDebugState = {
  debugEnabled: true;
  activeProfile: DebugProfile;
  historyScale: DebugHistoryScale;
  seedMode: DebugSeedMode;
  seed: number;
  hasRealBackup: boolean;
  backupSummary: DebugBackup | null;
  runningSimulation: DebugRunning;
};
export type DebugState = { debugEnabled: false } | EnabledDebugState;
export type DebugRestart = { instanceId: string; processId: number; profile: DebugProfile };

const path = '/control/v1/debug';
function count(value: unknown): number {
  const result = integerValue(value);
  if (result < 0) throw new TypeError('debug_count_invalid');
  return result;
}

function debugBackup(value: unknown): DebugBackup {
  const row = objectValue(value);
  const createdAt = stringValue(row.createdAt);
  if (!Number.isFinite(Date.parse(createdAt))) throw new TypeError('debug_backup_date_invalid');
  return { createdAt, accountCount: count(row.accountCount), scriptCount: count(row.scriptCount),
    bindingCount: count(row.bindingCount), historyCount: count(row.historyCount) };
}

function debugRunning(value: unknown): DebugRunning {
  const row = objectValue(value);
  if (booleanValue(row.enabled)) {
    const runId = stringValue(row.runId);
    if (!runId) throw new TypeError('debug_run_id_invalid');
    return { enabled: true, scene: enumValue(row.scene, debugScenes), runId };
  }
  if (row.scene !== null || row.runId !== null) throw new TypeError('debug_running_state_invalid');
  return { enabled: false, scene: null, runId: null };
}

export function debugState(value: unknown): DebugState {
  const row = objectValue(value);
  if (!booleanValue(row.debugEnabled)) return { debugEnabled: false };
  const scale = row.historyScale;
  if (scale !== 600 && scale !== 2000) throw new TypeError('debug_history_scale_invalid');
  const hasRealBackup = booleanValue(row.hasRealBackup);
  const backupSummary = row.backupSummary === null ? null : debugBackup(row.backupSummary);
  if (hasRealBackup !== !!backupSummary) throw new TypeError('debug_backup_state_invalid');
  return { debugEnabled: true, activeProfile: enumValue(row.activeProfile, debugProfiles), historyScale: scale,
    seedMode: enumValue(row.seedMode, debugSeedModes), seed: count(row.seed), hasRealBackup, backupSummary,
    runningSimulation: debugRunning(row.runningSimulation) };
}

export function isDebugVisible(remote: boolean, state: DebugState | null | undefined): boolean {
  return !remote && state?.debugEnabled === true;
}

export function profileChanged(current: EnabledDebugState, selection: DebugProfileSelection): boolean {
  return current.activeProfile !== selection.profile || selection.profile !== 'off' && (
    current.seedMode !== selection.seedMode || selection.profile === 'heavy' && current.historyScale !== selection.historyScale);
}

export function readDebugState(client: Pick<ControlClient, 'read'>, signal: AbortSignal): Promise<DebugState> {
  return client.read(path + '/state', debugState, signal);
}

export function writeDebugProfile(client: ControlClient, expected: DebugRestart, selection: DebugProfileSelection,
  regenerate: boolean, signal: AbortSignal, observe: () => Promise<void>): Promise<void> {
  return client.restartWith(path + '/profile', { ...selection, regenerate }, value => {
    const row = objectValue(value);
    if (!stringValue(row.operationId) || row.instanceId !== expected.instanceId || row.targetProfile !== expected.profile)
      throw new TypeError('debug_profile_receipt_invalid');
    return row;
  }, signal, observe);
}

export function writeDebugRunning(client: ControlClient, enabled: boolean, scene: DebugScene, signal: AbortSignal) {
  return client.write(path + '/running', { enabled, scene }, value => {
    const row = objectValue(value), runningSimulation = debugRunning(row.runningSimulation);
    if (runningSimulation.enabled !== enabled || enabled && runningSimulation.scene !== scene)
      throw new TypeError('debug_running_receipt_invalid');
    return { runningSimulation, executionRevision: count(row.executionRevision) };
  }, undefined, signal, 200);
}

function restartIdentity(value: unknown) {
  const row = objectValue(value);
  return { instanceId: stringValue(row.instanceId), processId: count(row.processId) };
}

function pause(interval: number, signal: AbortSignal): Promise<void> {
  signal.throwIfAborted();
  return new Promise((resolve, reject) => {
    const cancel = () => { clearTimeout(timer); reject(signal.reason); };
    const timer = setTimeout(() => { signal.removeEventListener('abort', cancel); resolve(); }, interval);
    signal.addEventListener('abort', cancel, { once: true });
  });
}

export async function waitForDebugRestart(client: Pick<ControlClient, 'read'>, expected: DebugRestart,
  signal: AbortSignal, timing: { interval: number; timeout: number }): Promise<EnabledDebugState> {
  const deadline = AbortSignal.timeout(timing.timeout);
  const lifetime = AbortSignal.any([signal, deadline]);
  while (!lifetime.aborted) {
    try {
      const identity = await client.read('/control/v1/status', restartIdentity, lifetime);
      if (identity.instanceId === expected.instanceId && identity.processId > 0 && identity.processId !== expected.processId) {
        const value = await readDebugState(client, lifetime);
        lifetime.throwIfAborted();
        if (value.debugEnabled && value.activeProfile === expected.profile) return value;
      }
    } catch (error) {
      if (error instanceof ControlFailure && (error.status === 401 || error.status === 403)) throw error;
    }
    await pause(timing.interval, lifetime).catch(() => {});
  }
  signal.throwIfAborted();
  throw new Error('debug_restart_unconfirmed');
}
