import { ControlFailure, type ControlClient } from './client';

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
  instanceId: string;
  generation: string | null;
  operationId: string | null;
  activeProfile: DebugProfile;
  historyScale: DebugHistoryScale;
  seedMode: DebugSeedMode;
  seed: number;
  hasRealBackup: boolean;
  backupSummary: DebugBackup | null;
  runningSimulation: DebugRunning;
};
export type DebugState = { debugEnabled: false } | EnabledDebugState;
export type DebugRestart = DebugProfileSelection & { instanceId: string; generation: string; operationId?: string };

const path = '/control/v1/debug';
export const debugState = (value: unknown): DebugState => value as DebugState;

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
  regenerate: boolean, signal: AbortSignal, observe: (operationId: string) => Promise<void>): Promise<void> {
  return client.restartWith(path + '/profile', { ...selection, regenerate }, value => {
    const row = value as { operationId: string; instanceId: string; targetProfile: DebugProfile };
    if (!row.operationId || row.instanceId !== expected.instanceId || row.targetProfile !== expected.profile)
      throw new TypeError('debug_profile_receipt_invalid');
    return row;
  }, signal, reply => observe(reply.operationId));
}

export function writeDebugRunning(client: ControlClient, enabled: boolean, scene: DebugScene, signal: AbortSignal) {
  return client.write(path + '/running', { enabled, scene }, value => {
    const row = value as { runningSimulation: DebugRunning; executionRevision: number };
    const { runningSimulation } = row;
    if (runningSimulation.enabled !== enabled || enabled && runningSimulation.scene !== scene)
      throw new TypeError('debug_running_receipt_invalid');
    return row;
  }, undefined, signal, 200);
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
      const value = await readDebugState(client, lifetime);
      lifetime.throwIfAborted();
      if (value.debugEnabled && value.instanceId === expected.instanceId && value.generation &&
          value.generation !== expected.generation && value.activeProfile === expected.profile &&
          (!expected.operationId || value.operationId === expected.operationId) &&
          (value.activeProfile === 'off' || value.seedMode === expected.seedMode &&
            (value.activeProfile !== 'heavy' || value.historyScale === expected.historyScale))) return value;
    } catch (error) {
      if (error instanceof ControlFailure && (error.status === 401 || error.status === 403)) throw error;
      if (lifetime.aborted) break;
    }
    await pause(timing.interval, lifetime).catch(error => { if (!lifetime.aborted) throw error; });
  }
  signal.throwIfAborted();
  throw new Error('debug_restart_unconfirmed');
}
