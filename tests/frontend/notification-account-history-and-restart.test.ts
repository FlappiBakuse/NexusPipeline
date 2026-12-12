import { beforeAll, expect, test, vi } from 'vitest';
import { page } from 'vitest/browser';
import { createApp, Fragment, h, nextTick, type VNode } from 'vue';
import AppDebugNotices from '../../apps/web/src/app/AppDebugNotices.vue';
import { locale } from '../../apps/web/src/app/locale';
import { createStore, type AppRoute } from '../../apps/web/src/app/store';
import FormNumber from '../../apps/web/src/components/FormNumber.vue';
import FormSelect from '../../apps/web/src/components/FormSelect';
import type { AccountSummary } from '../../apps/web/src/control/automation';
import type { ActiveStep } from '../../apps/web/src/control/execution';
import type { AttemptFacts, HistoryDisplay, RecordRow } from '../../apps/web/src/control/records';
import { ControlClient, integerValue, objectValue } from '../../apps/web/src/control/client';
import { settings } from '../../apps/web/src/control/models';
import type { AutomationBundle } from '../../apps/web/src/control/wire.generated';
import { FrontendRegistry, registryKey } from '../../apps/web/src/extensions/frontend-registry';
import AutomationRows from '../../apps/web/src/pages/AutomationRows.vue';
import HistoryDetail from '../../apps/web/src/pages/HistoryDetail.vue';
import NotificationEditor from '../../apps/web/src/pages/NotificationEditor.vue';
import SettingsPage from '../../apps/web/src/pages/SettingsPage.vue';
import { notificationEditorPort } from '../../apps/web/src/pages/notification-commands';
import { newNotification } from '../../apps/web/src/pages/notification-types';
import { restartService } from '../../apps/web/src/pages/service-restart';
import { registerElements } from '../../apps/web/src/ui/register-elements';
import '../../apps/web/src/styles/theme.css';
import '../../apps/web/src/styles/painted-controls.css';
import '../../apps/web/src/ui/theme.css';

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

test('rejects notification byte limits and case-insensitive duplicates before sending', async () => {
  const instanceId = crypto.randomUUID();
  const task = { ...newNotification('generic'), id: 'prior', name: 'Already Saved', revision: 1 };
  const requests: string[] = [];
  const store = createStore(new ControlClient(location.origin, async input => {
    requests.push(new URL(String(input)).pathname);
    return Response.json({ code: 'unexpected_request' }, { status: 400 });
  }));
  store.state.capabilities = { instanceId, hostVersion: 'fixture', capabilities: ['notifications.write'] };
  const port = notificationEditorPort(store, instanceId, 'new/generic');
  const view = mount(() => h('nexus-modal', { open: true }, [
    h(NotificationEditor, { task: null, tasks: [task], port, visible: true, channel: 'generic', catalogRevision: 1,
      footer: '#fixture-notification-actions' }),
    h('div', { id: 'fixture-notification-actions', slot: 'footer' })
  ]));
  try {
    const name = view.node.querySelector<HTMLInputElement>('[data-notification-input="name"]')!;
    const remark = view.node.querySelector<HTMLElement>('[data-notification-input="remark"]')!;
    const text = remark.shadowRoot!.querySelector('textarea')!;
    const save = view.node.querySelector<HTMLButtonElement>('.actions button.primary')!;
    const enter = (field: HTMLInputElement | HTMLTextAreaElement, value: string) => {
      field.value = value;
      field.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
    };
    enter(name, '你'.repeat(22));
    await nextTick();
    enter(text, '好'.repeat(171));
    await nextTick();
    save.click();
    expect(document.activeElement).toBe(name);
    expect(name.getAttribute('aria-invalid')).toBe('true');
    expect(text.getAttribute('aria-invalid')).toBe('true');
    expect(name.value).toBe('你'.repeat(22));
    enter(name, 'already saved');
    await nextTick();
    enter(text, 'short');
    await nextTick();
    expect(text.getAttribute('aria-invalid')).toBe('false');
    save.click();
    expect(name.getAttribute('aria-invalid')).toBe('true');
    expect(document.activeElement).toBe(name);
    expect(requests).toEqual([]);
  } finally { view.dispose(); store.dispose(); }
});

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
    h(NotificationEditor, { task, tasks: [task], port, visible: true, channel: 'generic', catalogRevision: 1, footer: '#fixture-notification-actions' }),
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

test.each([600, 375])('lays out history tasks with adjacent attempt details at %i px', async width => {
  await page.viewport(width, 800);
  const runId = 'history-layout', attemptId = 'final';
  const facts: AttemptFacts = { runId, attemptId, ordinal: 1, engine: 'succeeded', business: 'succeeded',
    lifecycle: 'completed', recovery: 'notRequired', reasonCode: 'succeeded' };
  const row: RecordRow = { runId, automationId: 'queue', userId: null, endedAt: '2026-08-01T00:00:00Z',
    durationKind: 'measured', durationMilliseconds: 1000, endTimeKind: 'measuredTerminal', finalAttempt: facts };
  const steps: ActiveStep[] = ['one', 'two'].map(stepId => ({
    stepId, scriptId: stepId, userId: stepId === 'one' ? 'operator' : null, bindingId: null, dependsOn: [],
    phase: 'completed', logRoles: [], tasks: [{ taskId: stepId, title: 'Task ' + stepId, dependencies: [],
      isEnabled: true, isSelected: true, state: 'succeeded' }]
  }));
  const display: HistoryDisplay = { runId, targetName: 'Nightly', userName: null, mode: 'auto', maximumAttempts: 1,
    startedAt: '2026-08-01T00:00:00Z', attempts: [], steps: [
      { stepId: 'one', scriptName: 'First script' }, { stepId: 'two', scriptName: 'Second script' }
    ], accounts: [{ userId: 'operator', name: 'Operator', stepIds: ['one'] }] };
  let groupCount = 1;
  const store = createStore(new ControlClient(location.origin, async input => {
    const route = new URL(String(input)).pathname.split('/').at(-1);
    if (route === 'attempts') return Response.json({ items: [{ facts }] });
    if (route === 'display') return Response.json(display);
    return Response.json({ runId, attemptId, steps: steps.slice(0, groupCount) });
  }));
  try {
    for (const count of [1, 2]) {
      groupCount = count;
      const view = mount(() => h(HistoryDetail, { store, row, attemptId: '', visible: true }));
      try {
        await expect.poll(() => view.node.querySelectorAll('.history-tasks .task-card').length).toBe(count);
        const tasks = view.node.querySelector<HTMLElement>('.history-tasks')!;
        const attempt = view.node.querySelector<HTMLElement>('.history-attempt-card')!;
        expect(tasks.hasAttribute('data-surface')).toBe(false);
        expect(getComputedStyle(tasks).boxShadow).toBe('none');
        expect(getComputedStyle(tasks).borderTopWidth).toBe('0px');
        expect(getComputedStyle(tasks).paddingInlineStart).toBe('0px');
        expect(tasks.querySelector('header')!.getBoundingClientRect().left)
          .toBe(attempt.querySelector('header')!.getBoundingClientRect().left);
        expect([...tasks.querySelectorAll('h4')].map(item => item.textContent))
          .toEqual(count === 1 ? [] : ['First script · Operator', 'Second script']);
        expect([...tasks.querySelectorAll('.task-group')].map(item => getComputedStyle(item).borderTopWidth))
          .toEqual(count === 1 ? ['0px'] : ['0px', '1px']);
        expect(tasks.scrollWidth).toBeLessThanOrEqual(tasks.clientWidth);
      } finally { view.dispose(); }
    }
  } finally { store.dispose(); await page.viewport(1280, 800); }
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
      const dialog = () => view.node.querySelector('.restart-notice + nexus-confirm-dialog');
      await expect.poll(dialog).not.toBeNull();
      expect(restartId).toBe('');
      dialog()!.dispatchEvent(new CustomEvent('nexus-confirm'));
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
      expect(store.restart.checking.value).toBe(true);
      expect(view.node.querySelector('.restart-notice .primary')).toBeNull();
      const prior = restartId;
      await store.restart.restart();
      expect(restartId).toBe(prior);
    } else {
      expect(writes).toHaveLength(1);
      expect(writes[0]!.values.service.allowRemoteAccess).toBe(false);
      expect(confirmations).toEqual(mode === 'disable-lost' ? ['/control/v1/operations/' + writes[0]!.operationId] : []);
      expect(view.node.querySelector('.restart-notice .primary')).toBeNull();
      await store.restart.restart();
      expect(restartId).toBe('');
    }
  } finally { view.dispose(); store.dispose(); locale.value = previous; }
});

test('keeps invalid settings inputs visible without sending settings or token writes', async () => {
  const instanceId = crypto.randomUUID(), baselineClient = fixtureClient(instanceId, 'fixture', () => {});
  baselineClient.authenticate('restart-browser-fixture');
  const baseline = await baselineClient.read('/control/v1/settings', settings);
  baseline.saved.values.service.mcpEnabled = true;
  const writes: string[] = [], tokenDispositions: string[] = [];
  const store = createStore(new ControlClient(location.origin, async (input, init) => {
    if (init?.method === 'POST') writes.push(new URL(String(input)).pathname);
    if (String(input).includes('/local/secrets/')) return Response.json({ revision: 1, isConfigured: true, isReadable: false });
    return Response.json(baseline);
  }));
  store.state.page = 'settings';
  store.state.settings = baseline;
  store.state.capabilities = { instanceId, hostVersion: 'fixture',
    capabilities: ['settings.read', 'settings.write', 'secrets.status', 'secrets.write'] };
  store.state.interface = { revision: 1, operationId: '', values: {
    theme: 'light', locale: 'zh-CN', dashboardCards: [], pinnedSettings: ['proxy'], collapsedSettings: []
  } };
  const fetchReal = globalThis.fetch.bind(globalThis);
  const spy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    if (!String(input).endsWith('/control-token/change-from-settings')) return fetchReal(input, init);
    const headers = new Headers(init?.headers);
    tokenDispositions.push(headers.get('Nexus-Secret-Disposition')!);
    return Response.json({ operationId: headers.get('Nexus-Operation-Id'),
      revision: Number(headers.get('Nexus-Expected-Revision')) + 1, isConfigured: false, isReadable: false });
  });
  const view = mount(() => h(SettingsPage, { store, visible: true }));
  try {
    const selectCategory = async (category: 'proxy' | 'service' | 'remote') => {
      const tab = view.node.querySelector<HTMLButtonElement>('.categories [aria-controls=settings-' + category + ']')!;
      if (tab.getAttribute('aria-expanded') !== 'true') tab.click();
      await expect.poll(() => view.node.querySelector('#settings-' + category + ' .disclosure-reveal')?.hasAttribute('inert'))
        .toBe(false);
    };
    await selectCategory('proxy');
    const proxyMode = view.node.querySelector('#settings-proxy nexus-select')!;
    proxyMode.dispatchEvent(new CustomEvent('nexus-change', { detail: { value: '2' } }));
    const address = view.node.querySelector<HTMLInputElement>('#settings-proxy input[type=url]')!;
    await expect.poll(() => address.getAttribute('aria-invalid')).toBe('true');
    await expect.poll(() => document.activeElement === address).toBe(true);
    await selectCategory('service');
    const tabs = view.node.querySelector('#settings-service nexus-tabs')!;
    expect(view.node.querySelector('#settings-service nexus-number-input[aria-label="Web 端口"]')).toBeNull();
    tabs.shadowRoot!.querySelectorAll<HTMLButtonElement>('button')[1]!.click();
    await expect.poll(() => view.node.querySelector('#settings-service nexus-number-input[aria-label="Web 端口"]')).not.toBeNull();
    const port = view.node.querySelector('#settings-service nexus-number-input[aria-label="Web 端口"]')!;
    const number = port.shadowRoot!.querySelector('input')!;
    for (const invalid of ['80', String(baseline.saved.values.service.mcpPort)]) {
      number.focus();
      number.value = invalid;
      number.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
      await Promise.resolve();
      number.dispatchEvent(new Event('change', { bubbles: true }));
      await expect.poll(() => port.getAttribute('aria-invalid')).toBe('true');
      expect(number.value).toBe(invalid);
    }
    await selectCategory('remote');
    const token = view.node.querySelector<HTMLInputElement>('#settings-access-token')!;
    await expect.poll(() => token.disabled).toBe(false);
    token.focus();
    token.value = 'bad token!';
    token.dispatchEvent(new Event('input', { bubbles: true }));
    token.blur();
    await expect.poll(() => token.getAttribute('aria-invalid')).toBe('true');
    expect(document.activeElement).toBe(token);
    expect(token.value).toBe('bad token!');
    expect(tokenDispositions).toEqual([]);
    token.value = '';
    token.dispatchEvent(new Event('input', { bubbles: true }));
    token.blur();
    await expect.poll(() => token.hasAttribute('aria-invalid')).toBe(false);
    expect(tokenDispositions).toEqual([]);
    view.node.querySelector<HTMLButtonElement>('.token-input button.danger')!.click();
    await expect.poll(() => tokenDispositions).toEqual(['clear']);
    expect(writes).toEqual([]);
  } finally { view.dispose(); store.dispose(); spy.mockRestore(); }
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
