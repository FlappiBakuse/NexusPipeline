import { beforeAll, expect, test } from 'vitest';
import { createApp, Fragment, h, type VNode } from 'vue';
import AppDebugNotices from '../../apps/web/src/app/AppDebugNotices.vue';
import { locale } from '../../apps/web/src/app/locale';
import { createStore, type AppRoute } from '../../apps/web/src/app/store';
import FormNumber from '../../apps/web/src/components/FormNumber.vue';
import FormSelect from '../../apps/web/src/components/FormSelect';
import type { AccountSummary } from '../../apps/web/src/control/automation';
import { ControlClient, integerValue, objectValue } from '../../apps/web/src/control/client';
import { settings } from '../../apps/web/src/control/models';
import type { AutomationBundle } from '../../apps/web/src/control/wire.generated';
import { FrontendRegistry, registryKey } from '../../apps/web/src/extensions/frontend-registry';
import AutomationRows from '../../apps/web/src/pages/AutomationRows.vue';
import NotificationEditor from '../../apps/web/src/pages/NotificationEditor.vue';
import SettingsPage from '../../apps/web/src/pages/SettingsPage.vue';
import { notificationEditorPort } from '../../apps/web/src/pages/notification-commands';
import { newNotification } from '../../apps/web/src/pages/notification-types';
import { restartService } from '../../apps/web/src/pages/service-restart';
import { registerElements } from '../../apps/web/src/ui/register-elements';

const notificationTestPath = '/control/v1/notifications/test';
const workerPath = '/control/v1/maintenance/restart-observer.js';

beforeAll(() => registerElements(customElements));

function mount(render: () => VNode) {
  const node = document.createElement('section');
  document.body.append(node);
  const app = createApp({ render });
  app.component('FormNumber', FormNumber).component('FormSelect', FormSelect);
  app.provide(registryKey, new FrontendRegistry({ locale: locale.value, appearance: 'light', translate: (_id, key) => key }, undefined));
  app.mount(node);
  return { node, dispose() { app.unmount(); node.remove(); } };
}

function fixtureClient(instanceId: string, mode: string, observe: (path: string, init: RequestInit | undefined) => void) {
  return new ControlClient(location.origin, (input, init) => {
    const address = new URL(String(input));
    const headers = new Headers(init?.headers);
    headers.set('X-Fixture-Instance', instanceId);
    headers.set('X-Fixture-Mode', mode);
    observe(address.pathname, init);
    return fetch(input, { ...init, headers });
  });
}

test.each([
  ['success', 'en-US', 'Test notification delivered.'],
  ['failure', 'zh-CN', 'Webhook 返回 HTTP 503，请检查接收服务的状态。'],
  ['failure', 'en-US', 'The webhook returned HTTP 503. Check the receiving service.'],
  ['lost', 'en-US', 'Test notification delivered.'],
  ['stale', 'en-US', 'Test notification delivered.']
] as const)('observes one saved notification submission in %s (%s)', async (mode, language, message) => {
  const previous = locale.value;
  locale.value = language;
  const instanceId = crypto.randomUUID();
  const task = { ...newNotification('generic'), id: crypto.randomUUID(), name: 'Saved webhook', revision: 1 };
  const posts: string[] = [], reads: string[] = [];
  const client = fixtureClient(instanceId, mode, (path, init) => {
    if (path === notificationTestPath && init?.method === 'POST') posts.push(JSON.parse(String(init.body)).operationId);
    if (path.startsWith(notificationTestPath + '/')) reads.push(path);
  });
  const store = createStore(client);
  store.state.capabilities = { instanceId, hostVersion: 'fixture', capabilities: ['notifications.read', 'notifications.test'] };
  const port = notificationEditorPort(store, instanceId, task.id);
  const view = mount(() => h('nexus-modal', { open: true }, [
    h(NotificationEditor, { task, port, visible: true, channel: 'generic', catalogRevision: 1, footer: '#fixture-notification-actions' }),
    h('div', { id: 'fixture-notification-actions', slot: 'footer' })
  ]));
  try {
    const button = [...view.node.querySelectorAll('button')].find(item => item.textContent?.trim() ===
      (language === 'en-US' ? 'Test notification' : '测试通知'))!;
    await expect.poll(() => button.disabled).toBe(false);
    button.click();
    await expect.poll(() => posts.length).toBe(1);
    await expect.poll(() => reads.length, { timeout: 5000 }).toBeGreaterThanOrEqual(2);
    expect(button.disabled).toBe(true);
    const visibleMessage = () => view.node.querySelector('nexus-toast')?.shadowRoot?.querySelector('span')?.textContent;
    expect(visibleMessage()).not.toBe(message);
    const release = await fetch(`/fixtures/notifications/${instanceId}`, { method: 'POST' });
    expect(release.ok).toBe(true);
    await expect.poll(visibleMessage, { timeout: 5000 }).toBe(message);
    expect(button.disabled).toBe(false);
    expect(posts).toHaveLength(1);
    expect(new Set(reads)).toEqual(new Set([`${notificationTestPath}/${posts[0]}`]));
    const counts = await fetch(`/fixtures/notifications/${instanceId}`).then(response => response.json());
    expect(counts.posts).toBe(1);
  } finally { view.dispose(); store.dispose(); locale.value = previous; }
});

test('mixed account summary opens the exact successful run and account', async () => {
  const userId = crypto.randomUUID(), runId = crypto.randomUUID();
  const user = { id: userId, name: 'Mixed account', order: 0 };
  const summary = { userId, summaryTone: 'ok', summaryReason: 'latest', activeCount: 0, nextRunAt: null, queueId: null, runId,
    bindings: [{ runId, tone: 'ok' }, { runId: null, tone: 'muted' }] } satisfies AccountSummary & { bindings: unknown[] };
  const bundle: AutomationBundle = { format: 'nexus.automation.bundle', version: 1, bundleId: crypto.randomUUID(),
    createdAt: new Date().toISOString(), exportKind: 'definitions', users: [user], roots: [], scripts: [],
    queues: [], schedules: [], emulatorGroups: [], emulatorInstances: [], attachments: [], bindings: [] };
  const store = createStore(new ControlClient(location.origin, fetch));
  const navigation = { ...store, async navigate(page: AppRoute) { store.state.page = page; } };
  const original = location.href;
  const view = mount(() => h(AutomationRows, { kind: 'users', rows: [user], bundle, store: navigation,
    visible: true, locked: false, summaries: new Map([[userId, summary]]), summaryNow: Date.now() }));
  try {
    view.node.querySelector<HTMLButtonElement>('.summary-link')!.click();
    await expect.poll(() => location.hash).toBe(`#/history?run=${runId}&user=${userId}`);
    expect(store.state.page).toBe('history');
  } finally { history.replaceState(null, '', original); view.dispose(); store.dispose(); }
});

function workerMessage(worker: Worker, timeout: number): Promise<unknown> {
  return new Promise((resolve, reject) => {
    const owner = new AbortController();
    const options = { once: true, signal: owner.signal };
    const timer = setTimeout(() => { owner.abort(); reject(new Error('Worker message timed out')); }, timeout);
    worker.addEventListener('message', event => { clearTimeout(timer); owner.abort(); resolve(event.data); }, options);
    worker.addEventListener('error', event => { clearTimeout(timer); owner.abort(); reject(event.error ?? new Error(event.message)); }, options);
  });
}

test.each([['ready', 1], ['stale', 2]] as const)('authenticates the cross-port Worker and waits for %s identity', async (mode, count) => {
  const operationId = crypto.randomUUID(), instanceId = crypto.randomUUID();
  const client = fixtureClient(instanceId, mode, () => undefined);
  client.authenticate('restart-browser-fixture');
  const worker = new Worker(workerPath);
  try {
    expect(await workerMessage(worker, 5000)).toBe('listening');
    await client.restartHost(operationId, value => {
      const receipt = objectValue(value);
      expect(receipt.instanceId).toBe(instanceId);
      expect(receipt.operationId).toBe(operationId);
      expect(integerValue(receipt.port)).not.toBe(Number(location.port));
      return receipt;
    }, new AbortController().signal, async (reply, authorization) => {
      const observed = workerMessage(worker, 5000);
      worker.postMessage({ reply, authorization });
      await expect(observed).resolves.toBe('ready');
    });
    const counts = await fetch(`/fixtures/restart/${operationId}`).then(response => response.json());
    expect(counts).toEqual({ preflights: expect.any(Number), reads: count, authenticated: count });
    expect(counts.preflights).toBeGreaterThan(0);
  } finally { worker.terminate(); }
});

test.each(['401', '403'])('ends the restart observation after %s', async mode => {
  const instanceId = crypto.randomUUID();
  let operationId = '', accepted = false;
  const client = fixtureClient(instanceId, mode, path => { operationId = path.split('/').at(-1)!; });
  client.authenticate('restart-browser-fixture');
  await expect(restartService(client, instanceId, new AbortController().signal, () => { accepted = true; },
    async () => { throw new Error('unexpected_reconnection'); }))
    .rejects.toThrow('host_restart_observer_denied');
  expect(accepted).toBe(true);
  const counts = await fetch(`/fixtures/restart/${operationId}`).then(response => response.json());
  expect(counts).toEqual({ preflights: 1, reads: 1, authenticated: 1 });
});

test.each([
  ['401', 'en-US', 'Remote access was denied. Reconnect locally on the Host and check Settings.'],
  ['403', 'zh-CN', '远程访问被拒绝。请在宿主本机重新连接并检查设置。'],
  ['disable-lost', 'zh-CN', '远程访问被拒绝。请在宿主本机重新连接并检查设置。'],
  ['disable-lost', 'en-US', 'Remote access was denied. Reconnect locally on the Host and check Settings.'],
  ['disable-confirmed', 'en-US', 'Remote access is off. To restart, open Settings on the Host.']
] as const)('shows Settings feedback for %s in %s', async (mode, language, message) => {
  const previous = locale.value;
  locale.value = language;
  const instanceId = crypto.randomUUID();
  const settingsPath = '/control/v1/settings';
  const writes: { operationId: string; values: { service: { allowRemoteAccess: boolean } } }[] = [];
  const confirmations: string[] = [];
  let restartId = '';
  const client = fixtureClient(instanceId, mode, (path, init) => {
    if (path === settingsPath && init?.method === 'POST') writes.push(JSON.parse(String(init.body)));
    if (path.startsWith('/control/v1/operations/')) confirmations.push(path);
    if (path.startsWith('/control/v1/maintenance/restart/') && init?.method === 'POST') restartId = path.split('/').at(-1)!;
  });
  client.authenticate('restart-browser-fixture');
  const store = createStore(client);
  store.state.page = 'settings';
  store.state.capabilities = { instanceId, hostVersion: 'fixture',
    capabilities: ['settings.read', 'settings.write', 'maintenance.restart'] };
  store.state.interface = { revision: 1, operationId: '', values: {
    theme: 'light', locale: language, dashboardCards: [], pinnedSettings: ['remote'], collapsedSettings: []
  } };
  store.state.settings = await client.read(settingsPath, settings);
  const view = mount(() => h(Fragment, [h(SettingsPage, { store, visible: true }), h(AppDebugNotices, { store })]));
  try {
    expect(view.node.querySelectorAll('.restart-notice')).toHaveLength(1);
    expect(view.node.querySelector('.settings-page .restart-notice')).toBeNull();
    const restart = view.node.querySelector<HTMLButtonElement>('.app-debug-notices .restart-notice .primary')!;
    expect(restart.disabled).toBe(false);
    if (mode === '401' || mode === '403') {
      restart.click();
      await expect.poll(() => restart.getAttribute('aria-busy')).toBe('true');
    }
    else {
      const remote = view.node.querySelector('#settings-remote nexus-switch-setting')!;
      const toggle = remote.shadowRoot!.querySelector('nexus-switch')!.shadowRoot!.querySelector<HTMLButtonElement>('button')!;
      toggle.click();
    }

    const feedback = () => [...view.node.querySelectorAll('nexus-toast')]
      .map(toast => toast.shadowRoot?.querySelector('span')?.textContent);
    await expect.poll(feedback, { timeout: 5000 }).toContain(message);
    expect(store.state.settings?.saved.values.service.allowRemoteAccess).toBe(mode !== 'disable-confirmed');
    if (mode === '401' || mode === '403') {
      const counts = await fetch(`/fixtures/restart/${restartId}`).then(response => response.json());
      expect(counts).toEqual({ preflights: 1, reads: 1, authenticated: 1 });
      expect(restart.disabled).toBe(false);
    } else {
      expect(writes).toHaveLength(1);
      expect(writes[0]!.values.service.allowRemoteAccess).toBe(false);
      expect(confirmations).toEqual(mode === 'disable-lost' ? ['/control/v1/operations/' + writes[0]!.operationId] : []);
      expect(restart.disabled).toBe(true);
      await store.restart.restart();
      expect(restartId).toBe('');
    }
  } finally { view.dispose(); store.dispose(); locale.value = previous; }
});

test('ends observation at the restart deadline when the new endpoint stays unavailable', async () => {
  const instanceId = crypto.randomUUID();
  let accepted = false;
  const client = fixtureClient(instanceId, 'timeout', () => undefined);
  client.authenticate('restart-browser-fixture');
  await expect(restartService(client, instanceId, new AbortController().signal, () => { accepted = true; },
    async () => { throw new Error('unexpected_reconnection'); }))
    .rejects.toThrow('host_restart_observer_unavailable');
  expect(accepted).toBe(true);
}, 55000);
