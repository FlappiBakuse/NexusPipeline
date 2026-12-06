import { integerValue, objectValue, type ControlClient } from '../control/client';
import { createIdentity } from '../control/identity';
import { desktop } from '../app/desktop';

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

function waitForDesktopRefresh(lifetime: AbortSignal): Promise<void> {
  lifetime.throwIfAborted();
  return new Promise((resolve, reject) => {
    const signal = AbortSignal.any([lifetime, AbortSignal.timeout(50000)]);
    const owner = new AbortController();
    const options = { once: true, signal: owner.signal };
    window.addEventListener('pagehide', () => { owner.abort(); resolve(); }, options);
    signal.addEventListener('abort', () => { owner.abort(); reject(new Error('host_restart_observer_unavailable')); }, options);
  });
}

export async function restartService(client: ControlClient, instanceId: string, signal: AbortSignal, accepted: () => void): Promise<void> {
  const lifetime = AbortSignal.any([client.authoritySignal, signal]);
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
      accepted();
      if (!worker) return await waitForDesktopRefresh(lifetime);
      const observation = waitFor(worker, lifetime, 50000);
      worker.postMessage({ reply, authorization });
      const result = await observation;
      lifetime.throwIfAborted();
      if (result === 'denied') throw new Error('host_restart_observer_denied');
      if (result !== 'ready') throw new Error('host_restart_observer_unavailable');
      const url = new URL(location.href);
      url.port = String(reply.port);
      if (url.href === location.href) location.reload();
      else location.replace(url);
    });
  } finally {
    lifetime.removeEventListener('abort', stop);
    stop();
  }
}
