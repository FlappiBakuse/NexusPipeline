import { createApp, defineComponent, h, nextTick } from 'vue';
import { createStore } from '../src/app/store';
import { ControlClient } from '../src/control/client';
import type { AttemptFacts } from '../src/control/records';
import type { ActiveRun } from '../src/control/execution';
import AttemptDetail from '../src/pages/AttemptDetail.vue';
import { useAccountSummaries } from '../src/pages/account-summary';
import { registerElements } from '../src/ui/register-elements';

async function waitFor(condition: () => boolean, message: string) {
  const deadline = performance.now() + 3000;
  while (!condition()) {
    if (performance.now() > deadline) throw Error(message);
    await new Promise<void>(resolve => requestAnimationFrame(() => resolve()));
  }
}

export async function accountExecutionRevision() {
  const userId = 'fixture-user';
  const revision = { executionRevision: 1, attempts: 0, completedRuns: 0, settingsRevision: 1 };
  let requests = 0, activeCount = 0;
  const client = new ControlClient(location.origin, async input => {
    if (new URL(String(input)).pathname !== '/control/v1/automation/users/summary') throw Error('Unexpected account request');
    requests++;
    return Response.json({ catalogRevision: 1, progressRevision: requests, observedAt: new Date().toISOString(),
      items: [{ userId, activeCount, summaryReason: 'not_run', summaryTone: 'muted', runId: null, nextRunAt: null, queueId: null }] });
  });
  const store = createStore(client);
  store.state.capabilities = { instanceId: 'fixture', hostVersion: 'fixture',
    capabilities: ['automation.read', 'control.status.read', 'records.read', 'scheduling.read'] };
  store.state.automation = { catalogRevision: 1, revisions: [], roots: [], bundle: {
    format: 'nexus.automation.bundle', version: 1, bundleId: 'fixture', createdAt: new Date().toISOString(), exportKind: 'definitions',
    users: [{ id: userId, name: 'Account', order: 0 }], roots: [], scripts: [], bindings: [], queues: [], schedules: [],
    attachments: [], emulatorGroups: [], emulatorInstances: []
  } };
  store.state.events = revision;
  const mount = document.body.appendChild(document.createElement('div'));
  const app = createApp(defineComponent({ setup() {
    const summaries = useAccountSummaries(store, () => true);
    return () => h('output', summaries.items.get(userId)?.activeCount);
  } }));
  app.mount(mount);
  try {
    await waitFor(() => mount.textContent === '0', 'Initial account summary did not arrive');
    store.state.events = { ...revision, unrelated: 1 };
    await nextTick();
    if (requests !== 1) throw Error('An unrelated event refreshed the account summary');
    activeCount = 1;
    store.state.events = { ...revision, executionRevision: 2 };
    await waitFor(() => mount.textContent === '1', 'Execution revision did not publish the active account');
    activeCount = 0;
    store.state.events = { ...revision, executionRevision: 3 };
    await waitFor(() => mount.textContent === '0', 'Execution revision did not clear the active account');
  } finally {
    app.unmount();
    store.dispose();
    mount.remove();
  }
}

export async function retryAttemptOrdinals() {
  registerElements(customElements);
  const runId = crypto.randomUUID(), ids = [crypto.randomUUID(), crypto.randomUUID()];
  const requests: string[] = [];
  const client = new ControlClient(location.origin, async input => {
    const url = new URL(String(input));
    const attemptId = url.pathname.split('/')[6]!;
    if (!ids.includes(attemptId)) throw Error('Unexpected attempt identity');
    const key = { runId, attemptId, stepId: 'step', role: 'main', invocationOrdinal: 1 };
    if (url.pathname.endsWith('/logs')) return Response.json({ items: [{ position: 0, key }], nextPosition: null });
    if (url.searchParams.get('invocationOrdinal') !== '1') throw Error('Unexpected invocation identity');
    if (url.pathname.endsWith('/description')) return Response.json({ key, snapshotSha256: 'a'.repeat(64), recordedBytes: 1,
      parts: [{ index: 0, source: 'standardOutput', sizeBytes: 1 }] });
    if (!url.pathname.endsWith('/original')) throw Error('Unexpected log request');
    requests.push(attemptId);
    return new Response(attemptId === ids[0] ? 'A' : 'B');
  });
  const store = createStore(client);
  store.state.capabilities = { instanceId: 'fixture', hostVersion: 'fixture', capabilities: ['records.logs.read'] };
  const mount = document.body.appendChild(document.createElement('div'));
  const app = createApp(() => h('div', ids.map((attemptId, index) => {
    const ordinal = index + 1;
    const facts: AttemptFacts = { runId, attemptId, ordinal, engine: 'succeeded', business: 'succeeded',
      lifecycle: 'completed', recovery: 'notRequired', reasonCode: 'fixture' };
    const preparedReport: ActiveRun = { operationId: runId, runId, attemptId, ordinal, phase: 'committed',
      canCancel: false, cancellationRequested: false, steps: [{ stepId: 'step', scriptId: 'script', userId: null,
        bindingId: null, dependsOn: [], phase: 'collected', tasks: [], logRoles: ['main'], invocations: [
          { ordinal: 1, engine: 'Succeeded', business: 'Succeeded', reasonCode: 'fixture',
            startedAt: null, endedAt: null, durationMilliseconds: null }
        ] }] };
    return h(AttemptDetail, { key: attemptId, attemptId, runId, ordinal, multipleAttempts: true, facts, preparedReport, store, visible: true });
  })));
  app.mount(mount);
  try {
    const cards = [...mount.querySelectorAll<HTMLElement>('.attempt-detail')];
    for (const [index, card] of cards.entries()) {
      card.scrollIntoView();
      await waitFor(() => !!card.querySelector('.history-log-toggle'), 'The attempt log did not load');
      if (card.querySelector(':scope > header h3')?.textContent !== `第 ${index + 1} 次尝试` ||
          card.querySelector('article > header')?.textContent?.includes('第 1 次调用') !== true)
        throw Error('Attempt and invocation headings must keep their respective ordinals');
      card.querySelector<HTMLButtonElement>('.history-log-toggle')!.click();
      await waitFor(() => requests.length === index + 1, 'The selected attempt did not read its log');
      if (requests[index] !== ids[index]) throw Error('The log used the wrong attempt identity');
    }
  } finally {
    app.unmount();
    store.dispose();
    mount.remove();
  }
}
