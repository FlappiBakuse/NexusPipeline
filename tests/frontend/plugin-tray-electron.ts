import { contractFingerprint, sdkVersion, type ExtensionManifest } from '@nexuspipeline/extension-sdk';
import { EditorDraftStore } from '../../apps/web/src/app/editor-drafts';
import { hasCredentialDraft, restoreTrayDraft, saveTrayDraft } from '../../apps/web/src/app/editor-drafts';
import { FrontendRegistry } from '../../apps/web/src/extensions/frontend-registry';
import { registerElements } from '../../apps/web/src/ui/register-elements';
import type { AppStore } from '../../apps/web/src/app/store';

export async function mountCheckin(instanceId: string, encoded: string | undefined, feed: EventSource, clientId: string) {
  registerElements(customElements);
  const report = (error: unknown) => { throw error; };
  const editors = new EditorDraftStore(report);
  const client = { pendingWrites: 0, setExitBlocked() {} };
  const store = { editors, drafts: new Map(), dirty: new Set(), report,
    state: { capabilities: { instanceId } }, client } as unknown as AppStore;
  if (encoded) restoreTrayDraft(store, instanceId, encoded);
  const registry = new FrontendRegistry({ locale: 'zh-CN', appearance: 'light', translate: (_id, key) => key }, editors);
  const url = '/fixture/checkin.js';
  const { createExtension } = await import(url);
  const task = { id: 'fixture-checkin-task', name: 'Saved check-in', remark: 'Saved note', enabled: true,
    games: { cn: ['game'] }, schedules: [{ id: 'fixture-schedule', days: [1], time: '09:00', enabled: true }],
    notification: { enabled: false, notificationTaskIds: [] }, isRunning: false, nextRunAt: null, recentRun: null };
  const state = { revision: 1, configurationRevision: 1, timeZoneId: 'Asia/Tokyo', tasks: [task],
    platforms: [{ id: 'cn', name: 'CN', games: [{ id: 'game', name: 'Game' }] }], notificationTasks: [] };
  let subscriptions = 0;
  let editorSessionId: string | undefined;
  const ports = { readState: async () => state, hasRevealGrant: async () => false,
    subscribe(listener: () => void) {
      subscriptions++;
      feed.addEventListener('message', listener);
      return () => { subscriptions--; feed.removeEventListener('message', listener); };
    },
    async openEditor() {
      editorSessionId = await fetch('/fixture/checkin-editor', { method: 'POST', body: JSON.stringify({ clientId }) })
        .then(response => response.text());
      return { editorSessionId, task, fields: { cn: { configured: false, fieldGeneration: 0 } } };
    }
  };
  const extension = createExtension(ports);
  const manifest = { format: 'nexus.extension.manifest', version: 1, kind: 'managed-code', extensionId: extension.extensionId,
    capabilities: ['ui.contribute'], sdkVersion, contractFingerprint, frontend: { sdkVersion } } as ExtensionManifest;
  await registry.activate(manifest, extension);
  const element = document.body.appendChild(document.createElement('main'));
  const surface = await registry.mount('game-checkin', 'game-checkin.tasks', element, { instanceId, surfaceId: 'application.navigation' });
  const visibility = () => surface.setVisible(!document.hidden);
  document.addEventListener('visibilitychange', visibility);
  visibility();
  const key = 'script-source/20000000-0000-4000-8000-000000000000';
  const input = document.querySelector<HTMLInputElement>('#draft')!;
  input.value = String(store.drafts.get(key)?.selection ?? '');
  return {
    capture(pending: boolean) {
      client.pendingWrites = pending ? 1 : 0;
      store.drafts.set(key, { selection: input.value });
      return saveTrayDraft(store);
    },
    hasCredentials: () => hasCredentialDraft(store),
    count: () => subscriptions,
    session: () => editorSessionId
  };
}
