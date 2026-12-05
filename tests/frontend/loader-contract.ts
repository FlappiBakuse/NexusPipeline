import { contractFingerprint, sdkVersion, type FrontendTransport } from '@nexuspipeline/extension-sdk';
import { FrontendLoader } from '../../apps/web/src/extensions/frontend-loader';
import { FrontendRegistry } from '../../apps/web/src/extensions/frontend-registry';
import { ControlClient } from '../../apps/web/src/control/client';
import type { MediaPool } from '../../apps/web/src/control/media-pool';

export async function loaderContract(check: (value: unknown, name: string) => void): Promise<void> {
  const registry = new FrontendRegistry({ locale: 'en', appearance: 'dark', translate: (_id, key) => key }, undefined);
  const activationId = '11111111-1111-4111-8111-111111111111';
  const entries = ['fast-fixture', 'slow-fixture'].map(extensionId => ({ activationId, manifest: {
    format: 'nexus.extension.manifest', version: 1, extensionId, artifactName: 'Fixture', displayName: 'Fixture',
    packageVersion: '0.5.0', kind: 'managed-code', minHostVersion: '0.18.0', sdkVersion, contractFingerprint,
    capabilities: ['ui.contribute'], permissions: {}, managed: { entryAssembly: 'Fixture.dll', entryType: 'Fixture.Entry' },
    frontend: { entry: 'web/main.js', styles: [], sdkVersion }
  } }));
  let release!: (surface: string) => void;
  const transports = new Map<string, FrontendTransport>();
  const state = { wait: new Promise<string>(resolve => { release = resolve; }),
    capture(id: string, transport: FrontendTransport) { transports.set(id, transport); } };
  const global = globalThis as typeof globalThis & { loaderFixture?: typeof state };
  global.loaderFixture = state;
  const downloads: string[] = [];
  const client = {
    read: async (path: string) => path.endsWith('/identity') ? { activationId } : { connectionKind: 'local', extensions: entries },
    response: async (path: string) => {
      const id = path.split('/')[4]!; downloads.push(id);
      const source = `export function createFrontend(transport) { return {
        extensionId: ${JSON.stringify(id)}, sdkVersion: ${JSON.stringify(sdkVersion)}, contractFingerprint: ${JSON.stringify(contractFingerprint)},
        async activate(context) {
          globalThis.loaderFixture.capture(${JSON.stringify(id)}, transport);
          const surface = ${JSON.stringify(id)} === 'slow-fixture' ? await globalThis.loaderFixture.wait : 'card';
          context.registerSurface({id:surface,target:'overview.cards',mount(){}});
        }
      }; }`;
      return Response.json({ entry: btoa(source), styles: [] });
    },
    query: async () => ({ available: true })
  } as unknown as ControlClient;
  const errors: unknown[] = [];
  const loader = new FrontendLoader(client, {} as MediaPool, registry, error => errors.push(error));
  const surfaces = () => registry.listSurfaces('overview.cards').map(item => item.extensionId + ':' + item.id).sort().join(',');
  const current = 'fast-fixture:card,slow-fixture:current-card';
  const flush = () => new Promise(resolve => setTimeout(resolve, 0));
  try {
    const first = loader.synchronize();
    for (let attempt = 0; attempt < 100 && (!transports.has('slow-fixture') || !registry.listSurfaces('overview.cards').length); attempt++) await flush();
    check(surfaces() === 'fast-fixture:card', 'fast plugin activates while unrelated plugin is pending');
    loader.cancelPending();
    state.wait = Promise.resolve('current-card');
    const retry = loader.synchronize();
    await Promise.all([first, retry]);
    check(surfaces() === current, 'retry during cancellation waits for the replacement activation batch');
    const result = await transports.get('fast-fixture')!.invoke('read-state', {}, new AbortController().signal) as { available: boolean };
    check(result.available, 'cancelling pending plugins preserves the completed plugin transport');
    release('cancelled-card'); await flush();
    check(surfaces() === current && !errors.length, 'late cancelled activation cannot replace the current registrations');
    const downloaded = downloads.length;
    await loader.synchronize();
    check(downloads.length === downloaded && surfaces() === current,
      'reconciliation reuses active frontend modules and contributions');
    loader.disconnect();
    let revoked = false;
    try { await transports.get('fast-fixture')!.invoke('read-state', {}, new AbortController().signal); } catch { revoked = true; }
    check(revoked, 'disconnect still revokes completed plugin transport');
  } finally { release('cancelled-card'); await loader.dispose(); delete global.loaderFixture; }

  const [entry] = entries;
  let assets = 0, identities = 0, activations = 0, revoked = false;
  global.loaderFixture = { ...state, capture() { activations++; } };
  const transient = new ControlClient('http://loader.test', async input => {
    const path = new URL(String(input)).pathname;
    if (path.endsWith('/identity')) {
      if (++identities === 2) return Response.json({ code: 'temporarily_unavailable' }, { status: 503 });
      return Response.json({ activationId: revoked && identities === 5 ? 'new-activation' : activationId });
    }
    if (path.endsWith('/assets')) {
      if (++assets === 1) throw new TypeError('Failed to fetch');
      return await client.response(path);
    }
    return Response.json({ connectionKind: 'local', extensions: [entry] });
  });
  const recovered = new FrontendLoader(transient, {} as MediaPool, registry, error => errors.push(error));
  try {
    const work = recovered.synchronize();
    for (let attempt = 0; attempt < 400 && identities < 2; attempt++) await flush();
    check(identities === 2 && activations === 1 && surfaces() === '',
      'frontend contributions wait for post-activation identity confirmation');
    await work;
    check(assets === 2 && identities === 3 && activations === 1 && !errors.length && surfaces() === 'fast-fixture:card',
      'recovering assets and the post-activation identity does not repeat plugin activation');
  } finally { await recovered.dispose(); delete global.loaderFixture; }
  global.loaderFixture = { ...state, capture() { activations++; } };
  revoked = true;
  const rejected = new FrontendLoader(transient, {} as MediaPool, registry, error => errors.push(error));
  try {
    await rejected.synchronize();
    check(activations === 2 && surfaces() === '' && errors.length === 1 &&
      (errors[0] as Error).message === 'extension_frontend_activation_changed',
      'identity change rolls back the staged frontend registrations without another activation');
  } finally { await rejected.dispose(); delete global.loaderFixture; }
}
