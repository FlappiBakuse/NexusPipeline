import { shallowReactive } from 'vue';
import { abortable } from './abortable';
import { boundedBytes, type ControlClient } from './client';
import { extensionIcon, loadedExtensionIcon } from './extension-icons';
import { imageFormat } from './image-format';
import type { AutomationSnapshot } from './models';
import type { AutomationScriptScript } from './wire.generated';

type ScriptIdentity = Pick<AutomationScriptScript, 'id' | 'kind' | 'extensionId'>;
type IconEntry = { revision: string; owner: AbortController };
type IconCache = {
  client: ControlClient;
  authority: AbortSignal;
  instanceId: string;
  owner: AbortController;
  entries: Map<string, IconEntry>;
  queued: Set<string>;
  active: number;
};

const icons = shallowReactive(new Map<string, string>());
let cache: IconCache | undefined;

export function loadedScriptIcon(script?: ScriptIdentity): string | undefined {
  return script?.kind === 'generic' ? icons.get(script.id) : loadedExtensionIcon(script?.extensionId);
}

export function scriptIcon(script?: ScriptIdentity): string {
  return loadedScriptIcon(script) ?? extensionIcon();
}

export function clearGenericScriptIcons(): void {
  const current = cache;
  cache = undefined;
  current?.owner.abort();
  current?.queued.clear();
  current?.entries.clear();
  for (const url of icons.values()) URL.revokeObjectURL(url);
  icons.clear();
}

export function prepareGenericScriptIcons(client: ControlClient, instanceId: string, snapshot: AutomationSnapshot,
  requested: Iterable<string>): void {
  const authority = client.authoritySignal;
  if (authority.aborted) return;
  let current = cache;
  if (!current || current.client !== client || current.authority !== authority || current.instanceId !== instanceId) {
    clearGenericScriptIcons();
    const started: IconCache = { client, authority, instanceId, owner: new AbortController(), entries: new Map(),
      queued: new Set(), active: 0 };
    cache = current = started;
    authority.addEventListener('abort', () => { if (cache === started) clearGenericScriptIcons(); }, { signal: started.owner.signal });
  }
  const roots = new Map(snapshot.roots.map(root => [root.id, root.path]));
  const revisions = new Map(snapshot.revisions.filter(item => item.kind === 'script').map(item => [item.id, item.revision]));
  const available = new Map<string, string>();
  for (const script of snapshot.bundle.scripts) {
    if (script.kind !== 'generic') continue;
    const { rootId, relative } = script.executable;
    available.set(script.id, JSON.stringify([revisions.get(script.id), rootId, roots.get(rootId), relative]));
  }
  for (const [id, entry] of current.entries) {
    if (available.get(id) === entry.revision) continue;
    entry.owner.abort();
    current.entries.delete(id);
    current.queued.delete(id);
    const url = icons.get(id);
    if (url) URL.revokeObjectURL(url);
    icons.delete(id);
  }
  for (const id of requested) {
    const revision = available.get(id);
    if (revision === undefined || current.entries.has(id)) continue;
    current.entries.set(id, { revision, owner: new AbortController() });
    current.queued.add(id);
  }
  pump(current);
}

function pump(current: IconCache): void {
  for (const id of current.queued) {
    if (current.active >= 4 || current.owner.signal.aborted) return;
    current.queued.delete(id);
    const entry = current.entries.get(id)!;
    current.active++;
    void loadIcon(current, id, entry).finally(() => {
      current.active--;
      pump(current);
    });
  }
}

async function loadIcon(current: IconCache, id: string, entry: IconEntry): Promise<void> {
  const signal = AbortSignal.any([current.owner.signal, entry.owner.signal]);
  try {
    const blob = await readIcon(current.client, id, signal);
    signal.throwIfAborted();
    if (blob) icons.set(id, URL.createObjectURL(blob));
  } catch {
    // Keep the fallback for this revision when the optional icon is unavailable.
  }
}

async function readIcon(client: ControlClient, id: string, signal: AbortSignal): Promise<Blob | undefined> {
  if (!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id)) return;
  const response = await client.response('/control/v1/automation/scripts/' + id + '/icon', signal);
  if (response.status === 204) return;
  const type = response.headers.get('Content-Type');
  if (response.status !== 200 || type?.split(';')[0] !== 'image/png') {
    await response.body?.cancel();
    return;
  }
  const bytes = await boundedBytes(response, 256 * 1024, signal);
  const { width, height } = imageFormat(bytes, type);
  if (width !== 48 || height !== 48) return;
  const blob = new Blob([bytes as BlobPart], { type: 'image/png' });
  const decoding = createImageBitmap(blob).then(bitmap => {
    try { return bitmap.width === 48 && bitmap.height === 48; }
    finally { bitmap.close(); }
  });
  if (await abortable(decoding, signal)) return blob;
}
