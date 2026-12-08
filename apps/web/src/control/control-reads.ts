

type SharedRead = {
  work: Promise<unknown>;
  controller: AbortController;
  generation: number;
  directoryScope: string | undefined;
  preparationGeneration?: number;
  users: number;
  settled: boolean;
};
type Decoder<T> = (value: unknown) => T;
export type EditorDirectory = 'extensions' | 'notifications';

export class PreparedReadRevoked extends Error {
  constructor() { super('prepared_read_revoked'); }
}

export class ControlReads {
  private readonly prepared = new Map<string, SharedRead>();
  private readonly shared = new Map<string, SharedRead>();
  private readonly directories = new Map<EditorDirectory, SharedRead>();
  private generation = 0;
  private preparationGeneration = 0;

  constructor(private readonly request: (path: string, signal?: AbortSignal) => Promise<unknown>) {}

  clear(): void {
    this.generation++;
    this.invalidatePrepared();
    for (const item of this.shared.values()) item.controller.abort(new PreparedReadRevoked());
    this.shared.clear();
    this.invalidateDirectories();
  }
  invalidateDirectories(): void {
    for (const item of this.directories.values()) item.controller.abort(new PreparedReadRevoked());
    this.directories.clear();
  }
  invalidatePrepared(): void {
    this.revokePreparations(false);
  }
  invalidateSnapshotPreparations(): void {
    this.revokePreparations(true);
  }
  private revokePreparations(preserveExtensions: boolean): void {
    this.preparationGeneration++;
    for (const [path, item] of this.prepared) {
      if (preserveExtensions && item.directoryScope !== undefined && path.endsWith('/extensions'))
        item.preparationGeneration = this.preparationGeneration;
      else this.prepared.delete(path);
    }
    for (const [path, item] of this.shared) {
      if (item.preparationGeneration === undefined || this.prepared.get(path) === item) continue;
      item.controller.abort(new PreparedReadRevoked());
      this.shared.delete(path);
    }
  }
  async prepare<T = unknown>(path: string, signal: AbortSignal, decode?: Decoder<T>, directoryScope?: string): Promise<T> {
    signal.throwIfAborted();
    const usable = (item: SharedRead | undefined): item is SharedRead => !!item && !item.controller.signal.aborted &&
      (directoryScope === undefined || item.directoryScope === directoryScope);
    let item = this.prepared.get(path);
    if (!usable(item)) {
      this.prepared.delete(path);
      if (this.prepared.size >= 32) throw new Error('prepared_read_capacity');
      item = this.shared.get(path);
      if (!usable(item)) {
        if (this.shared.size >= 32 && !this.shared.has(path)) throw new Error('prepared_read_capacity');
        item = this.startShared(path, directoryScope);
      }
      item.preparationGeneration = this.preparationGeneration;
      this.prepared.set(path, item);
    }
    try {
      const value = await this.joinShared(path, item, signal);
      return decode ? decode(value) : value as T;
    } catch (error) {
      if ((!signal.aborted || item.users === 0) && this.prepared.get(path) === item) this.prepared.delete(path);
      throw error;
    }
  }
  async read<T>(path: string, decode: Decoder<T>, signal?: AbortSignal): Promise<T> {
    signal?.throwIfAborted();
    let item = this.prepared.get(path);
    if (item) this.prepared.delete(path);
    item ||= this.shared.get(path);
    if (!item && this.shared.size < 32 && /^\/control\/v1\/records\/[^/]+\/attempts\/[^/]+\/report$/.test(path))
      item = this.startShared(path);
    if (item) {
      try { return decode(await this.joinShared(path, item, signal)); }
      catch (error) {
        if (!signal?.aborted && item.generation === this.generation && this.superseded(item))
          return this.read(path, decode, signal);
        throw error;
      }
    }
    return decode(await this.request(path, signal));
  }

  async readDirectory<T>(name: EditorDirectory, scope: string, reusable: boolean, decode: Decoder<T>, signal: AbortSignal): Promise<T> {
    signal.throwIfAborted();
    const path = '/control/v1/' + name;
    const usable = (item: SharedRead | undefined): item is SharedRead => item?.directoryScope === scope &&
      !item.controller.signal.aborted && (reusable || !item.settled);
    let current = this.directories.get(name);
    if (!usable(current)) {
      this.directories.get(name)?.controller.abort(new PreparedReadRevoked());
      const prepared = this.prepared.get(path);
      if (usable(prepared)) {
        this.prepared.delete(path);
        if (this.shared.get(path) === prepared) this.shared.delete(path);
        prepared.preparationGeneration = undefined;
        current = prepared;
      } else {
        current = this.open(path, scope);
      }
      this.directories.set(name, current);
    }
    try {
      const value = await this.joinShared(path, current, signal);
      return decode(structuredClone(value));
    } catch (error) {
      if ((!signal.aborted || current.users === 0) && this.directories.get(name) === current) this.directories.delete(name);
      throw error;
    }
  }

  private open(path: string, directoryScope?: string): SharedRead {
    const controller = new AbortController();
    const work = this.request(path, controller.signal);
    const item: SharedRead = { work, controller, generation: this.generation, directoryScope, users: 0, settled: false };
    const finish = () => { item.settled = true; };
    void work.then(finish, finish);
    return item;
  }
  private startShared(path: string, directoryScope?: string): SharedRead {
    const item = this.open(path, directoryScope);
    this.shared.set(path, item);
    const finish = () => { if (this.shared.get(path) === item) this.shared.delete(path); };
    void item.work.then(finish, finish);
    return item;
  }
  private async joinShared(path: string, item: SharedRead, signal?: AbortSignal): Promise<unknown> {
    item.users++;
    try {
      const scope = signal ? AbortSignal.any([signal, item.controller.signal]) : item.controller.signal;
      const value = await abortable(item.work, scope);
      scope.throwIfAborted();
      if (item.generation !== this.generation || this.superseded(item))
        throw new PreparedReadRevoked();
      return value;
    } finally {
      if (--item.users === 0 && !item.settled) {
        item.controller.abort();
        if (this.shared.get(path) === item) this.shared.delete(path);
        if (this.prepared.get(path) === item) this.prepared.delete(path);
      }
    }
  }

  private superseded(item: SharedRead): boolean {
    return item.preparationGeneration !== undefined && item.preparationGeneration !== this.preparationGeneration;
  }
}

export function abortable<T>(work: Promise<T>, signal: AbortSignal): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const cancel = () => reject(signal.reason ?? new DOMException('Aborted', 'AbortError'));
    signal.addEventListener('abort', cancel, { once: true });
    if (signal.aborted) cancel();
    work.then(resolve, reject).finally(() => signal.removeEventListener('abort', cancel));
  });
}
