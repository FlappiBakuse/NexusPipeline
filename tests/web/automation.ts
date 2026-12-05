import assert from 'node:assert/strict';
import { ControlClient } from '../../apps/web/src/control/client';
import { createStore } from '../../apps/web/src/app/store';
import { automationSession } from '../../apps/web/src/pages/automation-editor';
import { fixture } from './automation-fixture';
import { sessionCases } from './app-session';
import { snapshotCases } from './session-snapshots';
import { sourceCases } from './automation-source';
import { automationRefreshCases, pluginRefreshCases, settingsRefreshCases } from './automation-refresh';
import { editorDirectoryCases } from './editor-directories';
export async function run(): Promise<string[]> {
  const previous = Object.getOwnPropertyDescriptor(globalThis, 'document');
  Object.defineProperty(globalThis, 'document', { configurable: true, value: Object.assign(new EventTarget(), { hidden: false }) });
  const store = createStore(new ControlClient('http://127.0.0.1', globalThis.fetch.bind(globalThis)));
  try {
    const first = automationSession(store, 'queues');
    first.notice = 'retained';
    automationSession(store, 'users').notice = 'user notice';
    assert.equal(automationSession(store, 'users').notice, 'user notice');
    assert.equal(automationSession(store, 'queues').notice, 'retained');
    const cases = ['queue owner survives page reattachment and stays separate from users'];
    const reordered = fixture();
    reordered.store.state.capabilities!.capabilities.push('automation.read');
    try {
      const before = reordered.store.state.automation!;
      const original = before.bundle.queues[0]!;
      const id = crypto.randomUUID();
      const second = { ...original, id, order: 1 };
      before.bundle = { ...before.bundle, queues: [original, second] };
      before.revisions.push({ kind: 'queue', id, revision: 7 });
      const operationId = crypto.randomUUID();
      const calls: string[] = [];
      reordered.store.client.write = async (path, _body, decode) => {
        calls.push(path);
        return decode({ operationId, catalogRevision: 2, isNew: true });
      };
      reordered.store.refreshCatalog = async () => { assert.equal(reordered.store.state.automation?.catalogRevision, 2); };
      await reordered.commands.commit({ id: operationId, kind: 'queues', action: 'move', target: '', body: {
        format: 'nexus.control.automation-reorder', version: 1, operationId, expectedCatalogRevision: 1,
        kind: 'queue', ids: [id, original.id]
      } });
      assert.deepEqual(calls, ['/control/v1/automation/reorder']);
      const after = reordered.store.state.automation!;
      assert.equal(after.bundle.queues.find(q => q.id === id)?.order, 0);
      assert.equal(after.revisions.find(r => r.id === id)?.revision, 8);
      assert.equal(after.revisions.find(r => r.id === original.id)?.revision, 2);
      assert.equal(before.revisions.find(r => r.id === id)?.revision, 7);
      assert.equal(after.bundle.schedules, before.bundle.schedules);
      cases.push('committed reorder advances all member revisions and retains unrelated collections');
    } finally { reordered.store.dispose(); }
    const rename = fixture();
    try {
      const baseline = rename.store.state.automation!, user = { id: crypto.randomUUID(), name: 'Before', order: 0 };
      baseline.bundle.users.push(user);
      baseline.revisions.push({ kind: 'user', id: user.id, revision: 4 });
      rename.store.state.capabilities!.capabilities.push('automation.read');
      const body = { ...rename.store.command(), expectedCatalogRevision: 1, users: [{ expectedRevision: 4, value: { ...user, name: 'After' } }] };
      rename.store.client.write = async (_path, _body, decode) => decode({ operationId: body.operationId, catalogRevision: 2, isNew: true });
      await rename.store.writeCatalog(body, rename.store.client.authoritySignal);
      assert.equal(rename.store.state.automation?.bundle.users[0]?.name, 'After');
      assert.equal(rename.store.state.automation?.revisions.find(r => r.id === user.id)?.revision, 5);
      assert.equal(rename.store.state.automation?.bundle.scripts, baseline.bundle.scripts);
      assert.equal(user.name, 'Before');
      rename.store.state.automation = baseline;
      rename.store.state.events = { catalogRevision: 3 };
      await rename.store.writeCatalog(body, rename.store.client.authoritySignal);
      assert.equal(rename.store.state.automation, baseline);
      cases.push('account rename publishes the confirmed name and yields to newer catalog events');
    } finally { rename.store.dispose(); }
    const reopened = fixture();
    reopened.editor.edit(reopened.queue);
    reopened.editor.editing.value = false;
    reopened.editor.releasePristine();
    reopened.store.state.automation!.catalogRevision = 2;
    const refreshed = { ...reopened.queue, name: 'Updated elsewhere' };
    reopened.store.state.automation!.revisions[0]!.revision = 2;
    reopened.editor.edit(refreshed);
    assert.equal(reopened.editor.draft.value.name, refreshed.name);
    assert.equal(reopened.session.catalogs[reopened.editor.draftKey.value], 2);
    assert.equal(reopened.session.revisions[reopened.editor.draftKey.value], 2);
    reopened.editor.draft.value = { ...refreshed, name: 'Unsaved local edit' };
    reopened.editor.edit(reopened.queue);
    assert.equal(reopened.editor.draft.value.name, 'Unsaved local edit');
    reopened.store.dispose();
    cases.push('reopening an untouched editor refreshes revisions while retaining a modified draft');
    for (const mode of ['saved', 'conflict', 'unknown', 'instance', 'new'] as const) {
      const item = fixture();
      try {
        item.store.drafts.set('unrelated-queue', { keep: true });
        item.editor.edit(mode === 'new' ? undefined : item.queue);
        const key = item.editor.draftKey.value;
        item.editor.draft.value = { ...item.editor.draft.value, name: 'First edit' };
        if (mode === 'new') {
          item.editor.editing.value = false;
          assert(item.editor.resumeNew());
          assert.equal(item.editor.draft.value.name, 'First edit');
        }
        if (mode === 'conflict' || mode === 'unknown' || mode === 'instance') item.fail(mode);
        await item.save.save();
        if (mode === 'saved' || mode === 'new') {
          assert(!item.store.drafts.has(key)); assert(!item.store.drafts.has(key + '/schedules'));
          const saved = item.store.state.automation!.bundle;
          assert.equal(saved.queues[0]!.name, 'First edit');
          item.editor.edit(saved.queues[0]);
          item.editor.draft.value = { ...item.editor.draft.value, name: 'Second edit' };
          await item.save.save();
          assert.equal(item.requests.length, 2);
          const updated = item.store.state.automation!.bundle;
          assert.equal(updated.queues[0]!.name, 'Second edit');
          assert.equal(updated.schedules[0]!.id, saved.schedules[0]!.id);
        } else if (mode === 'conflict') {
          assert(item.store.drafts.has(key));
          assert.equal(item.session.pending, null); item.editor.discard(); assert(!item.store.drafts.has(key));
        } else {
          assert(item.store.drafts.has(key));
          assert.equal(item.session.pending!.id, item.requests[0].operationId);
        }
        if (mode === 'unknown') {
          await item.save.save(); assert.equal(item.requests.length, 1);
          await item.commands.check(); assert.equal(item.requests.length, 1);
          assert.equal(item.session.pending, null); assert(!item.store.drafts.has(key));
        }
        assert(item.store.drafts.has('unrelated-queue'));
        cases.push('queue real editor save/reopen and owned draft policy: ' + mode);
      } finally { item.store.dispose(); }
    }
    const confirmed = fixture();
    try {
      confirmed.editor.edit(confirmed.queue);
      const draft = confirmed.editor.draftKey.value;
      confirmed.editor.draft.value = { ...confirmed.editor.draft.value, name: 'Already saved' };
      confirmed.store.state.capabilities!.capabilities = ['automation.write', 'automation.read'];
      const refresh = confirmed.store.refreshCatalog;
      confirmed.store.refreshCatalog = async () => { throw new Error('snapshots_unavailable'); };
      confirmed.store.client.read = async () => { throw new Error('confirmed writes need no status read'); };
      await confirmed.save.save();
      assert.equal(confirmed.session.pending?.id, confirmed.requests[0].operationId);
      assert.equal(confirmed.session.pending?.definitionCommitted, true);
      assert.match(confirmed.session.error, /已提交.*刷新/);
      await confirmed.save.save();
      assert.equal(confirmed.requests.length, 1);
      confirmed.store.refreshCatalog = refresh;
      await confirmed.commands.check();
      assert.equal(confirmed.session.pending, null);
      assert(!confirmed.store.drafts.has(draft));
      assert.equal(confirmed.store.state.automation!.bundle.queues[0]!.name, 'Already saved');
      assert.equal(confirmed.requests.length, 1);
      cases.push('refresh failure retains the confirmed operation and retries only the refresh');
    } finally { confirmed.store.dispose(); }
    return [...cases, ...await sessionCases(), ...await snapshotCases(), ...await sourceCases(),
      ...await automationRefreshCases(), ...await settingsRefreshCases(), ...await pluginRefreshCases(), ...await editorDirectoryCases()];
  } finally {
    store.dispose();
    if (previous) Object.defineProperty(globalThis, 'document', previous);
    else Reflect.deleteProperty(globalThis, 'document');
  }
}
