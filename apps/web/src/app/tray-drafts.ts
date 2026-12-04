import type { AppStore } from './store';
import type { TrayEditorEntry } from './editor-drafts';

const ordinaryDraft = /^(?:automation\/(?:page\/)?[0-9a-f-]{36}\/(?:scripts|users|queues)(?:\/(?:scripts|users|queues)\/[0-9a-f-]{36}(?:\/schedules)?)?|(?:script-paths|script-source)\/[0-9a-f-]{36}|(?:hook-paths|account-bindings)\/[0-9a-f-]{36}\/[0-9a-f-]{36})$/u;
const notificationDraft = /^notification\/(?:page\/[0-9a-f-]{36}|editor\/[0-9a-f-]{36}\/(?:[0-9a-f-]{36}|new\/(?:smtp|feishu|wecom|slack|discord|generic)))$/u;
const maximumBytes = 4 * 1024 * 1024;

function canTransfer(key: string): boolean { return ordinaryDraft.test(key) || notificationDraft.test(key); }

export function saveTrayDraft(store: AppStore): string | undefined {
  const instance = store.state.capabilities?.instanceId;
  if (!instance || store.client.pendingWrites || !store.editors.canReclaim()) return;
  const entries = [...store.drafts].filter(([key]) => canTransfer(key));
  if (entries.some(([key, value]) => notificationDraft.test(key) && (value.pending || value.busy) ||
      key.startsWith('automation/page/') && (value.pending || value.saving))) return;
  let value: string;
  try {
    value = JSON.stringify({ instance, route: location.hash, entries,
      dirty: [...store.dirty].filter(canTransfer), editors: store.editors.trayEntries(instance) });
  } catch (error) {
    store.report?.(error);
    return;
  }
  if (new TextEncoder().encode(value).length > maximumBytes) return;
  store.client.setExitBlocked(true);
  return value;
}

export function restoreTrayDraft(store: AppStore, instance: string, encoded: string): void {
  if (new TextEncoder().encode(encoded).length > maximumBytes) return;
  const draft = JSON.parse(encoded) as { instance: string; route: string; entries: [string, Record<string, unknown>][];
    dirty: string[]; editors: TrayEditorEntry[] };
  if (draft.instance !== instance) return;
  store.editors.restoreTray(instance, draft.editors);
  for (const [key, value] of draft.entries) if (canTransfer(key)) store.drafts.set(key, value);
  for (const key of draft.dirty) if (canTransfer(key)) store.dirty.add(key);
  if (draft.route.startsWith('#/')) history.replaceState(null, '', draft.route);
}

export function hasCredentialDraft(store: AppStore): boolean {
  return store.editors.hasCredentialDraft() || [...document.querySelectorAll<HTMLInputElement | HTMLTextAreaElement>(
    'input[type=password], input[data-sensitive], textarea[data-sensitive], [data-secret-field] input, [data-secret-field] textarea'
  )].some(input => input.value !== '');
}
