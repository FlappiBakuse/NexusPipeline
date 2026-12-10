import assert from 'node:assert/strict';
import test from 'node:test';
import { ControlClient } from '../src/control/client';
import type { CatalogEntry, ExtensionCatalog } from '../src/control/extensions';
import type { ControlHostSettingsValues } from '../src/control/wire.generated';
import type { AppStore } from '../src/app/store';
import { PluginOperations } from '../src/pages/plugin-operations';

const extensionId = 'debug-store-sample';
const path = '/control/v1/extensions';
const candidate: CatalogEntry = {
  extensionId, artifactName: 'Sample', packageVersion: '0.5.0', kind: 'managed-code',
  minHostVersion: '0.18.0', sdkVersion: '0.1.0', artifactUrl: 'https://packages.invalid/sample.zip',
  artifactBytes: 1, artifactSha256: 'a'.repeat(64), manifestSha256: 'b'.repeat(64)
};
const catalog: ExtensionCatalog = {
  identity: { channel: 'stable', generationId: crypto.randomUUID(), sequence: 1, sha256: 'c'.repeat(64) },
  entries: [candidate], publishedAt: '2026-12-01T00:00:00Z'
};

function fixture(reply: 'completed' | 'accepted' | 'lost' | 'conflict') {
  let operationId: string | undefined;
  const journalId = crypto.randomUUID();
  let wrongJournal = false;
  let revision = 1;
  const requests: string[] = [];
  const client = new ControlClient('http://fixture.invalid', async (input, init) => {
    const uri = new URL(String(input)).pathname;
    requests.push(uri);
    if (uri === path + '/apply') {
      const request = JSON.parse(String(init?.body));
      operationId = request.operationId;
      assert.equal(request.command.expectedInstalledRevision, 0);
      assert.deepEqual(request.command.catalog, catalog.identity);
      if (reply === 'lost') throw new Error('Installation response disconnected');
      if (reply === 'conflict') return Response.json({ code: 'revision_conflict' }, { status: 409 });
      return Response.json({ operationId, journalId, status: reply }, { status: 202 });
    }
    assert.equal(uri, path + '/operations/' + operationId);
    return Response.json({
      operation: { operationId, kind: 'extension.apply', status: 'completed',
        initialJournalId: wrongJournal ? crypto.randomUUID() : journalId },
      extensionId, action: 'install', phase: 'committed', outcome: 'installed',
      resultInstalledRevision: revision, resultIsInstalled: true
    });
  });
  const store = {
    state: { capabilities: { instanceId: 'instance-a' }, settings: { saved: { revision: 1 } } },
    drafts: new Map(), dirty: new Set(), can: () => true, client, refresh: async () => {}
  } as unknown as AppStore;
  return { owner: new PluginOperations(store), requests, operationId: () => operationId,
    setRevision: (value: number) => { revision = value; },
    replaceJournal: () => { wrongJournal = true; } };
}

for (const reply of ['completed', 'accepted'] as const) {
  test(`${reply} acceptance settles by reading the same operation`, async () => {
    const { owner, operationId, requests } = fixture(reply);
    await owner.apply(candidate, 'install', undefined, catalog);
    assert.deepEqual(requests, [path + '/apply', path + '/operations/' + operationId()]);
    assert.equal(owner.state.pending, null);
    assert.equal(owner.state.error, '');
  });
}

test('a lost reply retains the original operation and rejects an obsolete installed revision', async () => {
  const { owner, operationId, requests, setRevision } = fixture('lost');
  await owner.apply(candidate, 'install', undefined, catalog);
  assert.equal(owner.state.pending?.apply?.operationId, operationId());
  setRevision(0);
  await owner.inspect();
  assert.equal(owner.state.pending?.apply?.operationId, operationId());
  assert.equal(owner.state.error, 'extension_revision_unbound');
  setRevision(1);
  await owner.inspect();
  assert.equal(owner.state.pending, null);
  assert.deepEqual(requests, [path + '/apply', ...Array(2).fill(path + '/operations/' + operationId())]);
});

test('a stale installed revision from the Host clears the rejected command without replay', async () => {
  const { owner, requests } = fixture('conflict');
  await owner.apply(candidate, 'install', undefined, catalog);
  assert.equal(owner.state.pending, null);
  assert.notEqual(owner.state.error, '');
  assert.deepEqual(requests, [path + '/apply']);
});

test('the observed journal must match the accepted journal', async () => {
  const { owner, replaceJournal } = fixture('accepted');
  const work = owner.apply(candidate, 'install', undefined, catalog);
  replaceJournal();
  await work;
  assert.ok(owner.state.pending);
  assert.equal(owner.state.error, 'extension_operation_unbound');
});

test('a saved preference may be retried after observing an unapplied runtime selection', async () => {
  const values: ControlHostSettingsValues = {
    autoStart: false, desktop: { mode: 'browser', minimizeToTray: true, openOnStartup: false },
    service: { webPort: 0, allowRemoteAccess: false, mcpEnabled: false, mcpWriteEnabled: false, mcpPort: 18291 },
    historyRetentionDays: 30, logLevel: 'info', locale: 'zhCn', proxy: { mode: 'none', url: null, userName: '' },
    updates: { checkEnabled: false, autoApplyEnabled: false, pluginAutoUpdateEnabled: false,
      channel: 'stable', sourceUrl: null, pluginSource: 'stable' },
    extensions: [], automaticRetry: { enabled: false, backoffSeconds: 5 }
  };
  let saved = { revision: 1, values };
  let reconciles = 0;
  const requests: string[] = [];
  const installed = { extensionId, installedRevision: 1, isInstalled: true, desiredEnabled: false,
    activationId: null as string | null, unavailableReason: null, capabilities: [] };
  const client = new ControlClient('http://fixture.invalid', async (input, init) => {
    const uri = new URL(String(input)).pathname;
    requests.push(uri);
    if (uri === '/control/v1/settings') {
      const command = JSON.parse(String(init?.body));
      saved = { revision: 2, values: command.values };
      return Response.json({ operationId: command.operationId, saved });
    }
    if (uri === path + '/reconcile') {
      if (++reconciles === 1) throw new Error('Reconcile request disconnected before delivery');
      installed.desiredEnabled = true;
      installed.activationId = crypto.randomUUID();
      return Response.json(installed);
    }
    assert.equal(uri, path);
    return Response.json({ hasReleaseTrust: true, items: [installed] });
  });
  const store = {
    state: { capabilities: { instanceId: 'instance-a' }, settings: { saved } },
    drafts: new Map(), dirty: new Set(), can: () => true, client, refreshSettings: async () => saved
  } as unknown as AppStore;
  const owner = new PluginOperations(store);
  await owner.enable(installed);
  await owner.inspect();
  assert.equal(owner.state.retryable, true);
  assert.deepEqual(requests, ['/control/v1/settings', path + '/reconcile', path]);
  await owner.retry();
  assert.equal(owner.state.pending, null);
  assert.deepEqual(requests, ['/control/v1/settings', path + '/reconcile', path, path, path + '/reconcile', path]);
});
