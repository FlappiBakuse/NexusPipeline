import assert from 'node:assert/strict';
import { checkRunMonitor } from './run-monitor-layout.mjs';
import { checkCardStates, checkDashboard, dashboardBundle, dashboardToday, fixtureRecords, fixtureSummary, realActivityFixture } from './dashboard-layout-browser.mjs';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { mkdir, readFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const [dist, edge, playwright, output, activityRoot] = process.argv.slice(2);
assert([dist, edge, playwright, output].every(value => value && path.isAbsolute(value)),
  'Pass absolute Vite output, Edge executable, playwright-core entry, and screenshot directory paths');
await mkdir(output, { recursive: true });
const { chromium } = await import(pathToFileURL(playwright).href);
const activity = activityRoot ? await realActivityFixture(activityRoot) : undefined;

const instanceId = '49e0b5ce-c715-4c9e-b111-ce7f99b20526';
const genericRunId = '841de55f-0da9-4f0d-8dd6-e5291e34cabf';
const scriptRunId = '6d103438-a3b1-410c-b348-32bba15934b6';
const frameId = 'f61ace40-f0bc-4de9-9f31-f42669a0f9b3';
const framePng = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNQSjvzHwAEVgJUNpk8fQAAAABJRU5ErkJggg==', 'base64');
const createdAt = '2026-12-07T00:00:00Z';
const backupSummary = { createdAt, accountCount: 5, scriptCount: 7, bindingCount: 8, historyCount: 35 };
const values = { autoStart: false, desktop: { mode: 'browser', minimizeToTray: true, openOnStartup: false },
  service: { webPort: 0, allowRemoteAccess: false, mcpEnabled: false, mcpWriteEnabled: false, mcpPort: 18291 },
  historyRetentionDays: 30, logLevel: 'info', locale: 'zhCn', proxy: { mode: 'none', url: null, userName: '' },
  updates: { checkEnabled: false, autoApplyEnabled: false, pluginAutoUpdateEnabled: false, channel: 'stable', sourceUrl: null, pluginSource: 'stable' },
  extensions: [], automaticRetry: { enabled: false, backoffSeconds: 5 } };
const bundle = { format: 'nexus.automation.bundle', version: 1, bundleId: instanceId, createdAt, exportKind: 'definitions',
  roots: [], scripts: [], bindings: [], users: [], queues: [], schedules: [], attachments: [], emulatorGroups: [], emulatorInstances: [] };
const consoleErrors = [];
const screenshots = [];
let mock;

const sdkIdentity = await readFile(new URL('../../../sdk/frontend/src/sdk-identity.generated.ts', import.meta.url), 'utf8');
const identity = Object.fromEntries(Array.from(sdkIdentity.matchAll(/export const (\w+) = "([^"]+)"/g),
  ([, key, value]) => [key, value]));
const frontendId = 'restart-probe';
const frontendManifest = { format: 'nexus.extension.manifest', version: 1, kind: 'managed-code',
  extensionId: frontendId, ...identity, capabilities: ['ui.contribute'],
  frontend: { sdkVersion: identity.sdkVersion, styles: [] } };
const frontendAsset = Buffer.from(`
  export function createFrontend() {
    return {
      ...${JSON.stringify(identity)}, extensionId: '${frontendId}',
      activate() {
        document.body.dataset.restartProbe = 'active';
        return () => { delete document.body.dataset.restartProbe; };
      }
    };
  }
`).toString('base64');

function runningSimulation(enabled, scene) {
  return enabled ? { enabled, scene, runId: randomUUID() } : { enabled, scene: null, runId: null };
}

function scenario({ theme, enabled, profile = 'off', locale = 'zh-CN', remote = false, warnings = false, frontend = false, monitor = false, dashboard = false, empty = false }) {
  return { enabled, profile, historyScale: 600, seedMode: 'fixed', remote, warnings, processId: 1100,
    generation: randomUUID(), operationId: null, restartDelay: 250, frontend, monitor, dashboard, empty, frameReady: false,
    sequence: 1, executionRevision: 0, executionSpeed: 'fast', executionOutcome: 'seeded', invalidRunningReceipt: false,
    running: runningSimulation(profile === 'light' || profile === 'heavy', 'mid'), streams: new Set(),
    interface: { revision: 1, operationId: instanceId, values: { theme, locale, dashboardCards: ['status', 'running'],
      pinnedSettings: [], collapsedSettings: ['remote', 'proxy', 'updates', 'diagnostics', 'debug'] } },
    methods: [], profiles: [], runningWrites: [] };
}

function snapshot() {
  return { instanceId, streamId: mock.generation, sequence: mock.sequence,
    state: { catalogRevision: 1, settingsRevision: 1, interfaceRevision: mock.interface.revision, mutationSequence: mock.sequence,
      executionRevision: mock.executionRevision, extensionGeneration: 'extensions', initialExtensions: 'ready' } };
}

function publish() {
  mock.sequence++;
  const current = snapshot();
  const event = { format: 'nexus.event', version: 1, kind: 'state', instanceId, streamId: current.streamId,
    topic: 'host.state', subject: { type: 'instance', id: instanceId }, sequence: current.sequence, data: current.state };
  for (const stream of mock.streams) stream.write('data: ' + JSON.stringify(event) + '\n\n');
}

function active() {
  if (!mock.running.enabled) return { revision: mock.executionRevision, items: [] };
  const finishing = mock.running.scene === 'finish';
  const steps = Array.from({ length: 4 }, (_, index) => ({ stepId: 'step-' + (index + 1), scriptId: 'script-' + index,
    dependsOn: index ? ['step-' + index] : [], phase: index === 0 || finishing ? 'collected' : index === 1 ? 'running' : 'pending',
    tasks: [{ taskId: 'test', title: '示例任务', isSelected: true, isEnabled: true, dependencies: [],
      state: index === 0 || finishing ? 'succeeded' : index === 1 ? 'running' : 'pending' }], logRoles: ['main'] }));
  if (mock.trailingSkip) steps.forEach((step, index) => { step.phase = index === 3 ? 'skipped' : 'restored'; });
  if (mock.monitor) {
    const seed = steps[1];
    steps.splice(0, steps.length, ...Array.from({ length: 18 }, (_, index) => ({ ...seed, stepId: 'queue-step-' + (index + 1),
      scriptId: 'script-' + (index + 1), phase: index < 7 ? 'restored' : index === 7 ? 'running' : 'pending',
      tasks: Array.from({ length: 8 }, (_, task) => ({ ...seed.tasks[0], taskId: 'task-' + (task + 1),
        title: '任务 ' + (task + 1), state: task < 1 ? 'succeeded' : task === 1 ? 'running' : 'pending' })) })));
  }
  const items = [{ operationId: instanceId, runId: mock.running.runId, attemptId: instanceId,
    ordinal: mock.running.scene === 'retry' ? 2 : 1, phase: finishing ? 'collecting' : 'running', canCancel: false,
    cancellationRequested: false, steps, display: { targetKind: 'queue', targetId: 'demo', targetName: '前端验收模拟队列',
      mode: 'manual', maximumAttempts: 3 } }];
  if (mock.monitor) items.push({ ...items[0], runId: genericRunId,
    steps: [{ ...steps[7], stepId: 'generic-step', tasks: [], dependsOn: [] }],
    display: { ...items[0].display, targetKind: 'script', targetName: '通用脚本 · 本地备份' } });
  if (mock.monitor) items.push({ ...items[0], runId: scriptRunId, steps: [steps[7]],
    display: { ...items[0].display, targetKind: 'script', targetName: '专项脚本验收' } });
  return { revision: mock.executionRevision, items };
}

async function jsonBody(request) {
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  return JSON.parse(Buffer.concat(chunks).toString());
}

function liveLogs(response, route) {
  const [, runId, attemptId, stepId, role] = /^\/control\/v1\/execution\/runs\/([^/]+)\/attempts\/([^/]+)\/logs\/([^/]+)\/([^/]+)\/events$/.exec(route) ?? [];
  assert(runId === mock.running.runId || (mock.monitor && [genericRunId, scriptRunId].includes(runId)));
  assert.equal(attemptId, instanceId);
  const key = { runId, attemptId, stepId, role };
  const bytes = Buffer.from('[debug] ' + mock.running.scene + ': synthetic step update 1\n').toString('base64');
  const event = { kind: 'tail', key, data: { lastSequence: 1, isComplete: true, frames: [{ sequence: 1, bytes }] } };
  response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' });
  response.end('data: ' + JSON.stringify(event) + '\n\n');
}

async function mockControl(request, response, route) {
  const json = (value, status = 200) => {
    response.writeHead(status, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
    response.end(JSON.stringify(value));
  };
  mock.methods.push(request.method + ' ' + route);
  if (mock.remote && request.headers.authorization !== 'Bearer fixture-token') return json({ code: 'unauthorized' }, 401);
  if (route.startsWith('/control/v1/execution/runs/')) return liveLogs(response, route);
  const frontendBase = '/control/v1/extensions/' + frontendId + '/frontend/' + mock.generation;
  if (mock.dashboard && activity) {
    const base = '/control/v1/extensions/game-activities/frontend/' + mock.generation;
    if (route === base + '/assets') return json(activity.assets);
    if (route === base + '/identity') return json({ activationId: mock.generation });
    if (route === base + '/invoke/read-state') {
      const feeds = activity.feeds.slice(0, mock.density === 'empty' ? 0 : mock.density === 'single' ? 1 : undefined);
      return json({ ...activity.state, feeds, selectedFeedIds: feeds.map(feed => feed.id) });
    }
    if (route === base + '/invoke/read-feed') {
      const { input } = await jsonBody(request);
      return json({ revision: 1, feed: activity.feeds.find(feed => feed.id === input.feedId) });
    }
    const cover = route.startsWith(base + '/images/') && activity.image[route.split('/').at(-1)];
    if (cover) {
      response.writeHead(200, { 'Content-Type': 'image/png', 'Content-Length': cover.length });
      return response.end(cover);
    }
  }
  if (mock.frontend && route === frontendBase + '/assets') return json({ entry: frontendAsset, styles: [] });
  if (mock.frontend && route === frontendBase + '/identity') return json({ activationId: mock.generation });
  switch (route) {
    case '/control/v1/media/previews': {
      const identity = await jsonBody(request);
      return mock.frameReady && identity.runId !== genericRunId
        ? json({ previewId: frameId, runId: identity.runId, attemptId: identity.attemptId, source: 'pc_game' })
        : json({ code: 'media_waiting_for_game' }, 409);
    }
    case '/control/v1/media/previews/' + frameId + '/frame':
      response.writeHead(200, { 'Content-Type': 'image/png', 'Content-Length': framePng.length, 'X-Captured-At': createdAt });
      return response.end(framePng);
    case '/control/v1/media/previews/' + frameId + '/close': return json({});
    case '/control/v1/capabilities': return json({ instanceId, hostVersion: '0.18.0', capabilities: [
      'settings.read', 'settings.write', 'execution.read', 'automation.read', 'maintenance.restart', 'logs.read',
      ...(mock.empty ? ['records.read', 'extensions.read', 'automation.write'] : []),
      ...(mock.monitor ? ['media.preview.grant', 'execution.start', 'execution.preview'] : []), ...(mock.dashboard ? ['records.read'] : [])
    ] });
    case '/control/v1/events/snapshot': return json(snapshot());
    case '/control/v1/events': {
      const streams = mock.streams;
      response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' });
      response.write(': fixture ready\n\n');
      streams.add(response);
      response.on('close', () => streams.delete(response));
      return;
    }
    case '/control/v1/automation': return json({ catalogRevision: 1, bundle: mock.dashboard ? { ...bundle, ...dashboardBundle,
      schedules: dashboardBundle.schedules.slice(0, mock.density === 'empty' ? 0 : mock.density === 'single' ? 1 : undefined) } : bundle, roots: [], revisions: [] });
    case '/control/v1/records/summary/days': return json(mock.empty ? { ...fixtureSummary(request), days: [] } : fixtureSummary(request, mock.density));
    case '/control/v1/records/summary/users': return json({ users: [] });
    case '/control/v1/extensions/clients': return json({ clientId: instanceId,
      token: '4'.repeat(64), expiresAt: '2026-12-13T00:30:00Z' });
    case '/control/v1/extensions/clients/retire': return response.writeHead(204).end();
    case '/control/v1/records': return json({ items: fixtureRecords().items.slice(0,
      mock.empty || mock.density === 'empty' ? 0 : mock.density === 'single' ? 1 : undefined) });
    case '/control/v1/extensions/local': return json({ items: [], notice: null });
    case '/control/v1/extensions': return json({ items: [], hasReleaseTrust: false });
    case '/control/v1/settings': return json({ saved: { revision: 1, values }, effective: values,
      restartReasons: mock.warnings ? ['service.webPort'] : [] });
    case '/control/v1/settings/interface': return json(mock.interface);
    case '/control/v1/settings/interface/change': {
      const requestBody = await jsonBody(request);
      if (requestBody.values.theme !== mock.interface.values.theme) await new Promise(resolve => setTimeout(resolve, 250));
      mock.interface = { revision: requestBody.expectedRevision + 1, values: requestBody.values, operationId: requestBody.operationId };
      json(mock.interface);
      publish();
      return;
    }
    case '/control/v1/status': return json({ instanceId, processId: mock.processId, hostVersion: '0.18.0', admission: null,
      currentWebPort: server.address().port, pendingOperations: 0, execution: {}, scheduling: {},
      storage: mock.warnings ? { mode: 'recovery', localActions: false,
        diagnostics: [{ fileName: 'service.json', line: 4, code: 'fixture' }], database: {} } : undefined });
    case '/control/v1/extensions/frontend': return json({ connectionKind: mock.remote ? 'remote' : 'local',
      extensions: mock.frontend ? [{ activationId: mock.generation, manifest: frontendManifest }] :
        mock.dashboard && activity ? [{ activationId: mock.generation, manifest: activity.manifest }] : [] });
    case '/control/v1/execution/active': return json(active());
    case '/control/v1/debug/state': return json(mock.enabled ? { debugEnabled: true, activeProfile: mock.profile,
      instanceId, generation: mock.generation, operationId: mock.operationId,
      historyScale: mock.historyScale, seedMode: mock.seedMode, seed: 1800, hasRealBackup: mock.profile !== 'off',
      backupSummary: mock.profile === 'off' ? null : backupSummary, runningSimulation: mock.running,
      executionSpeed: mock.profile === 'off' ? null : mock.executionSpeed,
      executionOutcome: mock.profile === 'off' ? null : mock.executionOutcome } : { debugEnabled: false });
    case '/control/v1/debug/profile': {
      const change = await jsonBody(request);
      const operationId = randomUUID();
      mock.profiles.push(change);
      const current = mock;
      setTimeout(() => {
        current.generation = randomUUID();
        current.operationId = operationId;
        current.profile = change.profile;
        current.historyScale = change.historyScale;
        current.seedMode = change.seedMode;
        current.executionSpeed = 'fast';
        current.executionOutcome = 'seeded';
        current.running = runningSimulation(false, null);
        current.sequence = 1;
      }, current.restartDelay);
      return json({ operationId, instanceId, targetProfile: current.invalidProfileReceipt ? null : change.profile }, 202);
    }
    case '/control/v1/debug/running': {
      const change = await jsonBody(request);
      mock.runningWrites.push(change);
      if (mock.invalidRunningReceipt) return json({ runningSimulation: mock.running, executionRevision: -1 });
      mock.executionSpeed = change.executionSpeed ?? mock.executionSpeed;
      mock.executionOutcome = change.executionOutcome ?? mock.executionOutcome;
      if (change.enabled !== undefined) {
        mock.running = runningSimulation(change.enabled, change.scene);
        mock.executionRevision++;
      }
      json({ runningSimulation: mock.running, executionRevision: mock.executionRevision,
        executionSpeed: mock.executionSpeed, executionOutcome: mock.executionOutcome });
      if (change.enabled !== undefined) publish();
      return;
    }
    default: throw new Error('Unexpected control request: ' + request.method + ' ' + route);
  }
}

const assetMime = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' };
const server = createServer((request, response) => {
  const route = new URL(request.url, 'http://127.0.0.1').pathname;
  const serve = async () => {
    if (route.startsWith('/control/v1/')) return await mockControl(request, response, route);
    if (route === '/favicon.ico') return response.writeHead(204).end();
    const asset = path.resolve(dist, route === '/' ? 'index.html' : '.' + route);
    assert(asset.startsWith(path.resolve(dist) + path.sep));
    response.setHeader('Content-Type', assetMime[path.extname(asset)] ?? 'application/octet-stream');
    response.end(await readFile(asset));
  };
  void serve().catch(error => { consoleErrors.push(error.message); response.writeHead(404).end(); });
});
server.listen(0, '127.0.0.1');
await once(server, 'listening');

async function open(browser, input, check) {
  mock = scenario(input);
  const context = await browser.newContext({ viewport: input.viewport ?? { width: 1280, height: 820 }, deviceScaleFactor: 1,
    reducedMotion: input.reducedMotion ?? 'reduce', colorScheme: input.theme, timezoneId: 'Asia/Tokyo' });
  context.setDefaultTimeout(10000);
  const page = await context.newPage();
  try {
    page.on('pageerror', error => consoleErrors.push(error.message));
    if (mock.dashboard) await page.clock.setFixedTime(dashboardToday);
    await page.goto('http://127.0.0.1:' + server.address().port + '/#/settings');
    if (mock.remote) {
      await page.getByLabel('远程访问令牌').fill('fixture-token');
      await page.getByRole('button', { name: '连接', exact: true }).click();
    }
    await page.locator('.settings-page .categories').waitFor();
    await page.locator('body[data-theme=' + input.theme + ']').waitFor();
    await check(page);
    assert.equal(await page.locator('select').count(), 0);
  } catch (error) {
    await page.screenshot({ path: path.join(output, 'failure.png'), animations: 'disabled' });
    const notices = await page.locator('.debug-reconnecting, nexus-toast').allTextContents();
    console.error({ input, notices, profile: mock.profile, processId: mock.processId, calls: mock.methods.slice(-20), consoleErrors });
    throw error;
  } finally { await context.close(); }
}

async function openDebug(page, label = '调试模式') {
  const button = page.locator('.categories').getByRole('button', { name: label, exact: true });
  await button.click();
  await page.locator('#settings-debug .disclosure-reveal[data-expanded=true]').waitFor();
  assert.equal(await page.locator('#settings-debug .panel-heading nexus-badge, .categories .debug-category-dot').count(), 0);
  const debug = await page.locator('#settings-debug').boundingBox();
  const service = await page.locator('#settings-service').boundingBox();
  assert(debug.y < service.y, 'The selected category is pinned above service settings');
}

function contentTop(page) {
  return page.locator('.settings-page .categories').evaluate(element =>
    element.getBoundingClientRect().top + element.closest('nexus-scroll-area').scrollTop);
}

async function themeControl(page, selector) {
  const button = page.locator(selector);
  const chrome = button.locator('..');
  const before = { button: await button.boundingBox(), chrome: await chrome.boundingBox() };
  await button.click();
  await button.locator('xpath=self::*[@aria-busy="true"]').waitFor();
  assert.equal(await button.isDisabled(), true);
  assert.deepEqual(await button.boundingBox(), before.button);
  assert.deepEqual(await chrome.boundingBox(), before.chrome);
  await page.locator('body[data-theme=dark]').waitFor();
  assert.equal(mock.methods.filter(method => method.endsWith('/settings/interface/change') && method.startsWith('POST')).length, 1);
}

async function capture(page, name, top = 0) {
  await page.locator('.workspace-scroll').evaluate((element, scrollTop) => { element.scrollTop = scrollTop; }, top);
  await page.screenshot({ path: path.join(output, name), animations: 'disabled' });
  screenshots.push(name);
  console.log('Captured ' + name);
}

async function debugTab(page, id) {
  const tab = page.locator('#debug-tab-' + id);
  await tab.click();
  const panel = page.locator('#debug-panel-' + id);
  await panel.waitFor();
  assert.equal(await tab.getAttribute('aria-selected'), 'true');
  return panel;
}

async function checkCoverage(page, tone, label) {
  const panel = await debugTab(page, 'coverage');
  const badges = await panel.locator('.debug-coverage nexus-badge')
    .evaluateAll(elements => elements.map(element => ({ tone: element.tone, label: element.label })));
  assert.equal(badges.length, 10);
  for (const badge of badges) {
    assert.equal(badge.tone, tone);
    if (label) assert.equal(badge.label, label);
  }
}

async function checkHeavyDebug(page, theme) {
  await openDebug(page);
  const engine = await debugTab(page, 'engine');
  const speeds = engine.getByRole('group', { name: '步骤推进速率' });
  const outcome = engine.getByRole('combobox', { name: '模拟运行结果策略' });
  assert.equal(await speeds.getByRole('radio').count(), 3);
  assert(await speeds.getByRole('radio', { name: '快速 (3s / 步 · 默认)' }).isChecked());
  assert.match(await outcome.inputValue(), /固定种子确定性样本/);
  await checkCoverage(page, 'success');
  const grid = page.locator('.debug-coverage');
  assert.equal(await grid.evaluate(element => getComputedStyle(element).gridTemplateColumns.split(' ').length), 2);
  await debugTab(page, 'engine');
  const panel = page.locator('#settings-debug');
  await panel.evaluate(element => Promise.allSettled(element.getAnimations({ subtree: true }).map(animation => animation.finished)));
  const bounds = await panel.boundingBox();
  await page.setViewportSize({ width: 1280, height: Math.max(1120, Math.ceil(bounds.y + bounds.height + 24)) });
  await capture(page, `settings-debug-${theme}.png`);
  if (theme === 'dark') return;

  const fast = speeds.getByRole('radio', { name: /快速/ });
  const instant = speeds.getByRole('radio', { name: /极速/ });
  await fast.press('ArrowLeft');
  await page.waitForFunction(() => document.querySelector('#debug-speed-instant').checked &&
    !document.querySelector('#debug-speed-instant').matches(':disabled'));
  assert.deepEqual(mock.runningWrites, [{ executionSpeed: 'instant' }]);
  await selectOption(page, '模拟运行结果策略', '强制触发一次超时重试后恢复成功');
  await page.waitForFunction(() => document.querySelector('#debug-execution-outcome').value === 'retry' &&
    !document.querySelector('#debug-execution-outcome').inert);
  assert.deepEqual(mock.runningWrites.at(-1), { executionOutcome: 'retry' });
  assert(await instant.isChecked());
  await toggle(page, '启用模拟运行中状态');
  const retry = engine.getByRole('button', { name: '快捷启动：重试恢复场景' });
  await retry.click();
  await engine.getByRole('progressbar', { name: '模拟运行进度' }).waitFor();
  assert.deepEqual(mock.runningWrites.slice(-2), [{ enabled: false, scene: 'mid' }, { enabled: true, scene: 'retry' }]);

  mock.invalidRunningReceipt = true;
  await speeds.getByRole('radio', { name: /拟真/ }).press('Space');
  await page.locator('nexus-toast').getByText('宿主返回的模拟执行设置回执无效，请检查当前设置后重试。').waitFor();
  await page.waitForFunction(() => document.querySelector('#debug-speed-instant').checked);
  assert(await instant.isChecked());
  await page.setViewportSize({ width: 390, height: 820 });
  await debugTab(page, 'coverage');
  assert.equal(await grid.evaluate(element => getComputedStyle(element).gridTemplateColumns.split(' ').length), 1);
  const card = page.locator('.debug-settings');
  assert(await card.evaluate(element => element.scrollWidth <= element.clientWidth));
}

async function dockGeometry(page, collapsed) {
  const settled = await page.waitForFunction(isCollapsed => {
    const hud = document.querySelector('.debug-perf').getBoundingClientRect();
    const dock = document.querySelector('.app-debug-notices');
    const bounds = dock.getBoundingClientRect();
    const pill = dock.querySelector('.debug-warning-pill')?.getBoundingClientRect();
    const style = getComputedStyle(dock);
    const reservation = style.getPropertyValue('--nx-toast-reserved-block');
    if (!reservation) return false;
    const gap = parseFloat(style.getPropertyValue('--nx-dock-gap'));
    const reserved = CSSNumericValue.parse(reservation).to('px').value;
    if (Math.abs(reserved - bounds.height - gap - (innerHeight - bounds.bottom - 16)) > 1) return false;
    return {
      width: innerWidth, hudBottom: innerHeight - hud.bottom, dockBottom: innerHeight - bounds.bottom,
      bottomDelta: Math.abs(hud.bottom - bounds.bottom), hudHeight: hud.height, pillHeight: pill?.height,
      horizontalGap: bounds.left - hud.right,
      overflow: style.overflow,
      scrollableHeight: dock.scrollHeight - dock.clientHeight,
      cards: dock.querySelectorAll('.debug-warning').length,
      reserved,
      height: bounds.height, collapsed: isCollapsed
    };
  }, collapsed);
  const geometry = await settled.jsonValue();
  await settled.dispose();
  console.log('Dock geometry ' + JSON.stringify(geometry));
  if (geometry.width <= 820) {
    assert.ok(geometry.dockBottom >= 44);
    assert.ok(geometry.pillHeight >= 44);
    assert.equal(geometry.cards, 0);
    assert.equal(geometry.scrollableHeight, 0);
    return;
  }
  assert.equal(geometry.hudBottom, 16);
  assert.equal(geometry.dockBottom, 16);
  assert.ok(geometry.bottomDelta <= 1 && geometry.horizontalGap >= 0);
  assert.equal(geometry.overflow, 'auto');
  assert.equal(geometry.scrollableHeight, 0);
  assert.equal(geometry.cards, collapsed ? 0 : 1);
  assert.equal(await page.locator('.restart-notice .diagnostic').count(), collapsed ? 0 : 2);
  assert.ok(geometry.reserved > geometry.height);
  if (collapsed) assert.equal(geometry.hudHeight, geometry.pillHeight);
}

function selectOption(page, field, value) {
  const select = page.locator('.debug-field').filter({ hasText: field }).locator('nexus-select');
  return select.getByRole('combobox').click().then(() => page.getByRole('option', { name: value }).click());
}

function toggle(page, title) {
  return page.getByRole('switch', { name: title, exact: true }).click();
}

async function apply(page, profile, duringRestart) {
  await page.locator('label[for=debug-profile-' + profile + ']').click();
  await page.getByRole('button', { name: '应用所选档位' }).click();
  await page.locator('.debug-reconnecting').waitFor();
  await duringRestart?.();
  await page.locator('.debug-reconnecting').waitFor({ state: 'detached' });
  assert.equal(mock.profile, profile);
}

async function toastMotion(page) {
  await openDebug(page);
  await debugTab(page, 'preview');
  await toggle(page, '预览「配置诊断异常」提醒');
  await page.getByRole('button', { name: '触发信息 Toast' }).click();
  const toast = page.locator('.debug-preview-toast');
  const measure = (element, progress) => {
    const [animation] = element.getAnimations();
    const duration = Number(animation.effect.getTiming().duration);
    animation.pause();
    animation.currentTime = duration * progress;
    const gap = document.querySelector('.app-debug-notices').getBoundingClientRect().top - element.getBoundingClientRect().bottom;
    animation.finish();
    return gap;
  };
  assert(await toast.evaluate(measure, 0) >= 0, 'Toast entry covers the warning dock');
  await page.waitForFunction(() => document.querySelector('.debug-preview-toast')?.getAnimations()
    .some(animation => animation.effect.getKeyframes()[0].opacity === '1'));
  assert(await toast.evaluate(measure, .99) >= 0, 'Toast exit covers the warning dock');
}

async function warningGaps(page) {
  await page.waitForFunction(() => {
    const dock = document.querySelector('.app-debug-notices').getBoundingClientRect();
    const cards = [...document.querySelectorAll('.debug-warning')].map(card => card.getBoundingClientRect());
    const toasts = [...document.querySelectorAll('nexus-toast:popover-open')]
      .map(toast => toast.getBoundingClientRect()).sort((a, b) => b.bottom - a.bottom);
    return toasts.length === 2 && dock.top - toasts[0].bottom === 10 && toasts[0].top - toasts[1].bottom === 10
      && (cards.length < 2 || cards[1].top - cards[0].bottom === 10);
  });
}

async function checkWarningPill(pill, colorProperty, label) {
  assert.equal(await pill.textContent().then(text => text.trim()), label);
  assert.equal(await pill.getAttribute('aria-expanded'), 'false');
  assert(await pill.evaluate((element, property) => {
    const style = getComputedStyle(element);
    const probe = document.createElement('span');
    probe.style.color = `var(${property})`;
    element.append(probe);
    const color = getComputedStyle(probe).color;
    probe.remove();
    return style.borderRadius === '999px' && ['Top', 'Right', 'Bottom', 'Left'].every(side =>
      style[`border${side}Width`] === '1px' && style[`border${side}Style`] === 'solid'
      && style[`border${side}Color`] === color);
  }, colorProperty));
}

let browser;
try {
  browser = await chromium.launch({ executablePath: edge, chromiumSandbox: false, downloadsPath: output });
  await open(browser, { theme: 'dark', enabled: false, dashboard: true, viewport: { width: 1280, height: 1040 } },
    async page => {
      await checkDashboard(page, capture, Boolean(activity));
      await page.setViewportSize({ width: 1280, height: 720 });
      await page.locator('a[href="#/history"]').click();
      const hint = page.locator('.history-prompt nexus-empty-state');
      await hint.waitFor();
      assert(await hint.evaluate(el => {
        const box = el.getBoundingClientRect(), panel = el.parentElement.getBoundingClientRect();
        return Math.abs(box.top + box.bottom - panel.top - panel.bottom) <= 2;
      }));
      await capture(page, 'history-prompt.png');
    });
  await open(browser, { theme: 'dark', enabled: false, dashboard: true, viewport: { width: 1280, height: 1024 } },
    page => checkCardStates(page, output, mock, instanceId, Boolean(activity)));
  await open(browser, { theme: 'dark', enabled: true, profile: 'light', monitor: true, viewport: { width: 1280, height: 681 } }, async page => {
    await checkRunMonitor(page, capture, () => { mock.frameReady = true; });
  });
  await open(browser, { theme: 'dark', enabled: false, empty: true, viewport: { width: 1280, height: 720 } }, async page => {
    for (const [route, selector] of [['history', '.history-filters'], ['plugins', '.plugin-search'],
      ['scripts', '.entity-card'], ['dispatch', '.running-item']]) {
      await page.locator('#main-navigation a[href="#/' + route + '"]').click();
      const workspace = page.locator('.workspace-scroll[data-page=' + route + ']');
      const blank = workspace.locator('.app-page:visible .page-empty, .app-page:visible .running-empty');
      await blank.waitFor();
      const icon = blank.locator('nexus-icon[slot=icon]');
      await icon.locator('svg').waitFor();
      assert.deepEqual(await icon.evaluate(el => {
        const style = getComputedStyle(el);
        return [style.borderTopWidth, style.backgroundImage, style.backgroundColor];
      }), ['0px', 'none', 'rgba(0, 0, 0, 0)']);
      assert.equal(await workspace.locator(selector + ':visible').count(), 0);
      const header = await workspace.locator('.workspace-header').boundingBox();
      assert.equal(header.height, 56);
      assert.equal(Math.round((await blank.boundingBox()).y - header.y - header.height), 16);
      await capture(page, 'empty-' + route + '.png');
    }
    await page.setViewportSize({ width: 390, height: 820 });
    await page.locator('.mobile-topbar .menu-toggle').waitFor();
    await capture(page, 'empty-mobile.png');
  });
  await open(browser, { theme: 'light', enabled: true, frontend: true }, async page => {
    await page.locator('body[data-restart-probe=active]').waitFor();
    await openDebug(page);
    mock.restartDelay = 1000;
    await apply(page, 'light', async () => {
      assert.equal(mock.profile, 'off');
      assert.equal(await page.locator('body[data-restart-probe]').count(), 0);
    });
    await page.locator('body[data-restart-probe=active]').waitFor();
  });
  await open(browser, { theme: 'light', enabled: true, reducedMotion: 'no-preference' }, toastMotion);
  await open(browser, { theme: 'light', enabled: true }, async page => {
    await openDebug(page);
    mock.invalidProfileReceipt = true;
    await page.locator('label[for=debug-profile-light]').click();
    const apply = page.getByRole('button', { name: '应用所选档位' });
    await apply.click();
    const retry = page.locator('#settings-debug').getByRole('button', { name: '重新检查连接' });
    await retry.waitFor();
    assert(await apply.isDisabled());
    await retry.click();
    await page.locator('.debug-reconnecting').waitFor({ state: 'detached' });
    await page.locator('.sidebar-simulation').getByText('模拟少量数据').waitFor();
    assert.equal(mock.profiles.length, 1);
  });
  await open(browser, { theme: 'light', enabled: false }, async page => {
    assert.equal(await page.locator('#settings-debug, .debug-simulation, .debug-perf').count(), 0);
    assert.equal(await page.getByText('调试模式', { exact: true }).count(), 0);
    await capture(page, '01-settings-hidden-light.png');
  });
  await open(browser, { theme: 'light', enabled: true, viewport: { width: 1280, height: 800 } }, async page => {
    await openDebug(page);
    const dataTab = page.getByRole('tab', { name: '数据档位' });
    await dataTab.press('ArrowRight');
    assert.equal(await page.getByRole('tab', { name: '执行模拟' }).evaluate(element => element === document.activeElement), true);
    assert.equal(await page.getByRole('tabpanel').count(), 1);
    const radios = await page.getByRole('group', { name: '步骤推进速率' }).getByRole('radio').all();
    assert.equal(radios.length, 3);
    for (const radio of radios) assert(await radio.isDisabled());
    assert.equal(await page.locator('#debug-execution-outcome').getAttribute('aria-disabled'), 'true');
    await checkCoverage(page, 'neutral', '切换模拟档位后生效');
    await debugTab(page, 'data');
    assert(await page.getByRole('button', { name: '应用所选档位' }).isDisabled());
    await capture(page, '02-settings-debug-real-light.png');
    const before = await contentTop(page);
    const documentStarted = await page.evaluate(() => performance.timeOrigin);
    const errors = [];
    page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
    mock.restartDelay = 2200;
    await apply(page, 'light', async () => {
      const splash = page.locator('.startup-preparation');
      await splash.getByText('等待宿主服务就绪').waitFor();
      await splash.getByText('已用时 1 秒').waitFor();
      assert(await splash.getByRole('progressbar').isVisible());
      assert.deepEqual(await splash.boundingBox(), { x: 0, y: 0, width: 1280, height: 800 });
      assert(await splash.evaluate(element => element.scrollWidth === element.clientWidth && element.scrollHeight === element.clientHeight));
      await page.screenshot({ path: path.join(output, '01-inplace-restart-splash.png') });
      screenshots.push('01-inplace-restart-splash.png');
    });
    await page.locator('.startup-preparation').waitFor({ state: 'detached' });
    await page.locator('.sidebar-simulation').waitFor();
    assert.equal(await contentTop(page), before);
    assert.deepEqual(mock.profiles, [{ profile: 'light', historyScale: 600, seedMode: 'fixed', regenerate: false }]);
    mock.restartDelay = 250;
    await page.locator('label[for=debug-profile-off]').click();
    await page.getByRole('button', { name: '应用所选档位' }).click();
    const confirmation = page.getByRole('dialog', { name: '关闭模拟并复原真实数据？' });
    const cancel = confirmation.getByRole('button', { name: '取消' });
    await cancel.waitFor();
    assert(await cancel.evaluate(element => element.getRootNode().activeElement === element));
    await cancel.click();
    await confirmation.waitFor({ state: 'hidden' });
    assert.equal(mock.profiles.length, 1);
    await page.getByRole('button', { name: '复原真实数据', exact: true }).click();
    await confirmation.getByRole('button', { name: '复原并安全重启' }).click();
    await page.locator('.debug-reconnecting').waitFor();
    await page.locator('.sidebar-simulation').waitFor({ state: 'detached' });
    assert.equal(mock.profiles.at(-1).profile, 'off');
    assert.equal(mock.processId, 1100);
    assert.equal(await page.evaluate(() => performance.timeOrigin), documentStarted);
    assert.deepEqual(errors, []);
  });
  await open(browser, { theme: 'light', enabled: true }, async page => {
    await themeControl(page, '.sidebar-footer .theme-toggle');
  });
  await open(browser, { theme: 'light', enabled: true, profile: 'light', viewport: { width: 390, height: 820 } }, async page => {
    await themeControl(page, '.mobile-topbar .theme-toggle');
    await page.locator('.mobile-topbar').getByText('模拟少量数据').waitFor();
    const before = await contentTop(page);
    await page.locator('.mobile-topbar').getByRole('button', { name: '复原', exact: true }).click();
    await page.locator('.mobile-topbar .debug-simulation').waitFor({ state: 'detached' });
    assert.equal(await contentTop(page), before);
  });
  for (const [theme, number] of [['light', '03'], ['dark', '04']]) {
    await open(browser, { theme, enabled: true, profile: 'light' }, async page => {
      await openDebug(page);
      const before = await contentTop(page);
      await debugTab(page, 'preview');
      await toggle(page, '预览「数据库恢复受限」提醒');
      const dock = page.locator('.app-debug-notices');
      const warnings = dock.locator('.debug-warning');
      const pill = dock.getByRole('button', { name: /项异常提醒/ });
      const collapse = dock.getByRole('button', { name: '收起', exact: true });
      await collapse.click();
      await checkWarningPill(pill, '--warning', '1 项异常提醒（点击展开）');
      await toggle(page, '预览「配置诊断异常」提醒');
      await warnings.nth(1).waitFor();
      assert.equal(await pill.count(), 0);
      assert.equal(await contentTop(page), before);
      assert.equal(await page.locator('.workspace .app-debug-notices').count(), 0);
      assert.equal(await page.locator('.settings-status-dot').count(), 2);
      const configuration = dock.locator('[data-warning=configuration]');
      await page.getByRole('button', { name: '触发警告 Toast' }).click();
      await page.evaluate(() => {
        const toast = document.createElement('nexus-toast');
        toast.className = 'fixture-stack-toast';
        toast.message = 'Stack spacing fixture';
        document.body.append(toast);
      });
      await warningGaps(page);
      await collapse.last().press('Enter');
      assert.equal(await warnings.count(), 0);
      await checkWarningPill(pill, '--nx-color-danger', '2 项异常提醒（点击展开）');
      assert.equal(await pill.evaluate(element => element === document.activeElement), true);
      await warningGaps(page);
      assert.equal(await contentTop(page), before);
      await pill.press('Enter');
      await warnings.nth(1).waitFor();
      assert.equal(await collapse.first().evaluate(element => element === document.activeElement), true);
      await warningGaps(page);
      await page.locator('.fixture-stack-toast').evaluate(element => element.remove());
      await collapse.first().click();
      await toggle(page, '预览「配置诊断异常」提醒');
      await checkWarningPill(pill, '--warning', '1 项异常提醒（点击展开）');
      await toggle(page, '预览「数据库恢复受限」提醒');
      await dock.waitFor({ state: 'detached' });
      await toggle(page, '预览「配置诊断异常」提醒');
      await toggle(page, '预览「数据库恢复受限」提醒');
      await warnings.nth(1).waitFor();
      await toggle(page, '预览「服务需重启」提示条');
      await debugTab(page, 'performance');
      await toggle(page, '显示前端性能信息浮标');
      await page.locator('.debug-perf').waitFor();
      await page.locator('.sidebar-simulation').getByText('模拟少量数据').waitFor();
      assert(await configuration.getByRole('button', { name: '打开配置目录' }).isDisabled());
      assert(await dock.locator('[data-warning=recovery]').getByRole('button', { name: '查看系统诊断' }).isDisabled());
      const restartButtons = await page.locator('.restart-notice[data-preview=true]').getByRole('button', { name: '重启服务' }).all();
      assert.equal(restartButtons.length, 1);
      for (const restart of restartButtons) assert(await restart.isDisabled());
      assert.equal(mock.methods.filter(method => method.startsWith('POST ') && !method.includes('/settings/interface/')).length, 0);
      await debugTab(page, 'engine');
      await selectOption(page, '运行阶段预设', '重试等待中');
      await page.locator('.debug-running-step').getByText('重试等待中').waitFor();
      assert.deepEqual(mock.runningWrites, [{ enabled: true, scene: 'retry' }]);
      await page.getByRole('link', { name: '今日概览' }).click();
      await page.getByRole('region', { name: '今日概览' }).getByRole('heading', { name: '今日脉冲' }).waitFor();
      if (theme === 'light') {
        await page.setViewportSize({ width: 1280, height: 800 });
        await collapse.first().click();
        await checkWarningPill(pill, '--nx-color-danger', '3 项异常提醒（点击展开）');
        await dockGeometry(page, true);
        await capture(page, '01-bottom-baseline-aligned.png');
        await pill.click();
        await dockGeometry(page, false);
        await capture(page, '02-dock-3-cards-no-scrollbar.png');
        await collapse.first().click();
        for (const width of [768, 360]) {
          await page.setViewportSize({ width, height: 800 });
          await dockGeometry(page, true);
        }
        await page.setViewportSize({ width: 1280, height: 820 });
        await pill.click();
      }
      await page.getByRole('link', { name: '运行中心' }).click();
      await page.getByRole('region', { name: '运行中心' }).getByText('前端验收模拟队列', { exact: true }).first().waitFor();
      const log = page.locator('.run-log-panel');
      await log.scrollIntoViewIfNeeded();
      await log.getByText('[debug] retry: synthetic step update 1').waitFor();
      if (theme === 'light') {
        mock.trailingSkip = true;
        mock.executionRevision++;
        publish();
        await page.locator('.run-steps [data-phase=skipped]').waitFor();
        await log.getByText('暂无日志输出', { exact: true }).waitFor();
        assert.equal(mock.methods.some(method => method.endsWith('/logs/step-4/main/events')), false);
      }
      await page.locator('a[href="#/settings"]').click();
      await page.locator('#settings-debug').waitFor();
      await capture(page, number + '-settings-debug-light-mock-' + theme + '.png', theme === 'light' ? 100 : 385);
      await page.locator('.categories').getByRole('button', { name: '系统诊断' }).click();
      await page.locator('#settings-diagnostics .diagnostic-finding[data-preview=true]').first().waitFor();
      assert.equal(await page.locator('#settings-diagnostics .diagnostic-finding[data-preview=true]').count(), 2);
    });
  }
  await open(browser, { theme: 'dark', enabled: true, profile: 'light' }, async page => {
    await openDebug(page);
    await page.locator('label[for=debug-profile-heavy]').click();
    await selectOption(page, '大量数据历史规模', '2,000 条历史记录（高负载压测 · 90 天）');
    await debugTab(page, 'preview');
    await page.getByRole('button', { name: '触发警告 Toast' }).click();
    await page.locator('.debug-preview-toast').waitFor();
    await debugTab(page, 'data');
    assert(await page.locator('#debug-profile-heavy').isChecked());
    assert.match(await page.locator('.debug-field').filter({ hasText: '大量数据历史规模' }).getByRole('combobox').inputValue(), /2,000/);
    assert.equal(mock.profiles.length, 0);
    await capture(page, '05-settings-debug-heavy-dark.png', 103);
  });
  await open(browser, { theme: 'light', enabled: true, profile: 'empty' }, async page => {
    await openDebug(page);
    await checkCoverage(page, 'info', '空数据档位');
    await debugTab(page, 'engine');
    assert(await page.getByRole('radio', { name: /快速/ }).isEnabled());
  });
  for (const theme of ['dark', 'light']) {
    await open(browser, { theme, enabled: true, profile: 'heavy' }, page => checkHeavyDebug(page, theme));
  }
  await open(browser, { theme: 'light', enabled: true, remote: true }, async page => {
    assert.equal(await page.locator('#settings-debug, .debug-simulation, .debug-perf').count(), 0);
    assert.equal(mock.methods.filter(method => method.includes('/debug/')).length, 0);
  });
  await open(browser, { theme: 'light', enabled: true, warnings: true, locale: 'en-US' }, async page => {
    await openDebug(page, 'Debug mode');
    await debugTab(page, 'preview');
    await toggle(page, 'Preview the configuration diagnostics alert');
    await toggle(page, 'Preview the database recovery alert');
    await toggle(page, 'Preview the service restart banner');
    assert.equal(await page.locator('[data-preview=true]').count(), 0);
    const dock = page.locator('.app-debug-notices');
    assert.equal(await dock.locator('[data-warning=configuration][data-preview=false], [data-warning=recovery][data-preview=false]').count(), 2);
    await dock.getByRole('button', { name: 'Restart now', exact: true }).waitFor();
    await page.getByRole('button', { name: 'Show error toast', exact: true }).click();
    await page.locator('.debug-preview-toast').getByText('This is an error toast preview.').waitFor();
    await dock.locator('[data-warning=recovery]').getByRole('button', { name: 'View system diagnostics' }).click();
    await page.locator('#settings-diagnostics .disclosure-reveal[data-expanded=true]').waitFor();
    assert.equal(await page.locator('#settings-diagnostics .diagnostic-finding[data-preview=true]').count(), 0);
  });
  assert.deepEqual(consoleErrors, []);
  console.log('PASS Microsoft Edge ' + browser.version() + ' 1280×820');
  screenshots.forEach(name => console.log('PASS ' + name));
} finally {
  await browser?.close();
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
}
