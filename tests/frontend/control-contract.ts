import { ControlClient, ControlFailure, objectValue } from '../../apps/web/src/control/client.js';
import { EventFeed, type EventSnapshot } from '../../apps/web/src/control/event-feed.js';
import { executionCommandContract } from './execution-command-contract.js';
import { liveLogContract } from './live-log-contract.js';

function assert(condition: unknown, message: string, checks: string[]): asserts condition {
  if (!condition) throw new Error(message);
  checks.push(message);
}

async function waitFor(condition: () => boolean, message: string, timeoutMs = 6000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!condition()) {
    if (Date.now() >= deadline) throw new Error('Timed out waiting for ' + message);
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

function jsonResponse(value: unknown, status = 200): Response {
  return new Response(JSON.stringify(value), { status, headers: { 'Content-Type': 'application/json' } });
}

function eventFrame(value: unknown): string { return 'data: ' + JSON.stringify({ format:'nexus.event', version:1, kind:'state',
  topic:'host.state',subject:{type:'instance',id:'instance-a'}, ...objectValue(value) }) + '\n\n'; }

interface HeldResponse { path: string; resolve(response: Response): void }

async function maintenanceExitContract(checks: string[]): Promise<void> {
  const held: HeldResponse[] = [];
  const client = new ControlClient('http://control.test', async input => await new Promise<Response>(resolve => {
    held.push({ path: new URL(String(input)).pathname, resolve });
  }));
  const id = '70000000-0000-4000-8000-000000000001';
  const ordinary = client.write('/control/v1/automation/change', { operationId: 'ordinary' }, objectValue);
  const noObservation = async () => {};
  const signal = new AbortController().signal;
  const refused = await client.restartHost(id, objectValue, signal, noObservation).catch(error => error);
  assert(refused instanceof ControlFailure && held.length === 1,
    'a pending write blocks restart before any mutation is sent', checks);
  held[0]!.resolve(jsonResponse({ saved: true }));
  await ordinary;
  const accepted = Promise.withResolvers<void>();
  const readiness = Promise.withResolvers<void>();
  const restarting = client.restartHost(id, objectValue, signal, async () => {
    accepted.resolve();
    await readiness.promise;
  });
  assert(client.pendingWrites === 1, 'the restart RPC remains an ordinary pending write', checks);
  const duplicate = await client.restartHost(id, objectValue, signal, noObservation).catch(error => error);
  assert(duplicate instanceof ControlFailure && Number(held.length) === 2,
    'a second restart issues no duplicate request', checks);
  held[1]!.resolve(jsonResponse({ state: 'restarting' }, 202));
  await accepted.promise;
  const blocked = await client.trackExternalWrite(async () => {}).catch(error => error);
  assert(blocked instanceof ControlFailure && Number(client.pendingWrites) === 0,
    'other writes stay blocked while the accepted restart waits for readiness', checks);
  readiness.resolve();
  await restarting;
  await client.trackExternalWrite(async () => {});
  const offline = new ControlClient('http://control.test', async () => { throw new TypeError('offline'); });
  const unknown = await offline.restartHost(id, objectValue, signal, noObservation).catch(error => error);
  assert(unknown instanceof ControlFailure && unknown.uncertain && unknown.operationId === id && offline.pendingWrites === 0,
    'a lost restart response preserves its uncertain operation without replay or a stuck guard', checks);
  let rejectSecret!: (error: unknown) => void;
  const uncertainSecret = client.trackExternalWrite(() => new Promise<void>((_, reject) => { rejectSecret = reject; }));
  assert(Number(client.pendingWrites) === 1,
    'a held raw secret write blocks ordinary maintenance preparation', checks);
  rejectSecret(new ControlFailure(0, 'write_outcome_unknown', undefined, id, true));
  let secretOutcome: unknown;
  try { await uncertainSecret; } catch (error) { secretOutcome = error; }
  assert(secretOutcome instanceof ControlFailure && secretOutcome.uncertain && secretOutcome.operationId === id
    && Number(client.pendingWrites) === 0,
    'uncertain raw secret settlement preserves operation identity and releases its exit guard', checks);
}

export async function runControlContract(): Promise<string[]> {
  const checks: string[] = [];
  await maintenanceExitContract(checks);

  const browserClient = new ControlClient(location.origin, globalThis.fetch.bind(globalThis));
  const browserResponse = await browserClient.read('/control/v1/status', objectValue);
  assert(browserResponse.fixture === 'native-window-fetch',
    'the default ControlClient fetch works with the real browser window receiver', checks);

  if (document.hidden) throw new Error('Native control fixture document must be visible');
  const encoder = new TextEncoder();
  let snapshots = 0;
  let streams = 0;
  let retrySignal: AbortSignal | undefined;
  let retryController: ReadableStreamDefaultController<Uint8Array> | undefined;
  const firstEvent = eventFrame({ streamId: 'stream-a', instanceId: 'instance-a', sequence: 41, data: { marker: 'event' } });
  const missingEvent = eventFrame({ streamId: 'stream-a', instanceId: 'instance-a', sequence: 43, data: { marker: 'gap' } });
  const splitAt = firstEvent.indexOf('"sequence"') + 7;
  const firstChunks = [firstEvent.slice(0, splitAt), firstEvent.slice(splitAt) + missingEvent];
  const eventClient = new ControlClient('http://control.test', async (input, init) => {
    const url = new URL(String(input));
    if (url.pathname === '/control/v1/events/snapshot') {
      snapshots++;
      return jsonResponse({ instanceId:'instance-a', streamId: 'stream-a', sequence: snapshots === 1 ? 40 : 42,
        state: { instanceId: 'instance-a', marker: snapshots === 1 ? 'initial' : 'authoritative-after-gap' } });
    }
    if (url.pathname === '/control/v1/events') {
      streams++;
      if (streams === 1) {
        let index = 0;
        return new Response(new ReadableStream<Uint8Array>({
          pull(controller) {
            const chunk = firstChunks[index++];
            if (chunk === undefined) controller.close();
            else controller.enqueue(encoder.encode(chunk));
          },
        }), { headers: { 'Content-Type': 'text/event-stream' } });
      }
      retrySignal = init?.signal ?? undefined;
      return new Response(new ReadableStream<Uint8Array>({
        start(controller) { retryController = controller; },
      }), { headers: { 'Content-Type': 'text/event-stream' } });
    }
    throw new Error('Unexpected control request: ' + url.pathname);
  });
  const reported: unknown[] = [];
  let reportGap!: () => void;
  const gapReported = new Promise<void>(resolve => { reportGap = resolve; });
  const feed = new EventFeed(eventClient, error => {
    reported.push(error);
    if (error instanceof Error && error.message === 'event_gap') reportGap();
  });
  const observed: EventSnapshot[] = [];
  const unsubscribe = feed.subscribe(snapshot => observed.push(snapshot));
  await gapReported;
  await waitFor(() => observed.some(snapshot => snapshot.state.marker === 'authoritative-after-gap') && !!retrySignal, 'authoritative snapshot after an SSE gap');
  assert(observed.map(snapshot => snapshot.sequence).join(',') === '40,41,42'
    && observed[2]?.state.marker === 'authoritative-after-gap'
    && reported.some(error => error instanceof Error && error.message === 'event_gap'),
  'split SSE frames publish in order and a missing sequence replaces state from a fresh snapshot', checks);

  const received = observed.length, readSnapshots = snapshots;
  unsubscribe();
  assert(retrySignal?.aborted === true, 'unsubscribing the last owner aborts the active SSE request', checks);
  retryController?.close();
  await new Promise(resolve => setTimeout(resolve, 20));
  assert(observed.length === received && snapshots === readSnapshots,
    'an unloaded owner receives no late events and does not reconnect', checks);

  checks.push(...await executionCommandContract());
  checks.push(...await liveLogContract());

  return checks;
}
