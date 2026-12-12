import { computed, ref } from 'vue';
import { ControlFailure, integerValue, objectValue, type ControlClient } from '../control/client';
import { createIdentity } from '../control/identity';

function waitFor(worker: Worker, lifetime: AbortSignal, timeout: number): Promise<unknown> {
  lifetime.throwIfAborted();
  return new Promise((resolve, reject) => {
    const signal = AbortSignal.any([lifetime, AbortSignal.timeout(timeout)]);
    const owner = new AbortController();
    const failed = () => {
      owner.abort();
      reject(new Error('host_restart_observer_unavailable'));
    };
    const options = { once: true, signal: owner.signal };
    worker.addEventListener('message', event => { owner.abort(); resolve(event.data); }, options);
    worker.addEventListener('error', failed, options);
    signal.addEventListener('abort', failed, options);
  });
}

function waitForPageReplacement(lifetime: AbortSignal): Promise<void> {
  lifetime.throwIfAborted();
  return new Promise((resolve, reject) => {
    const signal = AbortSignal.any([lifetime, AbortSignal.timeout(50000)]);
    const owner = new AbortController();
    const options = { once: true, signal: owner.signal };
    window.addEventListener('pagehide', () => { owner.abort(); resolve(); }, options);
    signal.addEventListener('abort', () => { owner.abort(); reject(new Error('host_restart_observer_unavailable')); }, options);
  });
}

interface RestartTarget { operationId: string; instanceId: string; processId: number; port: number }

async function resume(port: number, lifetime: AbortSignal, reconnect: (signal: AbortSignal) => Promise<void>): Promise<void> {
  lifetime.throwIfAborted();
  const url = new URL(location.href);
  url.port = String(port);
  if (url.href === location.href) return reconnect(lifetime);
  const replaced = waitForPageReplacement(lifetime);
  location.replace(url);
  await replaced;
}

export async function restartService(client: ControlClient, instanceId: string, signal: AbortSignal, accepted: (target: RestartTarget) => void,
  reconnect: (signal: AbortSignal) => Promise<void>): Promise<void> {
  const lifetime = AbortSignal.any([client.authoritySignal, signal]);
  const { desktop } = await import('../app/desktop');
  lifetime.throwIfAborted();
  const worker = desktop ? undefined : new Worker('/control/v1/maintenance/restart-observer.js');
  const stop = () => worker?.terminate();
  lifetime.addEventListener('abort', stop, { once: true });
  try {
    if (worker && await waitFor(worker, lifetime, 5000) !== 'listening')
      throw new Error('host_restart_observer_unavailable');
    const operationId = createIdentity();
    await client.restartHost(operationId, input => {
      const value = objectValue(input);
      const port = integerValue(value.port);
      const processId = integerValue(value.processId);
      if (value.state !== 'restarting' || value.operationId !== operationId || value.instanceId !== instanceId ||
          port < 1 || port > 65535 || processId < 1) throw new Error('host_restart_response_invalid');
      return { operationId, instanceId, port, processId };
    }, lifetime, async (reply, authorization) => {
      accepted(reply);
      if (!worker) return await waitForPageReplacement(lifetime);
      const observation = waitFor(worker, lifetime, 50000);
      worker.postMessage({ reply, authorization });
      const result = await observation;
      lifetime.throwIfAborted();
      if (result === 'denied') throw new Error('host_restart_observer_denied');
      if (result !== 'ready') throw new Error('host_restart_observer_unavailable');
      await resume(reply.port, lifetime, reconnect);
    });
  } finally {
    lifetime.removeEventListener('abort', stop);
    stop();
  }
}

export const remoteAccessDenied = '远程访问被拒绝。请在宿主本机重新连接并检查设置。';

export function createServiceRestart(client: ControlClient, currentInstance: () => string | undefined,
  currentWarning: () => 'real' | 'preview' | null, canRestart: () => boolean, reconnect: (signal: AbortSignal) => Promise<void>) {
  const restarting = ref(false);
  const restartError = ref('');
  const restartNotice = ref('');
  const restartOwner = new AbortController();
  const pending = ref<RestartTarget>();
  const checking = computed(() => pending.value?.instanceId === currentInstance() && !!pending.value);
  const warning = computed(() => checking.value ? 'real' : currentWarning());
  async function recheck(): Promise<void> {
    if (restarting.value || !checking.value || !pending.value || !canRestart()) return;
    const target = pending.value;
    const signal = AbortSignal.any([client.authoritySignal, restartOwner.signal]);
    restarting.value = true;
    restartError.value = '';
    try {
      await client.checkRestart(target, signal);
      await resume(target.port, signal, reconnect);
      pending.value = undefined;
    } catch {
      if (!signal.aborted) restartError.value = '连接尚未确认，请在宿主本机核对服务与端口。';
    } finally { restarting.value = false; }
  }
  const enabled = computed(() => warning.value === 'real' && canRestart());
  async function restart(): Promise<void> {
    if (restarting.value || checking.value || !enabled.value) return;
    restarting.value = true;
    restartError.value = '';
    restartNotice.value = '';
    const authority = client.authoritySignal;
    pending.value = undefined;
    try {
      const instance = currentInstance();
      if (!instance) throw new Error('control_instance_changed');
      await restartService(client, instance, restartOwner.signal, target => {
        pending.value = target;
        restartNotice.value = '等待宿主服务就绪';
      }, reconnect);
      pending.value = undefined;
    } catch (reason) {
      if (authority.aborted || restartOwner.signal.aborted) return;
      restartNotice.value = '';
      if (reason instanceof Error && reason.message === 'host_restart_observer_denied' ||
          reason instanceof ControlFailure && (reason.status === 401 || reason.status === 403))
        restartError.value = remoteAccessDenied;
      else if (pending.value) restartError.value = '已接受重启请求；如果新端口无法访问，请在宿主本机重新连接核对。';
      else restartError.value = reason instanceof ControlFailure && !reason.uncertain
        ? reason.code : '重启未确认，请检查当前服务状态。';
    } finally {
      restarting.value = false;
    }
  }

  return { warning, enabled, checking, recheck, restarting, restartError, restartNotice, restart,
    dismissError: () => { restartError.value = ''; },
    dispose: () => restartOwner.abort() };
}

export type ServiceRestart = ReturnType<typeof createServiceRestart>;
