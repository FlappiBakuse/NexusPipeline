import { computed, nextTick, shallowReactive, watch } from 'vue';
import { ControlFailure, type ControlClient } from '../control/client';
import {
  isDebugVisible, profileChanged, readDebugState, waitForDebugRestart, writeDebugProfile, writeDebugRunning,
  type DebugProfileSelection, type DebugRestart, type DebugRunningChange, type DebugScene, type EnabledDebugState,
  type DebugExecutionSpeed, type DebugExecutionOutcome
} from '../control/debug';
import type { HostState } from './host-snapshots';
import { createDebugPreview, debugPreviews } from './debug-preview';

type DebugTiming = 'route' | 'request';
export type DebugPerformanceState = {
  enabled: boolean;
  route: number | null;
  request: number | null;
  nodes: number | null;
};

export function createDebugPerformance(clock: () => number, countNodes: () => number) {
  const state = shallowReactive<DebugPerformanceState>({ enabled: false, route: null, request: null, nodes: null });
  let generation = 0;
  return {
    state,
    setEnabled(enabled: boolean) {
      if (state.enabled === enabled) return;
      generation++;
      state.enabled = enabled;
      state.route = state.request = state.nodes = null;
    },
    begin(metric: DebugTiming): (() => void) | undefined {
      if (!state.enabled) return undefined;
      const session = generation, started = clock();
      return () => {
        if (session === generation) state[metric] = Math.round(clock() - started);
      };
    },
    sampleDom() {
      if (state.enabled) state.nodes = countNodes();
    }
  };
}

export function createDebugSession(client: ControlClient, host: HostState, reconnect: (signal: AbortSignal) => Promise<void>) {
  const state = shallowReactive({ action: null as 'submitting' | 'reconnecting' | 'running' | null,
    pending: null as DebugRestart | null, feedback: null as { tone: 'success' | 'danger'; message: string } | null });
  const preview = createDebugPreview();
  const performance = createDebugPerformance(() => globalThis.performance.now(), () => document.getElementsByTagName('*').length);
  const lifetime = new AbortController();
  const authorized = () => !client.hasBearer && !!host.capabilities?.capabilities.includes('settings.read');
  const visible = computed(() => authorized() && isDebugVisible(client.hasBearer, host.debug));
  const enabled = computed<EnabledDebugState | null>(() => visible.value && host.debug?.debugEnabled ? host.debug : null);
  const simulation = computed(() => enabled.value && enabled.value.activeProfile !== 'off' ? enabled.value : null);
  const canWrite = computed(() => visible.value && !!host.capabilities?.capabilities.includes('settings.write'));
  const warnings = computed(() => debugPreviews(preview.state, visible.value, host.status?.storage, host.settings?.restartReasons));
  let readOwner: AbortController | undefined;
  let permission = new AbortController();
  const workSignal = () => AbortSignal.any([lifetime.signal, client.authoritySignal]);
  const actionSignal = () => AbortSignal.any([workSignal(), permission.signal]);
  const feedback = (tone: 'success' | 'danger', message: string) => { state.feedback = { tone, message }; };

  async function refresh(): Promise<void> {
    readOwner?.abort();
    const read = new AbortController();
    readOwner = read;
    const signal = AbortSignal.any([read.signal, workSignal()]);
    try {
      const value = await readDebugState(client, signal);
      signal.throwIfAborted();
      if (!authorized()) return;
      host.debug = value;
      if (!value.debugEnabled) {
        permission.abort();
        permission = new AbortController();
        state.pending = null;
        state.feedback = null;
      }
    } catch {
      if (!signal.aborted) host.debug = null;
    }
  }

  const stopReading = watch([() => host.capabilities?.instanceId, authorized, () => host.eventStreamId,
    () => host.events?.settingsRevision, () => host.page === 'settings', () => host.events?.executionRevision],
  ([instance, allowed, stream, settingsRevision, settingsPage], [previousInstance, previousAllowed, previousStream,
    previousSettingsRevision, previousSettingsPage], onCleanup) => {
    const authority = client.authoritySignal;
    const clear = () => { host.debug = null; state.pending = null; state.feedback = null; };
    authority.addEventListener('abort', clear, { once: true });
    onCleanup(() => authority.removeEventListener('abort', clear));
    if (!instance || !allowed) { readOwner?.abort(); clear(); }
    else if (stream) {
      const contextChanged = instance !== previousInstance || allowed !== previousAllowed || stream !== previousStream ||
        settingsPage !== previousSettingsPage;
      if (settingsRevision !== previousSettingsRevision || (!state.action && !state.pending && (contextChanged || simulation.value)))
        void refresh();
    }
  });

  function setPerformance(enabled: boolean): void {
    performance.setEnabled(enabled && visible.value);
    client.setRequestTimer(performance.state.enabled ? () => performance.begin('request') : undefined);
    if (performance.state.enabled) void nextTick(() => performance.sampleDom());
  }
  const stopVisibility = watch(visible, value => {
    if (value) return;
    preview.reset();
    setPerformance(false);
  }, { flush: 'sync' });

  async function observeRestart(expected: DebugRestart, signal: AbortSignal): Promise<void> {
    state.action = 'reconnecting';
    const involvesHeavyProfile = expected.profile === 'heavy' || enabled.value?.activeProfile === 'heavy';
    const next = await waitForDebugRestart(client, expected, signal, { interval: 750,
      timeout: involvesHeavyProfile ? 120000 : 45000 });
    await reconnect(signal);
    signal.throwIfAborted();
    host.debug = next;
    state.pending = null;
    feedback('success', expected.profile === 'off' ? '真实数据已复原，服务已重新连接。' : '模拟档位已生效，服务已重新连接。');
  }

  async function retryRestart(): Promise<void> {
    const pending = state.pending;
    if (state.action || !pending || !visible.value) return;
    const signal = actionSignal();
    state.feedback = null;
    try { await observeRestart(pending, signal); }
    catch { if (!signal.aborted) feedback('danger', 'debug_restart_unconfirmed'); }
    finally { state.action = null; }
  }

  async function changeProfile(selection: DebugProfileSelection, regenerate: boolean): Promise<void> {
    const current = enabled.value, status = host.status;
    if (!canWrite.value || !current?.generation || state.action || state.pending || !status ||
        (regenerate ? selection.profile === 'off' || selection.profile !== current.activeProfile : !profileChanged(current, selection))) return;
    const expected: DebugRestart = { ...selection, instanceId: status.instanceId, generation: current.generation };
    const signal = actionSignal();
    readOwner?.abort();
    state.action = 'submitting';
    state.feedback = null;
    try {
      await writeDebugProfile(client, expected, selection, regenerate, signal, async operationId => {
        signal.throwIfAborted();
        state.pending = { ...expected, operationId };
        await observeRestart(state.pending, signal);
      });
    } catch (error) {
      if (signal.aborted) return;
      if (error instanceof ControlFailure && error.uncertain) state.pending = expected;
      feedback('danger', state.pending ? 'debug_restart_unconfirmed' : error instanceof ControlFailure ? error.code : 'debug_profile_failed');
    } finally {
      state.action = null;
    }
  }

  function selectCurrent(restore: boolean): Promise<void> | undefined {
    const current = simulation.value;
    if (current) return changeProfile({ profile: restore ? 'off' : current.activeProfile,
      historyScale: current.historyScale, seedMode: current.seedMode }, !restore);
  }

  async function changeRunning(change: DebugRunningChange): Promise<void> {
    const current = simulation.value;
    if (!canWrite.value || !current || state.action || state.pending) return;
    const stream = host.eventStreamId;
    const signal = actionSignal();
    readOwner?.abort();
    state.action = 'running';
    state.feedback = null;
    try {
      const { executionRevision, ...settings } = await writeDebugRunning(client, change, signal);
      signal.throwIfAborted();
      if (host.debug !== current || host.eventStreamId !== stream) return;
      host.debug = { ...current, ...settings };
      const events = host.events;
      if (events && (typeof events.executionRevision !== 'number' || executionRevision > events.executionRevision))
        host.events = { ...events, executionRevision };
    } catch (error) {
      if (signal.aborted) return;
      const invalidReceipt = error instanceof TypeError && error.message === 'debug_running_receipt_invalid';
      feedback('danger', invalidReceipt ? error.message : error instanceof ControlFailure && !error.uncertain
        ? error.code : 'debug_running_failed');
      if (invalidReceipt || error instanceof ControlFailure && error.uncertain) await refresh();
    } finally {
      state.action = null;
    }
  }

  return { state, preview, warnings, performance, visible, enabled, simulation, canWrite, changeProfile, retryRestart,
    setRunning: (enabled: boolean, scene: DebugScene) => changeRunning({ enabled, scene }),
    setExecutionSpeed: (executionSpeed: DebugExecutionSpeed) => changeRunning({ executionSpeed }),
    setExecutionOutcome: (executionOutcome: DebugExecutionOutcome) => changeRunning({ executionOutcome }),
    restore: () => selectCurrent(true), regenerate: () => selectCurrent(false), setPerformance,
    dismissFeedback: () => { state.feedback = null; },
    async presentRoute(stopTiming: () => void) { await nextTick(); stopTiming(); performance.sampleDom(); },
    dispose() { lifetime.abort(); stopReading(); stopVisibility(); setPerformance(false); }
  };
}
