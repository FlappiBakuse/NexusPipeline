import { expect, test, vi } from 'vitest';
import { createApp, nextTick } from 'vue';
import App from '../../apps/web/src/app/App.vue';
import { createStore } from '../../apps/web/src/app/store';
import PageActions from '../../apps/web/src/components/PageActions.vue';
import { ControlClient, objectValue } from '../../apps/web/src/control/client';
import { readLiveScreenshot } from '../../apps/web/src/control/live-screenshot';

const instanceId = 'remote-test-host';
const initialHash = () => history.replaceState(null, '', '#/emulators');
const values = { theme: 'dark', locale: 'zh-CN', dashboardCards: [], pinnedSettings: [], collapsedSettings: [] };
const access = ['automation.read', 'automation.write', 'automation.declare', 'notifications.read'];
const frontendRoute = '/control/v1/extensions/example/frontend/instance/invoke/read';

function sessionFixture() {
  let stream = { id: 'real', revision: 12 };
  let token = 'first-token';
  let notify: ReadableStreamDefaultController<Uint8Array> | undefined;
  let grants = 0;
  let sseAuthorizationRejected = false;
  let coreOffline = false;
  const background = Promise.withResolvers<Response>();
  let backgroundStarted = false;
  const send: typeof fetch = async (input, init) => {
    const path = new URL(String(input)).pathname.replace('/control/v1/', '');
    const authorization = new Headers(init?.headers).get('Authorization');
    if (authorization !== 'Bearer ' + token) {
      return Response.json({ code: 'access_denied' }, { status: 401 });
    }
    const revision = stream.revision;
    if (coreOffline && path === 'capabilities') throw new TypeError('fetch failed');
    switch (path) {
      case 'events/snapshot': return Response.json({ instanceId, streamId: stream.id, sequence: revision,
        state: { catalogRevision: revision, settingsRevision: revision, interfaceRevision: revision, mutationSequence: revision } });
      case 'events':
        if (sseAuthorizationRejected) return Response.json({ code: 'access_denied' }, { status: 401 });
        return new Response(new ReadableStream({ start(controller) {
          notify = controller;
          init?.signal?.addEventListener('abort', () => {
            if (notify === controller) { notify = undefined; controller.close(); }
          }, { once: true });
        } }));
      case 'capabilities': return Response.json({ instanceId, hostVersion: 'test', capabilities: access });
      case 'automation': return Response.json({ catalogRevision: revision, bundle: {
        users: [], scripts: [], bindings: [], queues: [], schedules: [], roots: [], emulatorGroups: [], emulatorInstances: []
      }, roots: [], revisions: [] });
      case 'settings': return Response.json({ saved: { revision }, restartReasons: [] });
      case 'status': return Response.json({ instanceId, processId: revision });
      case 'settings/interface': return Response.json({ revision, values });
      case 'extensions/frontend': return Response.json({ connectionKind: 'remote', extensions: [] });
      case 'extensions/clients':
        grants++;
        return Response.json({ clientId: crypto.randomUUID(), token: String(grants).repeat(64),
          expiresAt: new Date(Date.now() + 60000).toISOString() });
      case 'notifications': backgroundStarted = true; return background.promise;
      case 'capability-denied': return Response.json({ code: 'control_capability_denied' }, { status: 403 });
      case 'throttled': return Response.json({ code: 'authentication_throttled' }, { status: 429 });
      case 'media/previews': return Response.json({ code: 'media_waiting_run' }, { status: 409 });
      default: return Response.json({});
    }
  };
  function endStream(): void {
    const previous = notify;
    notify = undefined;
    previous?.close();
  }
  return { send, endStream, background, rotate: () => { token = 'second-token'; },
    setCoreOffline: (offline: boolean) => { coreOffline = offline; },
    switchStream: () => { stream = { id: 'simulation', revision: 1 }; endStream(); },
    rejectSse: () => { sseAuthorizationRejected = true; endStream(); },
    get connected() { return !!notify; }, get grants() { return grants; },
    get backgroundStarted() { return backgroundStarted; } };
}

test('validates before sending, mounts remote page actions, and returns to the same route after rotation', async () => {
  const originalUrl = location.href;
  initialHash();
  const fixture = sessionFixture();
  const fetcher = vi.fn(fixture.send);
  vi.stubGlobal('fetch', fetcher);
  const root = document.body.appendChild(document.createElement('div'));
  const app = createApp(App).component('PageActions', PageActions);
  const form = () => root.querySelector<HTMLFormElement>('.authentication')!;
  const input = () => form().querySelector('input')!;
  const enter = (value: string) => {
    input().value = value;
    input().dispatchEvent(new Event('input', { bubbles: true }));
  };
  try {
    app.mount(root);
    await vi.waitFor(() => expect(form()).toBeTruthy());
    fetcher.mockClear();
    form().requestSubmit();
    await nextTick();
    expect(input().getAttribute('aria-invalid')).toBe('true');
    expect(document.activeElement).toBe(input());
    expect(form().textContent).toContain('请输入远程访问令牌。');
    enter('中文令牌');
    await nextTick();
    expect(form().querySelector('.auth-field-error')).toBeNull();
    form().requestSubmit();
    await nextTick();
    expect(form().textContent).toContain('令牌格式无效');
    expect(input().value).toBe('中文令牌');
    expect(form().getAttribute('aria-busy')).toBe('false');
    for (const invalid of ['   ', 'abc', ' first-token', 'first-token ', 'a'.repeat(257)]) {
      enter(invalid);
      form().requestSubmit();
      await nextTick();
      expect(input().getAttribute('aria-invalid')).toBe('true');
      expect(input().value).toBe(invalid);
    }
    expect(fetcher).not.toHaveBeenCalled();
    enter('first-token');
    form().requestSubmit();
    await vi.waitFor(() => {
      expect(root.querySelector('.emulators-page .page-empty button[slot=actions]')?.textContent).toContain('添加模拟器');
      expect(fixture.backgroundStarted).toBe(true);
      expect(form()).toBeNull();
      expect(fixture.connected).toBe(true);
    });
    fixture.background.resolve(Response.json({ code: 'connection_lost' }, { status: 409 }));
    await vi.waitFor(() => expect(performance.getEntriesByName('nexus.pages.preparation-failed')).not.toHaveLength(0));
    expect(form()).toBeNull();
    fixture.rotate();
    root.querySelector<HTMLAnchorElement>('a[href="#/scripts"]')!.click();
    await vi.waitFor(() => expect(form()?.textContent).toContain('令牌无效或已轮换'));
    expect(root.querySelector('.app-page')).toBeNull();
    enter('second-token');
    form().requestSubmit();
    await vi.waitFor(() => {
      expect(location.hash).toBe('#/scripts');
      expect(root.querySelector('.automation-empty button[slot=actions]')?.textContent).toContain('新建脚本实例');
      expect(form()).toBeNull();
    });
    fixture.setCoreOffline(true);
    root.querySelector<HTMLAnchorElement>('a[href="#/emulators"]')!.click();
    const reconnect = () => form()?.querySelector<HTMLButtonElement>(':scope > button[type="button"]');
    await vi.waitFor(() => expect(reconnect()?.textContent).toContain('重新连接'));
    fixture.setCoreOffline(false);
    reconnect()!.click();
    await vi.waitFor(() => {
      expect(location.hash).toBe('#/emulators');
      expect(root.querySelector('.emulators-page .page-empty button[slot=actions]')?.textContent).toContain('添加模拟器');
      expect(form()).toBeNull();
    });
  } finally {
    performance.clearMarks('nexus.pages.preparation-failed');
    fixture.background.resolve(Response.json({}));
    app.unmount();
    root.remove();
    vi.unstubAllGlobals();
    history.replaceState(null, '', originalUrl);
  }
});

test('a delayed rejection from an earlier credential leaves the replacement authority active', async () => {
  const previous = Promise.withResolvers<Response>();
  const rejected = vi.fn();
  const client = new ControlClient(location.origin, () => previous.promise);
  client.onCredentialRejected(rejected);
  client.authenticate('first-token');
  const read = client.read('/control/v1/capabilities', objectValue);
  client.authenticate('second-token');
  previous.resolve(Response.json({ code: 'access_denied' }, { status: 401 }));
  await expect(read).rejects.toMatchObject({ status: 401 });
  expect(rejected).not.toHaveBeenCalled();
  expect(client.authoritySignal.aborted).toBe(false);
  expect(client.headers().get('Authorization')).toBe('Bearer second-token');
});

test('the event feed accepts lower revisions after a Host switch and requests a fresh plugin grant', async () => {
  const fixture = sessionFixture();
  const client = new ControlClient(location.origin, fixture.send);
  client.authenticate('first-token');
  const store = createStore(client);
  try {
    await store.start();
    await vi.waitFor(() => expect(fixture.connected).toBe(true));
    expect(store.state.automation?.catalogRevision).toBe(12);
    await client.read(frontendRoute, objectValue);
    store.state.uncertainOperation = 'original-operation';
    fixture.switchStream();
    await vi.waitFor(() => expect(store.state.preparationRevision).toBe(1), { timeout: 4500 });
    expect(store.state.automation?.catalogRevision).toBe(1);
    expect(store.state.settings?.saved.revision).toBe(1);
    expect(store.state.interface?.revision).toBe(1);
    expect(store.state.status?.processId).toBe(1);
    expect(store.state.uncertainOperation).toBe('original-operation');
    await client.read(frontendRoute, objectValue);
    expect(fixture.grants).toBe(2);
  } finally { store.dispose(); }
});

test.each(['events', 'screenshot'])('a rejected %s stops the old authority and preserves the pending write', async source => {
  const fixture = sessionFixture();
  const client = new ControlClient(location.origin, fixture.send);
  const store = createStore(client);
  client.authenticate('first-token');
  try {
    await store.start();
    await vi.waitFor(() => expect(fixture.connected).toBe(true));
    const authority = client.authoritySignal;
    store.state.uncertainOperation = 'original-operation';
    await expect(client.read('/control/v1/capability-denied', objectValue)).rejects.toMatchObject({ status: 403 });
    await expect(client.read('/control/v1/throttled', objectValue)).rejects.toMatchObject({ status: 429 });
    expect(authority.aborted).toBe(false);
    const capture = () => readLiveScreenshot(client, store.media, { runId: 'run', attemptId: 'attempt' },
      new AbortController().signal);
    if (source === 'events') fixture.rejectSse();
    else {
      await expect(capture()).resolves.toEqual({ state: 'waiting_run' });
      fixture.rotate();
      await expect(capture()).rejects.toBeDefined();
    }
    await vi.waitFor(() => expect(store.state.credentialRejected).toBe(true), { timeout: 4500 });
    expect(store.state.capabilities).toBeNull();
    expect(store.state.uncertainOperation).toBe('original-operation');
    expect(authority.aborted).toBe(true);
    expect(client.hasBearer).toBe(false);
    expect(fixture.connected).toBe(false);
  } finally { store.dispose(); }
});

test('remote appearance is scoped to the browser and survives a host preference refresh', async () => {
  const fixture = sessionFixture();
  const send = vi.fn(fixture.send);
  const client = new ControlClient(location.origin, send);
  client.authenticate('first-token');
  const key = 'nexus.appearance/' + instanceId;
  localStorage.removeItem(key);
  const store = createStore(client);
  try {
    await store.start();
    const current = store.state.interface!;
    await store.saveInterface({ ...current.values, theme: 'light', locale: 'en-US', dashboardCards: ['heatmap-90d'], dashboardSizes: { 'heatmap-90d': 'large' } },
      current.revision, undefined);
    expect((await store.inspectInterface()).values).toMatchObject({ theme: 'light', locale: 'en-US', dashboardCards: ['heatmap-90d'], dashboardSizes: { 'heatmap-90d': 'large' } });
    expect(store.state.interface?.revision).toBe(current.revision);
    expect(send.mock.calls.some(([url]) => String(url).includes('interface/change'))).toBe(false);
    expect(Object.keys(JSON.parse(localStorage.getItem(key)!)).sort()).toEqual(
      ['dashboardAvailableCards', 'dashboardCards', 'dashboardSizes', 'locale', 'theme']);
  } finally {
    store.dispose();
    localStorage.removeItem(key);
  }
});
