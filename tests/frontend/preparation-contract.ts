import { ControlClient, objectValue } from '../../apps/web/src/control/client';
import { createStore } from '../../apps/web/src/app/store';
import { interfacePreparation } from '../../apps/web/src/app/interface-preparation';
import { preparePages } from '../../apps/web/src/app/page-preparation';
import { HostSnapshots } from '../../apps/web/src/app/host-snapshots';
import { completionRefresh } from './completion-refresh-contract';
import { FrontendRegistry } from '../../apps/web/src/extensions/frontend-registry';
import type { FrontendLoader } from '../../apps/web/src/extensions/frontend-loader';
import { prepareExtensionIcons, extensionIcon, clearExtensionIcons } from '../../apps/web/src/control/extension-icons';
import type { AutomationBundle } from '../../apps/web/src/control/wire.generated';

export async function preparationContract(check: (value: unknown, name: string) => void): Promise<void> {
  const paths: string[] = [];
  const reads = (path: string) => paths.filter(request => request === path).length;
  let value = 'prepared';
  const client = new ControlClient(location.origin, async input => {
    paths.push(new URL(String(input)).pathname);
    return Response.json({ value });
  });
  const signal = new AbortController().signal;
  await client.prepareRead('/control/v1/notifications', signal);
  const snapshot = await client.read('/control/v1/notifications', objectValue);
  check(snapshot.value === 'prepared' && reads('/control/v1/notifications') === 1,
    'first page entry consumes its prepared readonly snapshot');
  value = 'refreshed';
  check((await client.read('/control/v1/notifications', objectValue)).value === 'refreshed',
    'later page refresh reads current state');
  await client.prepareRead('/control/v1/extensions', signal);
  client.authenticate(''); value = 'authenticated';
  check((await client.read('/control/v1/extensions', objectValue)).value === 'authenticated',
    'session changes revoke prepared snapshots');
  const store = createStore(client);
  store.start = async () => {};
  store.can = capability => capability === 'execution.read';
  const registry = new FrontendRegistry({ locale: 'en', appearance: 'dark', translate: (_id, key) => key }, undefined);
  let release!: () => void;
  const slow = new Promise<void>(resolve => { release = resolve; });
  const loader = { synchronize: () => slow, cancelPending() {}, progress: () => {} } as unknown as FrontendLoader;
  const preparing = interfacePreparation(store, loader, registry);
  const pending = preparing.prepare();
  await Promise.resolve();
  check(preparing.preparing.value && !preparing.surfacesReady.value, 'startup retains progress while plugins prepare');
  await new Promise(resolve => setTimeout(resolve, 0));
  const active = '/control/v1/execution/active';
  check(reads(active) === 1 && preparing.preparing.value, 'current page readonly data prepares while a plugin is still pending');
  value = 'after startup';
  check((await client.read(active, objectValue)).value === 'authenticated' && reads(active) === 1,
    'first page use consumes the prepared response without rereading the route');
  release(); await pending;
  check(reads(active) === 1, 'background preparation does not reload a consumed current page snapshot');
  check(!preparing.preparing.value && preparing.surfacesReady.value, 'prepared page and surfaces complete before presentation');
  store.start = async () => { throw new Error('authentication_failed'); };
  let denied = false;
  try { await preparing.prepare(); } catch { denied = true; }
  check(denied && preparing.surfacesReady.value && !preparing.preparing.value,
    'failed background revalidation preserves the displayed interface');
  store.start = async () => {};
  const original = globalThis.setTimeout;
  let expire: (() => void) | undefined, finish!: () => void;
  globalThis.setTimeout = ((callback: TimerHandler, delay?: number, ...args: unknown[]) => {
    if (delay === 5000) { expire = callback as () => void; return 0; }
    return original(callback, delay, ...args);
  }) as typeof setTimeout;
  try {
    loader.synchronize = () => new Promise<void>(resolve => { finish = resolve; });
    const timed = preparing.prepare();
    await Promise.resolve(); await Promise.resolve();
    expire!();
    await Promise.resolve(); await Promise.resolve(); await Promise.resolve();
    check(!preparing.failed.value && preparing.surfacesReady.value && !preparing.preparing.value,
      'slow background preparation keeps the existing interface visible without timeout errors');
    finish(); await timed;
    loader.synchronize = async () => {};
    const retry = preparing.prepare();
    check(!preparing.preparing.value, 'retry never returns an already displayed interface to the startup screen');
    await retry;
  } finally { globalThis.setTimeout = original; }
  preparing.cancel(); store.dispose();
  await startupBindingIcons(check);
  await iconPreparation(check);
  await revokedRead(check);
  await sharedReads(check);
  await summaryPreparation(check);
  await routePreparation(check);
  await preparationCancellation(check);
  await preparationFailures(check);
  await preparationRevocation(check);
  await eventRevision(check);
  await completionRefresh(check);
}

async function startupBindingIcons(check: (value: unknown, name: string) => void): Promise<void> {
  const canvas = document.createElement('canvas'); canvas.width = canvas.height = 1;
  const png = await new Promise<Blob>(resolve => canvas.toBlob(blob => resolve(blob!), 'image/png'));
  const showPluginSurfaces = Promise.withResolvers<void>();
  const requests: string[] = [];
  let directoryReads = 0;
  const revision = (extensionId: string, installedRevision: number) => ({ extensionId, installedRevision,
    isInstalled: true, desiredEnabled: true, capabilities: [] });
  let directory = [revision('unbound', 1), revision('bound', 1)];
  const client = new ControlClient(location.origin, async input => {
    const path = new URL(String(input)).pathname;
    if (path === '/control/v1/extensions') {
      directoryReads++;
      return Response.json({ hasReleaseTrust: false, items: directory });
    }
    if (path === '/control/v1/extensions/catalog/stable') return new Response(null, { status: 204 });
    const id = path.split('/')[4]!;
    requests.push(id);
    return new Response(png);
  });
  const store = createStore(client);
  store.start = async () => {
    store.state.page = 'dashboard';
    store.state.capabilities = { instanceId: 'startup-icons-fixture', hostVersion: '0.18.0', capabilities: ['extensions.read'] };
    store.state.events = { mutationSequence: 1, extensionGeneration: 'initial', initialExtensions: 'installing' };
    store.state.automation = { catalogRevision: 1, roots: [], revisions: [], bundle: {
      scripts: [{ id: 'bound-script', extensionId: 'bound' }, { id: 'unbound-script', extensionId: 'unbound' }],
      bindings: [{ id: 'binding', scriptId: 'bound-script' }], queues: []
    } as unknown as AutomationBundle };
  };
  const registry = new FrontendRegistry({ locale: 'en', appearance: 'dark', translate: (_id, key) => key }, undefined);
  const loader = { synchronize: () => showPluginSurfaces.promise, cancelPending() {} } as unknown as FrontendLoader;
  const preparing = interfacePreparation(store, loader, registry);
  const startup = preparing.prepare();
  const bound = () => extensionIcon('bound');
  const waitUntil = async (ready: () => boolean): Promise<boolean> => {
    const limit = performance.now() + 1500;
    while (!ready() && performance.now() < limit) await new Promise(resolve => setTimeout(resolve, 10));
    return ready();
  };
  try {
    check(await waitUntil(() => requests.includes('bound')) && requests[0] === 'bound' && preparing.preparing.value,
      'dashboard startup requests bound icons before presenting or visiting the script library');
    showPluginSurfaces.resolve();
    await startup;
    const initial = bound();
    store.state.page = 'users';
    check(initial.startsWith('blob:') && bound() === initial, 'user management enters with the icon prepared at dashboard startup');
    check(await waitUntil(() => extensionIcon('unbound').startsWith('blob:')) && requests.filter(id => id === 'bound').length === 1,
      'loading the binding picker reuses the prepared icon while fetching visible unbound scripts');
    const readsAtEntry = directoryReads;
    store.state.events = { ...store.state.events, mutationSequence: 2 };
    await new Promise(resolve => setTimeout(resolve, 0));
    check(directoryReads === readsAtEntry, 'an unrelated host commit does not reload the extension directory');
    directory = [];
    store.state.events = { mutationSequence: 3, extensionGeneration: 'installing', initialExtensions: 'installing' };
    check(await waitUntil(() => !bound().startsWith('blob:')), 'an empty installed directory clears its old icon');
    directory = [revision('bound', 2)];
    store.state.events = { mutationSequence: 4, extensionGeneration: 'installing', initialExtensions: null };
    check(await waitUntil(() => bound().startsWith('blob:') && bound() !== initial),
      'an installation change refreshes the bound icon without a script library visit');
    store.state.capabilities = { ...store.state.capabilities!, capabilities: [] };
    check(await waitUntil(() => !bound().startsWith('blob:')), 'revoking extension reads removes the prepared bound icon');
  } finally { showPluginSurfaces.resolve(); await startup; preparing.cancel(); store.dispose(); clearExtensionIcons(); }
}

async function iconPreparation(check: (value: unknown, name: string) => void): Promise<void> {
  let release!: () => void, finished = false;
  const wait = new Promise<void>(resolve => { release = resolve; });
  const requests: string[] = [];
  const canvas = document.createElement('canvas'); canvas.width = canvas.height = 1;
  const png = await new Promise<Blob>(resolve => canvas.toBlob(blob => resolve(blob!), 'image/png'));
  const client = new ControlClient(location.origin, async input => {
    const id = new URL(String(input)).pathname.split('/')[4]!; requests.push(id);
    if (id === 'broken-icon') return Response.json({ code: 'icon_forbidden' }, { status: 403 });
    if (id === 'slow-icon') await wait;

    return new Response(png, { headers: { 'Content-Type': 'image/png' } });
  });
  try {
    const revisions = ['broken-icon', 'slow-icon', 'third-icon', 'fourth-icon', 'last-icon']
      .map(extensionId => ({ extensionId, installedRevision: 1 }));
    const work = prepareExtensionIcons(client, revisions, new AbortController().signal, undefined)
      .then(() => { throw new Error('Expected icon fault'); }, () => { finished = true; });
    const secondary = new AbortController();
    const joined = prepareExtensionIcons(client, revisions, secondary.signal, undefined).catch(() => {});
    secondary.abort();
    await joined;
    await new Promise(resolve => setTimeout(resolve, 0));
    check(!finished, 'one icon failure does not complete readiness while another icon is pending');
    release(); await work;
    check(requests.length === revisions.length && requests.includes('last-icon') && extensionIcon('slow-icon').startsWith('blob:'),
      'icon preparation retains successful icons and attempts remaining declarations after a failure');
  } finally { release(); clearExtensionIcons(); }
}

async function preparationFailures(check: (value: unknown, name: string) => void): Promise<void> {
  const paths: string[] = [];
  const client = new ControlClient(location.origin, async input => {
    const path = new URL(String(input)).pathname;
    paths.push(path);
    return Response.json({ code: path.endsWith('/active') ? 'foreground_denied' : 'background_denied' }, { status: 403 });
  });
  const store = createStore(client);
  store.start = async () => {};
  store.state.page = 'dispatch';
  store.can = capability => capability === 'execution.read' || capability === 'notifications.read';
  const registry = new FrontendRegistry({ locale: 'en', appearance: 'dark', translate: (_id, key) => key }, undefined);
  const loader = { synchronize: async () => {}, cancelPending() {} } as unknown as FrontendLoader;
  const preparing = interfacePreparation(store, loader, registry);
  try {
    await preparing.prepare();
    const marks = performance.getEntriesByName('nexus.pages.preparation-failed') as PerformanceMark[];
    check(preparing.failed.value && preparing.surfacesReady.value && store.state.error === 'foreground_denied',
      'the current page preparation shows its original failure and presents the interface');
    check(paths.filter(path => path.endsWith('/active')).length === 1 &&
      paths.filter(path => path.endsWith('/notifications')).length === 1 && marks.at(-1)?.detail?.failedReads === 1,
      'background preparation records its failure without rerunning the settled foreground read');
  } finally { preparing.cancel(); store.dispose(); }
}

async function revokedRead(check: (value: unknown, name: string) => void): Promise<void> {
  let respond!: (value: Response) => void;
  const client = new ControlClient(location.origin, () => new Promise(resolve => { respond = resolve; }));
  const prepared = client.prepareRead('/control/v1/notifications', new AbortController().signal);
  const owner = new AbortController();
  const waiting = client.read('/control/v1/notifications', objectValue, owner.signal);
  owner.abort();
  let stopped = false;
  try { await waiting; } catch { stopped = true; }
  check(stopped, 'a page cancels its prepared snapshot wait without waiting for the underlying request');
  client.clearPrepared(); respond(Response.json({ value: 'obsolete' }));
  let revoked = false;
  try { await prepared; } catch { revoked = true; }
  check(revoked, 'revoked prepared data cannot publish after a session or write generation change');
}

async function preparationRevocation(check: (value: unknown, name: string) => void): Promise<void> {
  let started!: () => void, requests = 0;
  const first = new Promise<void>(resolve => { started = resolve; });
  const client = new ControlClient(location.origin, async (_input, init) => {
    if (++requests > 1) return Response.json({ revision: 2 });
    started();
    const signal = init!.signal!;
    return await new Promise<Response>((_resolve, reject) =>
      signal.addEventListener('abort', () => reject(signal.reason), { once: true }));
  });
  const store = createStore(client);
  store.start = async () => {};
  store.state.page = 'dispatch';
  store.can = capability => capability === 'execution.read';
  const snapshots = new HostSnapshots(client, store.state, {} as never);
  const event = { instanceId: 'instance', streamId: 'stream', sequence: 1, state: {} };
  snapshots.observe(event);
  const registry = new FrontendRegistry({ locale: 'en', appearance: 'dark', translate: (_id, key) => key }, undefined);
  const loader = { synchronize: async () => {}, cancelPending() {} } as unknown as FrontendLoader;
  const preparing = interfacePreparation(store, loader, registry);
  try {
    const ready = preparing.prepare();
    await first;
    const visible = client.read('/control/v1/execution/active', objectValue);
    snapshots.observe({ ...event, sequence: 2 });
    check((await visible).revision === 2, 'a visible read follows the current event revision after revocation');
    await ready;
    check(requests === 2 && !preparing.failed.value && !store.state.error,
      'a revoked preparation leaves no false current-page failure or background replay');
  } finally { preparing.cancel(); store.dispose(); }
}

async function sharedReads(check: (value: unknown, name: string) => void): Promise<void> {
  const responses: ((value: Response) => void)[] = [];
  const client = new ControlClient(location.origin, () => new Promise(resolve => { responses.push(resolve); }));
  const prepOwner = new AbortController(), pageOwner = new AbortController();
  const first = client.prepareRead('/control/v1/notifications', prepOwner.signal);
  const second = client.prepareRead('/control/v1/notifications', new AbortController().signal);
  const cancelled = client.read('/control/v1/notifications', objectValue, pageOwner.signal).catch(() => null);
  const page = client.read('/control/v1/notifications', objectValue);
  pageOwner.abort();
  check(await cancelled === null && responses.length === 1, 'one cancelled consumer leaves the shared preparation available');
  responses[0]!(Response.json({ value: 1 }));
  check((await first as { value: number }).value === 1 && (await second as { value: number }).value === 1 &&
    (await page).value === 1, 'concurrent preparation and page reads share one successful response');

  const reportPath = '/control/v1/records/run/attempts/attempt/report';
  const reportA = client.read(reportPath, objectValue), reportB = client.read(reportPath, objectValue);
  check(responses.length === 2, 'concurrent reads of the same archived attempt share their report');
  responses[1]!(Response.json({ value: 2 }));
  await Promise.all([reportA, reportB]);
  const next = client.read(reportPath, objectValue);
  check(responses.length === 3, 'a later report read obtains a fresh response');
  responses[2]!(Response.json({ value: 3 })); await next;

  const stale = client.prepareRead('/control/v1/notifications', new AbortController().signal).catch(() => null);
  const current = client.read('/control/v1/notifications', objectValue);
  client.invalidatePrepared();
  responses[3]!(Response.json({ value: 'old' }));
  await stale;
  for (let index = 0; index < 20 && responses.length < 5; index++) await Promise.resolve();
  check(responses.length === 5, 'a newer event invalidates an in-flight prepared snapshot');
  responses[4]!(Response.json({ value: 'new' }));
  check((await current).value === 'new', 'the visible page retries against the new event generation');

  const invalid = client.prepareRead('/control/v1/notifications', new AbortController().signal, objectValue).catch(() => null);
  responses[5]!(Response.json('invalid')); await invalid;
  const recovered = client.prepareRead('/control/v1/notifications', new AbortController().signal, objectValue);
  responses[6]!(Response.json({ value: 'valid' }));
  check((await recovered).value === 'valid', 'invalid decoded preparation is removed before retry');
}

async function summaryPreparation(check: (value: unknown, name: string) => void): Promise<void> {
  const paths: string[] = [];
  const client = new ControlClient(location.origin, async input => {
    const url = new URL(String(input)); paths.push(url.pathname + url.search);
    return Response.json(url.pathname.endsWith('/days')
      ? { totals: {}, days: [{ date: '2026-11-03' }] } : { users: [], nextUserId: null });
  });
  const store = createStore(client);
  store.state.page = 'history';
  store.state.interface = { revision: 1, values: { theme: 'dark', locale: 'zh-CN', dashboardCards: ['history-duration'],
    pinnedSettings: [], collapsedSettings: [] }, operationId: '' };
  store.can = capability => capability === 'records.read';
  const completed = new Set<string>();
  try {
    await preparePages(store, new AbortController().signal, () => {}, true, completed);
    check(paths.filter(path => path.includes('/summary/days?')).length === 1 &&
      paths.every(path => path.includes('/summary/days?') || path.includes('/summary/users?')),
      'history foreground preparation requests its own date range without the dashboard summary');
    if (innerWidth > 820) {
      const users = paths.find(path => path.includes('/summary/users?'))!;
      const before = paths.length;
      await client.read(users, objectValue);
      check(paths.length === before, 'the expanded date consumes its prepared user page');
    }
    await preparePages(store, new AbortController().signal, () => {}, false, completed);
    check(paths.filter(path => path.includes('/summary/days?')).length === 2,
      'background preparation still warms the visible dashboard summary');
  } finally { store.dispose(); }
}

async function routePreparation(check: (value: unknown, name: string) => void): Promise<void> {
  for (const [revision, cards, expected] of [[1, ['status'], false], [1, ['history-counts'], true], [0, [], true]] as const) {
    const paths: string[] = [];
    const client = new ControlClient(location.origin, async input => {
      paths.push(new URL(String(input)).pathname);
      return Response.json({ totals: {}, days: [] });
    });
    const store = createStore(client);
    store.state.page = 'dashboard';
    store.state.interface = { revision, values: { theme: 'dark', locale: 'zh-CN', dashboardCards: [...cards],
      pinnedSettings: [], collapsedSettings: [] }, operationId: '' };
    store.can = capability => capability === 'records.read';
    try {
      await preparePages(store, new AbortController().signal, () => {}, true, new Set<string>());
      check(paths.includes('/control/v1/records/summary/days') === expected,
        'dashboard summary preparation follows the actual card layout');
    } finally { store.dispose(); }
  }
  for (const page of ['scripts', 'users', 'plugins'] as const) {
    const paths: string[] = [];
    const client = new ControlClient(location.origin, async input => {
      const path = new URL(String(input)).pathname; paths.push(path);
      return Response.json(path === '/control/v1/extensions' ? { hasReleaseTrust: true, items: [] } : null);
    });
    const store = createStore(client), completed = new Set<string>();
    store.state.page = page;
    store.can = capability => capability === 'extensions.read';
    try {
      await preparePages(store, new AbortController().signal, () => {}, true, completed);
      check(paths.includes('/control/v1/extensions/catalog/stable') === (page === 'plugins'),
        'only the plugin page prepares its catalog in the foreground');
      await client.read('/control/v1/extensions', objectValue);
      await preparePages(store, new AbortController().signal, () => {}, false, completed);
      check(paths.filter(path => path === '/control/v1/extensions/catalog/stable').length === 1,
        'background preparation retains one plugin catalog after the installed list is consumed');
    } finally { store.dispose(); clearExtensionIcons(); }
  }
}

async function preparationCancellation(check: (value: unknown, name: string) => void): Promise<void> {
  let requests = 0, transportAborted = false;
  const client = new ControlClient(location.origin, async (_input, init) => {
    requests++;
    return await new Promise<Response>((_resolve, reject) => {
      init!.signal!.addEventListener('abort', () => { transportAborted = true; reject(init!.signal!.reason); }, { once: true });
    });
  });
  const store = createStore(client), controller = new AbortController();
  store.state.page = 'dashboard';
  store.state.interface = { revision: 0, values: { theme: 'dark', locale: 'zh-CN', dashboardCards: [],
    pinnedSettings: [], collapsedSettings: [] }, operationId: '' };
  try {
    store.can = () => false;
    await preparePages(store, controller.signal, () => {}, true, new Set<string>());
    check(requests === 0, 'page preparation does not read data without its capability');
    store.can = capability => capability === 'records.read';
    const pending = preparePages(store, controller.signal, () => {}, true, new Set<string>())
      .then(() => false, error => error === controller.signal.reason);
    controller.abort();
    check(await pending && transportAborted, 'cancelling foreground preparation aborts its transport');
  } finally { controller.abort(); store.dispose(); }
}

async function eventRevision(check: (value: unknown, name: string) => void): Promise<void> {
  let value = 'before-event';
  const client = new ControlClient(location.origin, async () => Response.json({ value }));
  const store = createStore(client);
  const snapshots = new HostSnapshots(client, store.state, {} as never);
  const event = { instanceId: 'instance', streamId: 'stream', sequence: 1, state: {} };
  try {
    snapshots.observe(event);
    await client.prepareRead('/control/v1/notifications', new AbortController().signal);
    value = 'after-event';
    snapshots.observe({ ...event, sequence: 2 });
    const next = await client.read('/control/v1/notifications', objectValue);
    check(next.value === 'after-event', 'a new event revision invalidates unconsumed prepared data');
  } finally { store.dispose(); }
}
