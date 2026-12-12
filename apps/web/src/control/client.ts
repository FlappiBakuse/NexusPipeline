import { FrontendSession } from './frontend-session';
import { ControlReads, type EditorDirectory } from './control-reads';

export class ControlFailure extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
    readonly correlationId: string | undefined,
    readonly operationId: string | undefined,
    readonly uncertain: boolean,
    options?: ErrorOptions,
    readonly referencingScripts?: readonly { id: string; name: string }[],
    readonly totalCount?: number
  ) {
    super(code, options);
  }
}

export type Decoder<T> = (value: unknown) => T;
export const validControlBearer = (value: string): boolean => /^[A-Za-z0-9_-]{4,256}$/.test(value);

export class ControlClient {
  private readonly reads = new ControlReads((path, signal) => this.request(path, undefined, signal, undefined, undefined, false));
  clearPrepared(): void { this.reads.clear(); }
  invalidatePrepared(): void { this.reads.invalidatePrepared(); }
  invalidateSnapshotPreparations(): void { this.reads.invalidateSnapshotPreparations(); }
  invalidateDirectories(): void { this.reads.invalidateDirectories(); }
  readEditorDirectory<T>(name: EditorDirectory, scope: string, reusable: boolean, decode: Decoder<T>, signal: AbortSignal): Promise<T> {
    return this.reads.readDirectory(name, scope, reusable, decode, signal);
  }
  prepareRead<T = unknown>(path: string, signal: AbortSignal, decode?: Decoder<T>, directoryScope?: string): Promise<T> {
    return this.reads.prepare(path, signal, decode, directoryScope);
  }
  private token = '';
  private authority = new AbortController();
  private writes = 0;
  onWritesSettled?: () => void;
  private exitBlocked = false;
  private restarting = false;
  private credentialRejected?: () => void;
  private requestTimer?: () => (() => void) | undefined;
  private readonly frontendSession: FrontendSession;
  constructor(
    private readonly origin: string,
    private readonly send: typeof fetch
  ) {
    this.frontendSession = new FrontendSession(origin, send, () => this.headers(),
      typeof window === 'undefined' ? undefined : window.nexusDesktopChannel,
      response => this.failure(response, undefined, false, this.authoritySignal));
  }
  get pendingWrites(): number {
    return this.writes;
  }
  get authoritySignal(): AbortSignal { return this.authority.signal; }
  get hasBearer(): boolean { return this.token !== ''; }
  get isRemote(): boolean {
    const host = new URL(this.origin).hostname;
    return host !== 'localhost' && host !== '[::1]' && !/^127(?:\.\d+){3}$/.test(host);
  }
  setRequestTimer(timer?: () => (() => void) | undefined): void { this.requestTimer = timer; }
  resetFrontendSession(): void { this.frontendSession.reset(false); }
  onCredentialRejected(handler?: () => void): void { this.credentialRejected = handler; }
  setExitBlocked(value: boolean): void { this.exitBlocked = value; }
  private requireWrite(): void {
    if (this.exitBlocked) throw new ControlFailure(409, 'desktop_exit_in_progress', undefined, undefined, false);
    if (this.restarting) throw new ControlFailure(409, 'host_restart_unavailable', undefined, undefined, false);
  }
  authenticate(token: string): void {
    if (!validControlBearer(token)) throw new ControlFailure(400, 'control_token_shape_invalid', undefined, undefined, false);
    this.replaceCredential(token, true);
  }
  revokeCredential(): void { this.replaceCredential('', false); }
  private replaceCredential(token: string, retire: boolean): void {
    this.authority.abort();
    this.authority = new AbortController();
    this.clearPrepared();
    this.frontendSession.reset(retire && (!this.token || validControlBearer(this.token)));
    this.token = token;
  }
  headers(): Headers {
    const headers = new Headers({ Accept: 'application/json' });
    if (this.token) headers.set('Authorization', 'Bearer ' + this.token);
    return headers;
  }
  read<T>(path: string, decode: Decoder<T>, signal?: AbortSignal): Promise<T> {
    return this.reads.read(path, decode, signal);
  }
  async query<T>(path: string, body: unknown, decode: Decoder<T>, signal?: AbortSignal): Promise<T> {
    return decode(await this.request(path, body, signal, undefined, undefined, false));
  }
  async write<T>(path: string, body: unknown, decode: Decoder<T>, operationId?: string, signal?: AbortSignal, status?: number): Promise<T> {
    this.requireWrite();
    this.clearPrepared();
    this.writes++;
    try {
      const response = await this.request(path, body, signal, operationId, status, body !== undefined);
      try {
        return decode(response);
      } catch {
        throw new ControlFailure(200, 'control_response_invalid', undefined, operationId, true);
      }
    } finally {
      if (--this.writes === 0) this.onWritesSettled?.();
    }
  }
  // Local secret writes use a separate raw transport but must block maintenance exit while unsettled.
  async trackExternalWrite<T>(send: () => Promise<T>): Promise<T> {
    this.requireWrite();
    this.clearPrepared();
    this.writes++;
    try {
      return await send();
    } finally {
      if (--this.writes === 0) this.onWritesSettled?.();
    }
  }
  async restartHost<T>(operationId: string, decode: Decoder<T>, signal: AbortSignal,
    observe: (reply: T, authorization: string | null) => Promise<void>): Promise<void> {
    if (!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(operationId))
      throw new ControlFailure(409, 'host_restart_unavailable', undefined, undefined, false);
    await this.restartWith('/control/v1/maintenance/restart/' + operationId, null, decode, signal,
      reply => observe(reply, this.headers().get('Authorization')), operationId);
  }
  async checkRestart(target: { operationId: string; instanceId: string; processId: number; port: number }, signal: AbortSignal): Promise<void> {
    const url = new URL('/control/v1/maintenance/restart/' + target.operationId, this.origin);
    url.port = String(target.port);
    const response = await this.send(url, { headers: this.headers(), cache: 'no-store', credentials: 'omit', redirect: 'error',
      signal: AbortSignal.any([this.authoritySignal, signal, AbortSignal.timeout(5000)]) });
    if (!response.ok) throw await this.failure(response, undefined, false, this.authoritySignal);
    const reply = objectValue(await response.json());
    if (reply.state !== 'ready' || reply.operationId !== target.operationId || reply.instanceId !== target.instanceId ||
        reply.port !== target.port || reply.processId !== target.processId) throw new Error('host_restart_response_invalid');
  }
  async restartWith<T>(path: string, body: unknown, decode: Decoder<T>, signal: AbortSignal,
    observe: (reply: T) => Promise<void>, operationId?: string): Promise<void> {
    if (this.writes || this.restarting) throw new ControlFailure(409, 'host_restart_unavailable', undefined, undefined, false);
    const authority = AbortSignal.any([this.authoritySignal, signal]);
    authority.throwIfAborted();
    const submission = this.write(path, body, decode, operationId, authority, 202);
    this.restarting = true;
    try {
      const reply = await submission;
      authority.throwIfAborted();
      await observe(reply);
    } finally {
      this.restarting = false;
    }
  }
  async response(path: string, signal?: AbortSignal, knownDigest?: string): Promise<Response> {
    if (!path.startsWith('/control/v1/') || path.includes('..') || path.includes('\\'))
      throw new Error('control_path_invalid');
    const url = new URL(path, this.origin);
    const authority = this.authoritySignal;
    signal = signal ? AbortSignal.any([signal, authority]) : authority;
    const headers = this.headers();
    if (knownDigest !== undefined) {
      if (!/^[0-9a-f]{64}$/.test(knownDigest)) throw new TypeError('control_digest_invalid');
      headers.set('If-None-Match', '"' + knownDigest + '"');
    }
    const response = await readTransport(() => this.send(url, {
      headers,
      cache: 'no-store',
      ...(signal ? { signal } : {})
    }), signal);
    if (response.status === 304 && knownDigest && response.headers.get('ETag') === '"' + knownDigest + '"') return response;
    if (!response.ok) throw await this.failure(response, undefined, false, authority);
    return response;
  }
  async upload(path: string, file: File, operationId: string, signal: AbortSignal): Promise<unknown> {
    if (!path.startsWith('/control/v1/extensions/') || path.includes('..') || path.includes('\\') ||
        !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(operationId) ||
        file.size < 1 || file.size > 8388608 || !['image/png', 'image/jpeg', 'image/webp'].includes(file.type))
      throw new Error('control_upload_invalid');
    signal.throwIfAborted();
    const authority = this.authoritySignal;
    return this.trackExternalWrite(async () => {
      const headers = path.includes('/frontend/') ? await this.frontendSession.headers(path, signal) : this.headers();
      headers.set('Content-Type', file.type); headers.set('X-Nexus-Operation-Id', operationId);
      headers.set('X-Nexus-File-Name', encodeURIComponent(file.name));
      try {
        const response = await this.send(new URL(path, this.origin), { method: 'POST', headers, body: file,
          cache: 'no-store', signal: AbortSignal.any([signal, AbortSignal.timeout(30000)]) });
        if (!response.ok) throw await this.failure(response, operationId, true, authority);
        return JSON.parse(new TextDecoder().decode(await boundedBytes(response, 1048576)));
      } catch (error) {
        if (error instanceof ControlFailure && error.status !== 0) throw error;
        throw new ControlFailure(0, 'write_outcome_unknown', undefined, operationId, true, { cause: error });
      }
    });
  }
  private async request(
    path: string,
    body: unknown | undefined,
    signal: AbortSignal | undefined,
    operationId: string | undefined,
    status: number | undefined,
    isWrite: boolean | undefined
  ): Promise<unknown> {
    if (!path.startsWith('/control/v1/') || path.includes('..') || path.includes('\\'))
      throw new Error('control_path_invalid');
    if (isWrite === undefined) isWrite = body !== undefined;
    const authority = this.authoritySignal;
    if (!isWrite) signal = signal ? AbortSignal.any([signal, authority]) : authority;
    signal?.throwIfAborted();
    const headers = path.includes('/frontend/') ? await this.frontendSession.headers(path, signal) : this.headers();
    const deadline = AbortSignal.timeout(path.includes('/frontend/') && path.includes('/invoke/') ? 360000 : 30000);
    if (body !== undefined) headers.set('Content-Type', 'application/json');
    const stopTiming = this.requestTimer?.();
    try {
      const url = new URL(path, this.origin);
      const init: RequestInit = {
        method: body === undefined ? 'GET' : 'POST',
        headers,
        cache: 'no-store',
        ...(body === undefined || body === null ? {} : { body: JSON.stringify(body) }),
        signal: signal ? AbortSignal.any([signal, deadline]) : deadline
      };
      const response = await (isWrite ? this.send(url, init) : readTransport(() => this.send(url, init), signal));
      if (!response.ok) throw await this.failure(response, operationId, isWrite, authority);
      if (status !== undefined && response.status !== status)
        throw new ControlFailure(response.status, 'control_response_invalid', undefined, operationId, isWrite);
      if (response.status === 204) return null;
      const text = new TextDecoder().decode(await boundedBytes(response, 16 * 1024 * 1024, signal));
      try {
        return JSON.parse(text);
      } catch {
        throw new ControlFailure(
          response.status,
          'control_response_invalid',
          undefined,
          operationId,
          isWrite
        );
      }
    } catch (error) {
      if (!isWrite || error instanceof ControlFailure && error.status !== 0) throw error;
      throw new ControlFailure(0, 'write_outcome_unknown', undefined, operationId, true, { cause: error });
    } finally {
      stopTiming?.();
    }
  }
  private async failure(response: Response, operationId: string | undefined, isWrite: boolean,
    authority: AbortSignal): Promise<ControlFailure> {
    const uncertain = isWrite && response.status >= 500;
    try {
      const value = objectValue(JSON.parse(new TextDecoder().decode(await boundedBytes(response, 65536))));
      const code = stringValue(value.code);
      if (response.status === 401 && code === 'access_denied' && authority === this.authoritySignal)
        this.credentialRejected?.();
      const scripts = code === 'emulator_in_use' && Array.isArray(value.referencingScripts)
        ? value.referencingScripts.flatMap(item => item && typeof item.id === 'string' && typeof item.name === 'string'
          ? [{ id: item.id as string, name: item.name as string }] : [])
        : undefined;
      return new ControlFailure(
        response.status,
        code,
        optionalString(value.correlationId),
        operationId, uncertain, undefined, scripts,
        code === 'emulator_in_use' && typeof value.totalCount === 'number' && Number.isSafeInteger(value.totalCount)
          ? value.totalCount : undefined
      );
    } catch {
      return new ControlFailure(response.status, 'control_request_failed', undefined, operationId, uncertain);
    }
  }
}

export async function readTransport<T>(receive: () => Promise<T>, signal?: AbortSignal): Promise<T> {
  signal?.throwIfAborted();
  try { return await receive(); }
  catch (error) {
    signal?.throwIfAborted();
    if (error instanceof TypeError || error instanceof DOMException && ['NetworkError', 'TimeoutError'].includes(error.name))
      throw new ControlFailure(0, 'connection_lost', undefined, undefined, false, { cause: error });
    throw error;
  }
}

export async function boundedBytes(response: Response, maximum: number, signal?: AbortSignal): Promise<Uint8Array> {
  const reader = response.body?.getReader();
  if (!reader) return new Uint8Array();
  const chunks: Uint8Array[] = [];
  let size = 0;
  let failure: unknown;
  try {
    while (true) {
      const next = await readTransport(() => reader.read(), signal);
      if (next.done) break;
      size += next.value.byteLength;
      if (size > maximum) throw new Error('control_response_limit');
      chunks.push(next.value);
    }
  } catch (error) {
    failure = error;
    throw error;
  } finally { await closeResponseReader(reader, failure, signal); }
  const result = new Uint8Array(size);
  let offset = 0;
  for (const chunk of chunks) {
    result.set(chunk, offset);
    offset += chunk.length;
  }
  return result;
}

export async function closeResponseReader(reader: ReadableStreamDefaultReader<Uint8Array>, failure: unknown,
  signal?: AbortSignal): Promise<void> {
  try { await reader.cancel(); }
  catch (error) {
    const cancelled = signal?.aborted && error instanceof Error && error.name === 'AbortError';
    if (!cancelled && error !== failure && (!(failure instanceof ControlFailure) || error !== failure.cause))
      console.warn('control_response_cleanup_failed', error instanceof Error ? error.name : typeof error);
  } finally { reader.releaseLock(); }
}

export function objectValue(value: unknown): Record<string, unknown> {
  if (!value || typeof value !== 'object' || Array.isArray(value))
    throw new TypeError('control_object_invalid');
  return value as Record<string, unknown>;
}
export function stringValue(value: unknown): string {
  if (typeof value !== 'string') throw new TypeError('control_string_invalid');
  return value;
}
function optionalString(value: unknown): string | undefined {
  return value == null ? undefined : stringValue(value);
}
export function integerValue(value: unknown): number {
  if (!Number.isSafeInteger(value) || Number(value) < 0) throw new TypeError('control_integer_invalid');
  return Number(value);
}
export function arrayValue<T>(value: unknown, decode: Decoder<T>): T[] {
  if (!Array.isArray(value)) throw new TypeError('control_array_invalid');
  return value.map(decode);
}

export function booleanValue(value: unknown): boolean {
  if (typeof value !== 'boolean') throw new TypeError('control_boolean_invalid');
  return value;
}
export function enumValue<const T extends readonly string[]>(value: unknown, choices: T): T[number] {
  const text = stringValue(value);
  if (!choices.includes(text)) throw new TypeError('control_enum_invalid');
  return text;
}
export function boundedInteger(value: unknown, minimum: number, maximum: number): number {
  if (!Number.isSafeInteger(value) || Number(value) < minimum || Number(value) > maximum)
    throw new TypeError('control_integer_invalid');
  return Number(value);
}
export function transientReadFailure(error: unknown): boolean {
  return error instanceof ControlFailure && !error.uncertain &&
    (error.status === 0 && error.code === 'connection_lost' || [408, 429, 502, 503, 504].includes(error.status));
}

export async function retryRead<T>(read: () => Promise<T>, signal: AbortSignal): Promise<T> {
  const delays = [1000, 3000, 10000];
  for (let attempt = 0; ; attempt++) {
    signal.throwIfAborted();
    try {
      const result = await read();
      signal.throwIfAborted();
      return result;
    }
    catch (error) {
      signal.throwIfAborted();
      if (!transientReadFailure(error) || attempt >= delays.length) throw error;
      await new Promise<void>((resolve, reject) => {
        const cancel = () => { clearTimeout(timer); reject(signal.reason); };
        const timer = setTimeout(() => { signal.removeEventListener('abort', cancel); resolve(); }, delays[attempt]);
        signal.addEventListener('abort', cancel, { once: true });
      });
    }
  }
}
