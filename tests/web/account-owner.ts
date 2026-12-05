import assert from 'node:assert/strict';
import { createRenderer, defineComponent, h, nextTick, ref } from 'vue';
import { useAccountSummaries } from '../../apps/web/src/pages/account-summary';
import { fixture } from './automation-fixture';

export async function ownerCases(): Promise<string[]> {
  const previousDocument = Object.getOwnPropertyDescriptor(globalThis, 'document');
  const page = Object.assign(new EventTarget(), { visibilityState: 'visible' });
  Object.defineProperty(globalThis, 'document', { configurable: true, value: page });
  const previousSet = globalThis.setTimeout, previousClear = globalThis.clearTimeout, previousNow = Date.now;
  const start = Date.parse('2026-11-01T00:00:00Z');
  const timers = new Map<number, { callback: () => void; at: number }>(); let sequence = 0, now = start;
  globalThis.setTimeout = ((callback: () => void, delay: number) => {
    timers.set(++sequence, { callback, at: now + delay }); return sequence;
  }) as never;
  globalThis.clearTimeout = ((id: number) => { timers.delete(id); }) as never;
  Date.now = () => now;
  const renderer = createRenderer<any, any>({ patchProp() {}, insert(node, parent) { node.parent = parent; }, remove() {},
    createElement: () => ({}), createText: () => ({}), createComment: () => ({}), setText() {}, setElementText() {},
    parentNode: node => node.parent, nextSibling: () => null });
  const cases: string[] = [];
  async function settle() { await nextTick(); await Promise.resolve(); await Promise.resolve(); await nextTick(); }
  async function advance(ms: number) {
    now += ms;
    for (const [id, timer] of [...timers]) {
      if (timer.at > now) continue;
      timers.delete(id); timer.callback();
    }
    await settle();
  }
  try {
    for (const scenario of ['shared', 'due', 'initially-due', 'document-hidden', 'network', 'hidden', 'legacy-status',
      'automation.read', 'control.status.read', 'records.read', 'scheduling.read']) {
      const item = fixture(), visible = ref(true), users = Array.from({ length: scenario === 'shared' ? 100 : 1 }, () => crypto.randomUUID());
      item.store.state.automation!.bundle.users = users.map(id => ({ id, name: id, order: 0 })) as never;
      const capabilities = ['automation.read', 'control.status.read', 'records.read', 'scheduling.read']
        .filter(value => value !== scenario && !(scenario === 'legacy-status' && value === 'control.status.read'));
      if (scenario === 'legacy-status') capabilities.push('status.read');
      item.store.state.capabilities = { ...item.store.state.capabilities, capabilities } as never;
      let requests = 0, signal: AbortSignal | undefined, release: (() => void) | undefined, blocked = false;
      item.store.client.read = (async (_path: string, decode: (value: unknown) => unknown, cancellation: AbortSignal) => {
        requests++; signal = cancellation;
        if (blocked) await new Promise<void>(resolve => { release = resolve; });
        if (scenario === 'network') throw new Error('controlled_network_failure');
        return decode({ catalogRevision: item.store.state.automation!.catalogRevision, progressRevision: 1,
          observedAt: new Date(now).toISOString(), items: users.map(userId => ({ userId, summaryReason: 'latest',
            summaryTone: requests === 1 ? 'bad' : 'ok', runId: '20000000-0000-4000-8000-000000000001', activeCount: 1,
            nextRunAt: new Date(start + (scenario === 'shared' ? 60_000 : scenario === 'initially-due' ? 0 : 750)).toISOString(),
            queueId: item.queue.id })) });
      }) as never;
      let state: ReturnType<typeof useAccountSummaries>;
      const app = renderer.createApp(defineComponent({ setup() {
        state = useAccountSummaries(item.store, () => visible.value); return () => h('div');
      } }));
      try {
        app.mount({}); await settle();
        if (scenario.includes('.') || ['legacy-status', 'network', 'initially-due'].includes(scenario)) {
          assertInitialOutcome();
          cases.push('actual account owner request/clock/error/permission lifecycle: ' + scenario);
          continue;
        }

        function assertInitialOutcome() {
          if (scenario === 'network') {
            assert.equal(requests, 1); assert.match(state!.error, /controlled_network_failure/);
          } else if (scenario === 'initially-due') {
            assert.equal(requests, 2); assert.equal(timers.size, 0);
            assert.equal(state!.items.get(users[0]!)!.summaryTone, 'ok');
          } else {
            assert.equal(requests, 0); assert.equal(timers.size, 0); assert(state!.error);
          }
        }
        assert.equal(requests, 1); assert.equal(timers.size, 1); assert.equal(state!.items.size, users.length);
        if (scenario === 'shared') {
          assert.equal([...timers.values()][0]!.at, start + 10_000);
          await advance(10_000);
          assert.equal(requests, 1); assert.equal(state!.now, start + 10_000);
          assert.equal(timers.size, 1);
        }
        if (scenario === 'due') {
          assert.equal([...timers.values()][0]!.at, start + 750);
          await advance(749); assert.equal(requests, 1);
          await advance(1);
          assert.equal(requests, 2); assert.equal(state!.items.get(users[0]!)!.summaryTone, 'ok');
          await advance(1000); assert.equal(requests, 2); assert.equal(timers.size, 0);
        }
        if (scenario === 'document-hidden') {
          page.visibilityState = 'hidden'; page.dispatchEvent(new Event('visibilitychange'));
          assert.equal(timers.size, 0);
          await advance(800); assert.equal(requests, 1);
          page.visibilityState = 'visible'; page.dispatchEvent(new Event('visibilitychange'));
          await settle();
          assert.equal(requests, 2); assert.equal(timers.size, 0);
        }
        if (scenario === 'hidden') {
          blocked = true; item.store.state.automation = { ...item.store.state.automation!,
            catalogRevision: item.store.state.automation!.catalogRevision + 1 }; await settle();
          const previous = { ...state!.items.get(users[0]!)! };
          visible.value = false; await settle(); assert(signal!.aborted); assert.equal(timers.size, 0);
          release!(); await settle();
          assert.deepEqual(state!.items.get(users[0]!), previous);
        }
        cases.push('actual account owner request/clock/error/permission lifecycle: ' + scenario);
      } finally { app.unmount(); item.store.dispose(); assert.equal(timers.size, 0); now = start; page.visibilityState = 'visible'; }
    }
    return cases;
  } finally {
    globalThis.setTimeout = previousSet; globalThis.clearTimeout = previousClear; Date.now = previousNow;
    if (previousDocument) Object.defineProperty(globalThis, 'document', previousDocument); else Reflect.deleteProperty(globalThis, 'document');
  }
}
