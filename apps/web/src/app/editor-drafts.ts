import type { DraftSettlement, EditorDraftScope } from '@nexuspipeline/extension-sdk';
import type { AppStore, ConfigurationStore } from './store';

// Plugin scopes opt in with a field-by-field snapshot. The restored value is available on their first retain.
const trayKey = 'tray:ordinary';
const extensionScope = /^extension\/[a-z0-9-]+$/u;
const privateField = /^(?:__proto__|constructor|prototype|toJSON)$|cookie|token|password|credential|protectedValues|protectedInputs|editorSessionId|secret/iu;
type TraySlot = { capture?: () => unknown; restored?: unknown };
export type TrayEditorEntry = { kind: string; id: string; path: string[]; value: unknown };

function copyOrdinary(value: unknown, depth: number): unknown {
  if (value === null || typeof value === 'string' || typeof value === 'boolean' ||
      typeof value === 'number' && Number.isFinite(value)) return value;
  if (!value || typeof value !== 'object' || depth >= 64) throw new Error('invalid_ordinary_draft');
  if (Array.isArray(value)) {
    return Array.from({ length: value.length }, (_, index) => {
      const field = Object.getOwnPropertyDescriptor(value, index);
      if (!field || !('value' in field)) throw new Error('invalid_ordinary_draft');
      return copyOrdinary(field.value, depth + 1);
    });
  }
  const prototype = Object.getPrototypeOf(value);
  if (prototype !== Object.prototype && prototype !== null) throw new Error('invalid_ordinary_draft');
  return Object.fromEntries(Object.entries(Object.getOwnPropertyDescriptors(value)).flatMap(([key, field]) => {
    if (privateField.test(key) || !('value' in field)) throw new Error('invalid_ordinary_draft');
    return field.value === undefined ? [] : [[key, copyOrdinary(field.value, depth + 1)]];
  }));
}

class DraftScope implements EditorDraftScope {
  private readonly controller = new AbortController();
  private readonly values = new Map<string, object>();
  private readonly protectedValues = new Map<string, { value: object; clear: () => void }>();
  private readonly children = new Map<string, DraftScope>();
  private readonly listeners = new Set<(reason: DraftSettlement) => void>();
  private readonly guards = new Set<() => boolean>();
  private readonly saved = new Set<() => void>();
  private readonly changes = new Set<() => void>();
  private outcome?: DraftSettlement;
  readonly signal = this.controller.signal;

  constructor(private readonly report: (error: unknown) => void) {}

  retain<T extends object>(key: string, create: () => T): T {
    this.signal.throwIfAborted();
    if (!this.values.has(key)) this.values.set(key, create());
    return this.values.get(key) as T;
  }

  protect<T extends object>(key: string, create: () => T, clear: (value: T) => void): T {
    this.signal.throwIfAborted();
    if (!this.protectedValues.has(key)) {
      const value = create();
      Object.defineProperty(value, 'toJSON', { value: () => { throw new Error('secret_draft_requires_memory_port'); } });
      this.protectedValues.set(key, { value, clear: () => clear(value) });
    }
    return this.protectedValues.get(key)!.value as T;
  }

  child(key: string): DraftScope {
    this.signal.throwIfAborted();
    let child = this.children.get(key);
    if (!child || child.signal.aborted) {
      child = new DraftScope(this.report);
      this.children.set(key, child);
    }
    return child;
  }
  disposeChild(key: string): void {
    this.children.get(key)?.settle('disposed');
    this.children.delete(key);
  }

  collectTray(path: string[], record: (path: string[], value: unknown) => void): void {
    if (this.signal.aborted) return;
    if (path.length >= 2) {
      const slot = this.values.get(trayKey) as TraySlot | undefined;
      const value = slot?.capture ? slot.capture() : slot?.restored;
      if (value !== undefined) record(path, copyOrdinary(value, 0));
    }
    for (const [key, child] of this.children) {
      if (path.length || extensionScope.test(key)) child.collectTray([...path, key], record);
    }
  }

  onSettled(listener: (reason: DraftSettlement) => void): () => void {
    if (this.outcome) { listener(this.outcome); return () => {}; }
    this.listeners.add(listener);
    return () => { this.listeners.delete(listener); };
  }
  canCancel(): boolean {
    return [...this.guards].every(ready => ready()) && [...this.children.values()].every(child => child.canCancel());
  }
  hasCredentialDraft(): boolean {
    const credential = this.protectedValues.get('credentials')?.value as {
      inputs?: Map<string, string>;
      actions?: Map<string, { action?: string; value?: string; candidateId?: string }>;
      candidates?: Map<string, unknown>;
      values?: Record<string, string>;
    } | undefined;
    const secrets = this.protectedValues.get('secrets')?.value;
    return [...(credential?.inputs?.values() ?? [])].some(Boolean) ||
      !!credential?.candidates?.size ||
      [...(credential?.actions?.values() ?? [])].some(action => !!(action.value || action.candidateId || action.action === 'clear')) ||
      Object.values(credential?.values ?? {}).some(Boolean) ||
      secrets instanceof Map && [...secrets.values()].some(draft => draft.value || draft.edit) ||
      [...this.children.values()].some(child => child.hasCredentialDraft());
  }
  guardCancel(ready: () => boolean): () => void {
    this.signal.throwIfAborted();
    this.guards.add(ready);
    return () => { this.guards.delete(ready); };
  }
  onParentSaved(listener: () => void): () => void {
    this.signal.throwIfAborted();
    this.saved.add(listener);
    return () => { this.saved.delete(listener); };
  }
  onChanged(listener: () => void): () => void {
    this.signal.throwIfAborted();
    this.changes.add(listener);
    return () => { this.changes.delete(listener); };
  }
  changed(): void {
    if (this.signal.aborted) return;
    for (const listener of this.changes) {
      try { listener(); } catch (error) { this.report(error); }
    }
  }
  parentSaved(): void {
    for (const listener of this.saved) {
      try { listener(); } catch (error) { this.report(error); }
    }
    for (const child of this.children.values()) child.parentSaved();
  }

  settle(reason: DraftSettlement): void {
    if (this.outcome) return;
    if (reason === 'cancel' && !this.canCancel()) throw new Error('editor_operation_pending');
    this.outcome = reason;
    this.controller.abort();
    for (const child of this.children.values()) child.settle(reason);
    for (const listener of this.listeners) {
      try { listener(reason); } catch (error) { this.report(error); }
    }
    for (const entry of this.protectedValues.values()) {
      try { entry.clear(); } catch (error) { this.report(error); }
    }
    this.children.clear();
    this.listeners.clear();
    this.guards.clear();
    this.saved.clear();
    this.changes.clear();
    this.protectedValues.clear();
    this.values.clear();
  }
}

export class EditorDraftStore {
  private readonly controller = new AbortController();
  readonly signal = this.controller.signal;
  private readonly targets = new Map<string, DraftScope>();
  constructor(private readonly report: (error: unknown) => void) {}

  target(instance: string, kind: string, id: string): DraftScope {
    this.signal.throwIfAborted();
    const key = JSON.stringify([instance, kind, id]);
    let scope = this.targets.get(key);
    if (!scope || scope.signal.aborted) {
      scope = new DraftScope(this.report);
      this.targets.set(key, scope);
    }
    return scope;
  }

  settle(instance: string, kind: string, id: string, reason: DraftSettlement): void {
    const key = JSON.stringify([instance, kind, id]);
    this.targets.get(key)?.settle(reason);
    this.targets.delete(key);
  }
  saved(instance: string, kind: string, id: string): void {
    this.targets.get(JSON.stringify([instance, kind, id]))?.parentSaved();
  }
  retireExtension(id: string): void {
    for (const scope of this.targets.values()) scope.disposeChild('extension/' + id);
  }

  canReclaim(): boolean { return [...this.targets.values()].every(scope => scope.canCancel()); }
  hasCredentialDraft(): boolean { return [...this.targets.values()].some(scope => scope.hasCredentialDraft()); }

  trayEntries(instance: string): TrayEditorEntry[] {
    const entries: TrayEditorEntry[] = [];
    for (const [key, scope] of this.targets) {
      const [owner, kind, id] = JSON.parse(key) as string[];
      if (owner === instance) scope.collectTray([], (path, value) => entries.push({ kind, id, path, value }));
    }
    return entries;
  }

  restoreTray(instance: string, entries: TrayEditorEntry[]): void {
    for (const { kind, id, path, value } of entries) {
      if (typeof kind !== 'string' || typeof id !== 'string' || !Array.isArray(path) || path.length < 2 ||
          !path.every(key => typeof key === 'string' && key.length > 0) || !extensionScope.test(path[0]!)) continue;
      const restored = copyOrdinary(value, 0);
      const scope = path.reduce((scope, key) => scope.child(key), this.target(instance, kind, id));
      scope.retain(trayKey, () => ({ restored }));
    }
  }

  dispose(): void {
    this.controller.abort();
    for (const scope of this.targets.values()) scope.settle('disposed');
    this.targets.clear();
  }
}

export function copyDraft<T>(value: T): T {
  return JSON.parse(JSON.stringify(value)) as T;
}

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
  if (value.length > maximumBytes || new TextEncoder().encode(value).length > maximumBytes) return;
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

export function configurationDrafts(store: ConfigurationStore, bindingId: string) {
  return store.editors.target(store.state.capabilities?.instanceId || '', 'bindings', bindingId).child('configuration');
}
