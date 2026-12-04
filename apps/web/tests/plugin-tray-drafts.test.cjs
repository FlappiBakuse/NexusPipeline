'use strict';
const assert = require('node:assert/strict');
const test = require('node:test');

test('tray reclaim transfers declared plugin fields to the matching editor scope', async () => {
  const { EditorDraftStore } = await import('../src/app/editor-drafts.ts');
  const { saveTrayDraft, restoreTrayDraft } = await import('../src/app/tray-drafts.ts');
  const instanceId = 'instance-a';
  globalThis.location = { hash: '#/plugin/game-checkin/tasks' };
  globalThis.history = { replaceState() {} };
  const store = () => ({
    state: { capabilities: { instanceId } }, drafts: new Map(), dirty: new Set(),
    editors: new EditorDraftStore(error => { throw error; }),
    client: { pendingWrites: 0, setExitBlocked() {} }
  });
  const scope = (state, instance = instanceId) => state.editors.target(instance, 'application.navigation')
    .child('extension/game-checkin').child('application.navigation').child('task');
  const before = store();
  const editor = scope(before);
  const draft = { name: 'edited', remark: 'ordinary', time: '13:45' };
  editor.retain('tray:ordinary', () => ({ capture: () => draft }));
  editor.retain('editor', () => ({ editorSessionId: 'old-session' }));
  const sensitive = editor.protect('credentials', () => ({ inputs: new Map([['cookie', 'secret-draft']]) }),
    value => value.inputs.clear());
  let busy = true;
  editor.guardCancel(() => !busy);
  assert.equal(saveTrayDraft(before), undefined);
  busy = false;
  assert.equal(before.editors.hasCredentialDraft(), true);
  const encoded = saveTrayDraft(before);
  assert.doesNotMatch(encoded, /secret-draft|old-session/);
  before.editors.dispose();
  assert.equal(sensitive.inputs.size, 0);
  const after = store();
  restoreTrayDraft(after, 'instance-b', encoded);
  assert.deepEqual(scope(after, 'instance-b').retain('tray:ordinary', () => ({})), {});
  restoreTrayDraft(after, instanceId, encoded);
  assert.deepEqual(scope(after).retain('tray:ordinary', () => ({})).restored, draft);
  assert.equal(after.editors.hasCredentialDraft(), false);
  const capture = scope(after).retain('tray:ordinary', () => ({}));
  capture.capture = () => ({ token: 'secret-draft' });
  assert.equal(saveTrayDraft(after), undefined);
  capture.capture = () => ({ name: '草'.repeat(1_400_000) });
  assert.equal(saveTrayDraft(after), undefined);
});
