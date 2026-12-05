import { shallowReactive } from 'vue';
import { boundedBytes, type ControlClient } from './client';
import generic from '../assets/script-icons/generic.ico';
import { abortable } from './control-reads';
import { retryRead } from './client';
import type { ExtensionState } from './extensions';

type IconRevision = Pick<ExtensionState, 'extensionId' | 'installedRevision'>;
type IconLoad = {
  owner: AbortController;
  promise: Promise<void>;
  resolve: () => void;
  reject: (reason: unknown) => void;
  readers: number;
};
type IconEntry = { revision: number; complete: boolean; load?: IconLoad };
type IconCache = {
  client: ControlClient;
  authority: AbortSignal;
  owner: AbortController;
  entries: Map<string, IconEntry>;
  queue: { id: string; entry: IconEntry; load: IconLoad }[];
  active: number;
};

const icons = shallowReactive(new Map<string, string>());
let cache: IconCache | undefined;
export function loadedExtensionIcon(id?: string): string | undefined { return id ? icons.get(id) : undefined; }
export function extensionIcon(id?: string): string { return loadedExtensionIcon(id) ?? generic; }

export function clearExtensionIcons(): void {
  const current = cache;
  cache = undefined;
  current?.owner.abort();
  for (const url of icons.values()) URL.revokeObjectURL(url);
  icons.clear();
}

export async function prepareExtensionIcons(client: ControlClient, revisions: readonly IconRevision[], signal: AbortSignal,
  ids: readonly string[] | undefined): Promise<void> {
  if (ids === undefined) ids = revisions.map(item => item.extensionId);

  signal.throwIfAborted();
  const authority = client.authoritySignal;
  authority.throwIfAborted();
  let current = cache;
  if (!current || current.client !== client || current.authority !== authority) {
    clearExtensionIcons();
    const started: IconCache = { client, authority, owner: new AbortController(), entries: new Map(), queue: [], active: 0 };
    cache = current = started;
    authority.addEventListener('abort', () => { if (cache === started) clearExtensionIcons(); }, { signal: started.owner.signal });
  }
  const installed = new Map(revisions.map(item => [item.extensionId, item.installedRevision]));
  for (const [id, entry] of current.entries) {
    if (installed.get(id) === entry.revision) continue;
    entry.load?.owner.abort();
    current.entries.delete(id);
    const url = icons.get(id);
    if (url) URL.revokeObjectURL(url);
    icons.delete(id);
  }
  for (const [id, revision] of installed) {
    if (!current.entries.has(id)) current.entries.set(id, { revision, complete: false });
  }
  const pending = [...new Set(ids)].map(id => {
    const entry = current.entries.get(id);
    return entry ? joinLoad(current, id, entry, signal) : Promise.resolve();
  });
  pump(current);
  const results = await Promise.allSettled(pending);
  const failure = results.find(result => result.status === 'rejected');
  if (failure) throw failure.reason;
}

async function joinLoad(cache: IconCache, id: string, entry: IconEntry, signal: AbortSignal): Promise<void> {
  if (entry.complete) return;
  let load = entry.load;
  if (!load || load.owner.signal.aborted) {
    let resolve!: () => void, reject!: (reason: unknown) => void;
    const promise = new Promise<void>((complete, fail) => { resolve = complete; reject = fail; });
    load = { owner: new AbortController(), promise, resolve, reject, readers: 0 };
    entry.load = load;
    cache.queue.push({ id, entry, load });
  }
  const scope = AbortSignal.any([signal, cache.owner.signal, load.owner.signal]);
  load.readers++;
  try { await abortable(load.promise, scope); }
  finally { if (--load.readers === 0 && !entry.complete) load.owner.abort(); }
}

function pump(cache: IconCache): void {
  while (cache.active < 4 && cache.queue.length && !cache.owner.signal.aborted) {
    const { id, entry, load } = cache.queue.shift()!;
    if (load.owner.signal.aborted) continue;
    const signal = AbortSignal.any([cache.owner.signal, load.owner.signal]);
    cache.active++;
    void abortable(readIcon(cache.client, id, signal), signal).then(blob => {
      signal.throwIfAborted();
      if (blob) icons.set(id, URL.createObjectURL(blob));
      entry.complete = true;
    }).then(load.resolve, load.reject).finally(() => {
      if (entry.load === load) entry.load = undefined;
      cache.active--;
      pump(cache);
    });
  }
}

async function readIcon(client: ControlClient, id: string, signal: AbortSignal): Promise<Blob | undefined> {
  if (!/^[a-z][a-z0-9-]{0,79}$/.test(id)) throw new Error('extension_icon_identity_invalid');
  const { bytes, type } = await retryRead(async () => {
    const response = await client.response('/control/v1/extensions/' + id + '/icon', signal);
    return { bytes: await boundedBytes(response, 1048576, signal),
      type: response.headers.get('Content-Type')?.split(';')[0] };
  }, signal);
  if (!bytes.length) return;
  if (type !== 'image/png' && type !== 'image/x-icon') throw new Error('extension_icon_format_invalid');
  const blob = new Blob([bytes as BlobPart], { type });
  const decoding = createImageBitmap(blob).then(bitmap => {
    try {
      if (!bitmap.width || !bitmap.height || bitmap.width * bitmap.height > 16777216)
        throw new Error('extension_icon_dimensions_invalid');
    } finally { bitmap.close(); }
  });
  await abortable(decoding, signal);
  return blob;
}
