import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { mkdir, readFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const [dist, edge, playwright, output] = process.argv.slice(2);
assert([dist, edge, playwright, output].every(value => value && path.isAbsolute(value)),
  'Pass absolute Vite output, Edge executable, playwright-core entry, and screenshot directory paths');
await mkdir(output, { recursive: true });
const { chromium } = await import(pathToFileURL(playwright).href);

const instanceId = '49e0b5ce-c715-4c9e-b111-ce7f99b20526';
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

function runningSimulation(enabled, scene) {
  return enabled ? { enabled, scene, runId: randomUUID() } : { enabled, scene: null, runId: null };
}

function scenario({ theme, enabled, profile = 'off', locale = 'zh-CN', remote = false, warnings = false }) {
  return { enabled, profile, historyScale: 600, seedMode: 'fixed', remote, warnings, processId: 1100,
    sequence: 1, executionRevision: 0, running: runningSimulation(profile === 'light', 'mid'), streams: new Set(),
    interface: { revision: 1, operationId: instanceId, values: { theme, locale, dashboardCards: ['status', 'running'],
      pinnedSettings: [], collapsedSettings: ['remote', 'proxy', 'updates', 'diagnostics', 'debug'] } },
    methods: [], profiles: [], runningWrites: [] };
}

function snapshot() {
  return { instanceId, streamId: 'stream-' + mock.processId, sequence: mock.sequence,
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
  return { revision: mock.executionRevision, items: [{ operationId: instanceId, runId: mock.running.runId, attemptId: instanceId,
    ordinal: mock.running.scene === 'retry' ? 2 : 1, phase: finishing ? 'collecting' : 'running', canCancel: false,
    cancellationRequested: false, steps, display: { targetKind: 'queue', targetId: 'demo', targetName: '前端验收模拟队列',
      mode: 'manual', maximumAttempts: 3 } }] };
}

async function jsonBody(request) {
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  return JSON.parse(Buffer.concat(chunks).toString());
}

function liveLogs(response, route) {
  const [, runId, attemptId, stepId, role] = /^\/control\/v1\/execution\/runs\/([^/]+)\/attempts\/([^/]+)\/logs\/([^/]+)\/([^/]+)\/events$/.exec(route) ?? [];
  assert.equal(runId, mock.running.runId);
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
  switch (route) {
    case '/control/v1/capabilities': return json({ instanceId, hostVersion: '0.18.0', capabilities: [
      'settings.read', 'settings.write', 'execution.read', 'automation.read', 'maintenance.restart', 'logs.read'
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
    case '/control/v1/automation': return json({ catalogRevision: 1, bundle, roots: [], revisions: [] });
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
    case '/control/v1/extensions/frontend': return json({ connectionKind: mock.remote ? 'remote' : 'local', extensions: [] });
    case '/control/v1/execution/active': return json(active());
    case '/control/v1/debug/state': return json(mock.enabled ? { debugEnabled: true, activeProfile: mock.profile,
      historyScale: mock.historyScale, seedMode: mock.seedMode, seed: 1800, hasRealBackup: mock.profile !== 'off',
      backupSummary: mock.profile === 'off' ? null : backupSummary, runningSimulation: mock.running } : { debugEnabled: false });
    case '/control/v1/debug/profile': {
      const change = await jsonBody(request);
      const operationId = randomUUID();
      mock.profiles.push(change);
      const current = mock;
      setTimeout(() => {
        current.processId++;
        current.profile = change.profile;
        current.historyScale = change.historyScale;
        current.seedMode = change.seedMode;
        current.running = runningSimulation(false, null);
        current.sequence = 1;
      }, 250);
      return json({ operationId, instanceId, targetProfile: change.profile }, 202);
    }
    case '/control/v1/debug/running': {
      const change = await jsonBody(request);
      mock.runningWrites.push(change);
      mock.running = runningSimulation(change.enabled, change.scene);
      mock.executionRevision++;
      json({ runningSimulation: mock.running, executionRevision: mock.executionRevision });
      publish();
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

function selectOption(page, field, value) {
  const select = page.locator('.debug-field').filter({ hasText: field }).locator('nexus-select');
  return select.getByRole('combobox').click().then(() => page.getByRole('option', { name: value }).click());
}

function toggle(page, title) {
  return page.getByRole('switch', { name: title, exact: true }).click();
}

async function apply(page, profile) {
  await page.locator('label[for=debug-profile-' + profile + ']').click();
  await page.getByRole('button', { name: '应用所选档位（安全重启）' }).click();
  await page.locator('.debug-reconnecting').waitFor();
  await page.locator('.debug-reconnecting').waitFor({ state: 'detached' });
  assert.equal(mock.profile, profile);
}

async function toastMotion(page) {
  await openDebug(page);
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
  await open(browser, { theme: 'light', enabled: true, reducedMotion: 'no-preference' }, toastMotion);
  await open(browser, { theme: 'light', enabled: false }, async page => {
    assert.equal(await page.locator('#settings-debug, .debug-simulation, .debug-perf').count(), 0);
    assert.equal(await page.getByText('调试模式', { exact: true }).count(), 0);
    await capture(page, '01-settings-hidden-light.png');
  });
  await open(browser, { theme: 'light', enabled: true }, async page => {
    await openDebug(page);
    assert(await page.getByRole('button', { name: '应用所选档位（安全重启）' }).isDisabled());
    await capture(page, '02-settings-debug-real-light.png');
    const before = await contentTop(page);
    await apply(page, 'light');
    await page.locator('.sidebar-simulation').waitFor();
    assert.equal(await contentTop(page), before);
    assert.deepEqual(mock.profiles, [{ profile: 'light', historyScale: 600, seedMode: 'fixed', regenerate: false,
      window: { visible: true, route: '/settings' } }]);
    await page.locator('.sidebar-simulation').getByRole('button', { name: '复原', exact: true }).click();
    await page.locator('.debug-reconnecting').waitFor();
    await page.locator('.sidebar-simulation').waitFor({ state: 'detached' });
    assert.equal(mock.profiles.at(-1).profile, 'off');
    assert.equal(mock.processId, 1102);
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
      const configuration = page.locator('.debug-warning[data-warning=configuration]');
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
      await toggle(page, '显示前端性能信息浮标');
      await page.locator('.debug-perf').waitFor();
      await page.locator('.sidebar-simulation').getByText('模拟少量数据').waitFor();
      assert(await configuration.getByRole('button', { name: '打开配置目录' }).isDisabled());
      assert(await page.locator('.debug-warning[data-warning=recovery]').getByRole('button', { name: '查看系统诊断' }).isDisabled());
      assert(await page.locator('.restart-notice[data-preview=true]').getByRole('button', { name: '重启服务' }).isDisabled());
      assert.equal(mock.methods.filter(method => method.startsWith('POST ') && !method.includes('/settings/interface/')).length, 0);
      await selectOption(page, '运行阶段预设', '重试等待中');
      await page.locator('.debug-running-step').getByText('重试等待中').waitFor();
      assert.deepEqual(mock.runningWrites, [{ enabled: true, scene: 'retry' }]);
      await page.getByRole('link', { name: '今日概览' }).click();
      await page.getByText('前端验收模拟队列', { exact: true }).first().waitFor();
      await page.getByRole('link', { name: '运行中心' }).click();
      await page.getByText('前端验收模拟队列', { exact: true }).first().waitFor();
      const log = page.locator('.run-log-resizable');
      await log.scrollIntoViewIfNeeded();
      await log.getByText('[debug] retry: synthetic step update 1').waitFor();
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
    await page.getByRole('button', { name: '触发警告 Toast' }).click();
    await page.locator('.debug-preview-toast').waitFor();
    assert.equal(mock.profiles.length, 0);
    await capture(page, '05-settings-debug-heavy-dark.png', 103);
  });
  await open(browser, { theme: 'light', enabled: true, remote: true }, async page => {
    assert.equal(await page.locator('#settings-debug, .debug-simulation, .debug-perf').count(), 0);
    assert.equal(mock.methods.filter(method => method.includes('/debug/')).length, 0);
  });
  await open(browser, { theme: 'light', enabled: true, warnings: true, locale: 'en-US' }, async page => {
    await openDebug(page, 'Debug mode');
    await toggle(page, 'Preview the configuration diagnostics alert');
    await toggle(page, 'Preview the database recovery alert');
    await toggle(page, 'Preview the service restart banner');
    assert.equal(await page.locator('[data-preview=true]').count(), 0);
    assert.equal(await page.locator('[data-warning][data-preview=false]').count(), 2);
    await page.getByRole('button', { name: 'Restart service', exact: true }).waitFor();
    await page.getByRole('button', { name: 'Show error toast', exact: true }).click();
    await page.locator('.debug-preview-toast').getByText('This is an error toast preview.').waitFor();
    await page.locator('.debug-warning[data-warning=recovery]').getByRole('button', { name: 'View system diagnostics' }).click();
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
