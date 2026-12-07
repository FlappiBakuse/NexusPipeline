import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { createServer } from 'vite';
import { nextTick, shallowReactive } from 'vue';

const root = fileURLToPath(new URL('../', import.meta.url));
const vite = await createServer({ root, server: { middlewareMode: true, hmr: false }, appType: 'custom' });
after(() => vite.close());
const { debugState, isDebugVisible, profileChanged, waitForDebugRestart } = await vite.ssrLoadModule('/src/control/debug.ts');
const { debugPreviews, debugDiagnosticPreviews } = await vite.ssrLoadModule('/src/app/debug-preview.ts');
const { debugText } = await vite.ssrLoadModule('/src/app/debug-messages.ts');
const { locale } = await vite.ssrLoadModule('/src/app/locale.ts');
const { createDebugPerformance, createDebugSession } = await vite.ssrLoadModule('/src/app/debug-session.ts');
const { ControlFailure } = await vite.ssrLoadModule('/src/control/client.ts');
const { executionStep } = await vite.ssrLoadModule('/src/control/execution.ts');
const { interfaceSnapshot } = await vite.ssrLoadModule('/src/control/interface.ts');
const { selectedSettingsCategory, settingsCategoryOrder } = await vite.ssrLoadModule('/src/pages/settings-view.ts');

const backup = { createdAt: '2026-12-07T00:00:00Z', accountCount: 5, scriptCount: 7, bindingCount: 8, historyCount: 35 };
const real = { debugEnabled: true, activeProfile: 'off', historyScale: 600, seedMode: 'fixed', seed: 1800,
  hasRealBackup: false, backupSummary: null, runningSimulation: { enabled: false, scene: null, runId: null } };
const simulated = { ...real, activeProfile: 'light', hasRealBackup: true, backupSummary: backup,
  runningSimulation: { enabled: true, scene: 'retry', runId: 'sample-run' } };

test('a settings event revokes the open debug session and clears its local notices', async t => {
  Object.defineProperty(globalThis, 'document', { configurable: true, value: {
    visibilityState: 'visible', getElementsByTagName: () => [] } });
  t.after(() => { Reflect.deleteProperty(globalThis, 'document'); });
  let reads = 0, timer;
  const host = shallowReactive({ capabilities: { instanceId: 'host', capabilities: ['settings.read', 'settings.write'] },
    debug: simulated, eventStreamId: 'events', events: { settingsRevision: 1, executionRevision: 1 },
    page: 'settings', status: { instanceId: 'host', processId: 10 } });
  const client = { hasBearer: false, authoritySignal: new AbortController().signal,
    setRequestTimer(value) { timer = value; },
    async read(path, decode) {
      assert.equal(path, '/control/v1/debug/state');
      reads++;
      return decode({ debugEnabled: false });
    },
    async restartWith(path, body) {
      assert.equal(path, '/control/v1/debug/profile');
      assert.deepEqual(body.window, { visible: true, route: '/settings' });
      throw new ControlFailure(503, 'offline', undefined, undefined, true);
    } };
  const session = createDebugSession(client, host, async () => {});
  try {
    assert.deepEqual(session.enabled.value.backupSummary, backup);
    session.preview.toggle('restart', true);
    session.preview.showToast('warning');
    session.setPerformance(true);
    await session.restore();
    assert.ok(session.state.pending);
    assert.ok(session.state.feedback);
    assert.equal(typeof timer, 'function');
    host.events = { settingsRevision: 2, executionRevision: 1 };
    await nextTick();
    await nextTick();
    assert.equal(reads, 1);
    assert.equal(session.visible.value, false);
    assert.equal(session.enabled.value, null);
    assert.equal(session.warnings.value.restart, null);
    assert.deepEqual({ ...session.preview.state }, { configuration: false, recovery: false, restart: false, toast: null });
    assert.equal(session.performance.state.enabled, false);
    assert.equal(timer, undefined);
    assert.equal(session.state.pending, null);
    assert.equal(session.state.feedback, null);
  } finally {
    session.dispose();
  }
});

test('decodes the hidden state and all authorized debug fields', () => {
  assert.deepEqual(debugState({ debugEnabled: false }), { debugEnabled: false });
  assert.deepEqual(debugState(real), real);
  assert.deepEqual(debugState(simulated), simulated);
  assert.throws(() => debugState({ ...simulated, historyScale: 1000 }), TypeError);
  assert.throws(() => debugState({ ...simulated, backupSummary: { ...backup, accountCount: -1 } }), TypeError);
  assert.throws(() => debugState({ ...simulated, runningSimulation: { ...simulated.runningSimulation, scene: 'start' } }), TypeError);
});

test('gates the debug surfaces to enabled sessions on this machine', () => {
  assert.equal(isDebugVisible(false, null), false);
  assert.equal(isDebugVisible(false, debugState({ debugEnabled: false })), false);
  assert.equal(isDebugVisible(true, debugState(real)), false);
  assert.equal(isDebugVisible(false, debugState(real)), true);
});

test('only applicable profile parameters enable applying a draft', () => {
  assert.equal(profileChanged(real, { profile: 'off', historyScale: 2000, seedMode: 'random' }), false);
  assert.equal(profileChanged(simulated, { profile: 'light', historyScale: 2000, seedMode: 'fixed' }), false);
  assert.equal(profileChanged(simulated, { profile: 'light', historyScale: 600, seedMode: 'random' }), true);
  assert.equal(profileChanged(simulated, { profile: 'heavy', historyScale: 2000, seedMode: 'fixed' }), true);
  assert.equal(profileChanged({ ...simulated, activeProfile: 'heavy' }, { profile: 'heavy', historyScale: 2000, seedMode: 'fixed' }), true);
});

test('observes the original instance on a new process, then waits for its debug state', async () => {
  const attempts = [new Error('offline'), { instanceId: 'other', processId: 20 }, { instanceId: 'host', processId: 10 },
    { instanceId: 'host', processId: 20 }, { instanceId: 'host', processId: 20 }];
  let stateReads = 0;
  const client = { async read(path) {
    if (path.endsWith('/debug/state')) return ++stateReads === 1 ? debugState(real) : debugState(simulated);
    const next = attempts.shift();
    if (next instanceof Error) throw next;
    return next;
  } };
  const result = await waitForDebugRestart(client, { instanceId: 'host', processId: 10, profile: 'light' },
    new AbortController().signal, { interval: 0, timeout: 500 });
  assert.deepEqual(result, simulated);
  assert.equal(stateReads, 2);
  assert.equal(attempts.length, 0);
});

test('cold restart observation has a deadline and honors cancellation', async () => {
  const client = { async read() { return { instanceId: 'host', processId: 10 }; } };
  const expected = { instanceId: 'host', processId: 10, profile: 'off' };
  await assert.rejects(waitForDebugRestart(client, expected, new AbortController().signal, { interval: 1, timeout: 15 }),
    { message: 'debug_restart_unconfirmed' });
  await assert.rejects(waitForDebugRestart(client, expected, AbortSignal.abort(), { interval: 0, timeout: 100 }),
    { name: 'AbortError' });
});

test('real warnings take priority in each preview location and previews stay within authorization', () => {
  const flags = { configuration: true, recovery: true, restart: true };
  const storage = { mode: 'recovery', diagnostics: [{ fileName: 'service.json' }] };
  assert.deepEqual(debugPreviews(flags, true, storage, []), { configuration: 'real', recovery: 'real', restart: 'preview' });
  assert.deepEqual(debugPreviews(flags, true, undefined, ['webPort']), { configuration: 'preview', recovery: 'preview', restart: 'real' });
  assert.deepEqual(debugPreviews(flags, false, undefined, []), { configuration: null, recovery: null, restart: null });
});

test('diagnostics show only previews that are active and have no real counterpart', () => {
  const flags = { configuration: true, recovery: true, restart: true };
  const storage = Object.freeze({ mode: 'ready', diagnostics: Object.freeze([{ fileName: 'service.json' }]) });
  assert.deepEqual(debugDiagnosticPreviews(debugPreviews(flags, true, storage, [])), ['recovery']);
  assert.deepEqual(debugDiagnosticPreviews(debugPreviews(flags, true, undefined, [])), ['configuration', 'recovery']);
  assert.deepEqual(debugDiagnosticPreviews(debugPreviews(flags, false, storage, [])), []);
  assert.equal(storage.mode, 'ready');
  assert.equal(storage.diagnostics.length, 1);
});

test('the collapsed warning group has an expand label in both locales', () => {
  const original = locale.value;
  try {
    assert.equal(debugText('{count} 项异常提醒（点击展开）', { count: 2 }), '2 项异常提醒（点击展开）');
    locale.value = 'en-US';
    assert.equal(debugText('{count} 项异常提醒（点击展开）', { count: 2 }), 'Alerts (2, expand)');
  } finally { locale.value = original; }
});

test('the live execution decoder accepts running and pending simulation tasks', () => {
  for (const phase of ['running', 'pending']) {
    const result = executionStep({ stepId: 'step-2', scriptId: 'script-2', dependsOn: [], phase, logRoles: ['main'],
      tasks: [{ taskId: 'task-2', title: 'Example', isSelected: true, isEnabled: true, dependencies: [],
        state: phase, reasonCode: 'debug_simulation' }] });
    assert.equal(result.tasks[0].state, phase);
  }
});

test('performance collection measures only enabled work and discards late results on disable', async () => {
  let time = 0, clockReads = 0, domReads = 0;
  const meter = createDebugPerformance(() => { clockReads++; return time; }, () => ++domReads * 50);
  assert.equal(meter.begin('request'), undefined);
  meter.sampleDom();
  assert.equal(clockReads + domReads, 0);
  meter.setEnabled(true);
  meter.sampleDom();
  const request = meter.begin('request');
  time += 18;
  request();
  const lateRoute = meter.begin('route');
  assert.deepEqual({ ...meter.state }, { enabled: true, route: null, request: 18, nodes: 50 });
  meter.setEnabled(false);
  meter.setEnabled(true);
  lateRoute();
  assert.deepEqual({ ...meter.state }, { enabled: true, route: null, request: null, nodes: null });
  const route = meter.begin('route');
  time += 7;
  route();
  assert.equal(meter.state.route, 7);
});

test('debug is persisted as a settings category and only participates in ordering when visible', () => {
  const values = { theme: 'light', locale: 'zh-CN', dashboardCards: [], pinnedSettings: ['debug'], collapsedSettings: ['service'] };
  assert.deepEqual(interfaceSnapshot({ revision: 1, operationId: 'change', values }).values, values);
  assert.equal(selectedSettingsCategory(['service', 'debug', 'updates'], values), 'debug');
  assert.equal(settingsCategoryOrder('debug', ['service', 'debug', 'updates'], ['debug']), 1);
  assert.equal(settingsCategoryOrder('updates', ['service', 'debug', 'updates'], ['debug']), 4);
  assert.equal(selectedSettingsCategory(['service', 'updates'], values), 'updates');
  assert.equal(settingsCategoryOrder('updates', ['service', 'updates'], []), 3);
});
