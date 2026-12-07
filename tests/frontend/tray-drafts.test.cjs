'use strict';
const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');

test('tray drafts retain ordinary form state for the original instance and exclude protected values', () => {
  const ts = require(process.env.NEXUS_FRONTEND_TYPESCRIPT);
  const filename = path.resolve(__dirname, '../../apps/web/src/app/editor-drafts.ts');
  const compiled = ts.transpileModule(fs.readFileSync(filename, 'utf8'), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 }
  }).outputText;
  const exports = {};
  new Function('exports', compiled)(exports);
  const { saveTrayDraft, restoreTrayDraft, EditorDraftStore } = exports;
  const instance = '10000000-0000-4000-8000-000000000000';
  const id = '20000000-0000-4000-8000-000000000000';
  const editor = 'automation/' + instance + '/users/users/' + id;
  const account = 'account-bindings/' + instance + '/' + id;
  const notification = 'notification/editor/' + instance + '/new/smtp';
  globalThis.location = { hash: '#/users' };
  let route;
  globalThis.history = { replaceState: (_value, _title, fragment) => { route = fragment; } };
  const state = () => ({ state: { capabilities: { instanceId: instance } }, drafts: new Map(), dirty: new Set(),
    editors: new EditorDraftStore(error => { throw error; }), client: { pendingWrites: 0, setExitBlocked(blocked) { this.blocked = blocked; } } });
  const before = state();
  before.drafts.set(editor, { name: 'unsaved display name' });
  before.drafts.set(account, { items: [id] });
  before.drafts.set(notification, { draft: { name: 'unsaved notification' } });
  before.drafts.set('protected-state', { cookie: 'sensitive input' });
  before.dirty.add(editor);
  before.editors.target(instance, 'users', id).protect('credentials', () => ({ inputs: new Map([['cookie', 'sensitive input']]),
    actions: new Map() }), value => value.inputs.clear());
  assert.equal(before.editors.hasCredentialDraft(), true);
  before.editors.settle(instance, 'users', id, 'cancel');
  before.editors.target(instance, 'notification', 'new/smtp').protect('credentials',
    () => ({ values: { 'smtp-password': 'sensitive input' } }), value => { value.values['smtp-password'] = ''; });
  assert.equal(before.editors.hasCredentialDraft(), true);
  before.client.pendingWrites = 1;
  assert.equal(saveTrayDraft(before), undefined);
  before.client.pendingWrites = 0;
  const encoded = saveTrayDraft(before);
  assert.equal(before.client.blocked, true);
  assert.equal(encoded.includes('sensitive input'), false);
  const after = state();
  restoreTrayDraft(after, id, encoded);
  assert.equal(after.drafts.size, 0);
  restoreTrayDraft(after, instance, encoded);
  assert.equal(after.drafts.get(editor).name, 'unsaved display name');
  assert.deepEqual(after.drafts.get(account).items, [id]);
  assert.equal(after.drafts.get(notification).draft.name, 'unsaved notification');
  assert.equal(after.dirty.has(editor), true);
  assert.equal(after.editors.hasCredentialDraft(), false);
  assert.equal(route, '#/users');
});
