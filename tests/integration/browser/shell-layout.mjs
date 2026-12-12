import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import readline from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { pathToFileURL } from 'node:url';

const inputs = process.argv.slice(2);
assert.equal(inputs.length, 5);
assert.ok(inputs.every(value => path.isAbsolute(value)));
const [hostExe, workerExe, edge, modules, output] = inputs.map(value => path.resolve(value));
const root = fs.mkdtempSync(path.join(path.dirname(output), 'shell-layout-'));
const runtime = path.join(root, 'runtime');
fs.mkdirSync(output, { recursive: true });
const state = { auth: [], dock: [], running: null, consoleErrors: [], expectedNetworkErrors: [] };
const { chromium } = await import(pathToFileURL(path.join(modules, 'playwright-core/index.mjs')));
function runHost() {
  const stderr = fs.openSync(path.join(root, 'host.stderr.log'), 'a');
  try {
    return spawn(hostExe, ['serve', '--runtime-root', runtime, '--port', '0'], {
      windowsHide: true, env: { ...process.env, NEXUS_TEST_ROOT: root }, stdio: ['ignore', 'pipe', stderr]
    });
  } finally { fs.closeSync(stderr); }
}
let host, browser, address, active;
async function ready() {
  host = runHost();
  const lines = readline.createInterface({ input: host.stdout });
  try {
    return await Promise.race([
      (async () => {
        for await (const line of lines) {
          fs.appendFileSync(path.join(root, 'host.stdout.log'), line + '\n');
          if (!line.startsWith('{')) continue;
          const event = JSON.parse(line);
          if (event.kind === 'host.ready') return event.address;
          if (event.kind === 'host.startup.failed') throw Error(event.reason);
        }
        throw Error('Host exited before readiness');
      })(),
      delay(25000, undefined, { ref: false }).then(() => { throw Error('Host readiness timed out'); })
    ]);
  } finally { lines.close(); }
}
async function stopHost() {
  if (host && host.exitCode === null) {
    const exited = once(host, 'exit');
    host.kill();
    await exited;
  }
}
async function call(route, body) {
  const result = await fetch(address + '/control/v1/' + route, {
    method: body === undefined ? 'GET' : 'POST',
    headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body), signal: AbortSignal.timeout(15000)
  });
  assert.ok(result.ok, route + ' ' + result.status + ' ' + (result.ok ? '' : await result.text()));
  return result.json();
}
function observe(page, expected = []) {
  page.on('pageerror', error => state.consoleErrors.push(String(error)));
  page.on('console', message => {
    if (message.type() !== 'error') return;
    const matches = /^Failed to load resource: the server responded with a status of (\d+)/.exec(message.text());
    if (matches && expected.includes(Number(matches[1]))) state.expectedNetworkErrors.push(message.text());
    else state.consoleErrors.push(message.text());
  });
}
const shot = (page, name) => page.screenshot({ path: path.join(output, name), animations: 'disabled' });

async function auth(width, height, remote) {
  const page = await browser.newPage({ viewport: { width, height }, reducedMotion: 'reduce' });
  page.setDefaultTimeout(12000);
  observe(page, [401, 403, 429]);
  await page.goto(remote);
  const form = page.locator('.authentication');
  await form.waitFor();
  assert.equal(await page.locator('.app-shell').count(), 0);
  const input = form.locator('input');
  if (width === 360) {
    await input.fill('invalid-layout-fixture-credential');
    await form.getByRole('button', { name: '显示令牌' }).click();
    assert.equal(await input.getAttribute('type'), 'text');
    await form.getByRole('button', { name: '隐藏令牌' }).click();
    await input.press('Enter');
    await form.getByText('令牌无效或已轮换。', { exact: false }).waitFor();
    assert.equal(await input.getAttribute('aria-invalid'), 'true');
    assert.equal(await page.locator('.operation-toast').count(), 0);
  } else {
    const theme = await page.locator('body').getAttribute('data-theme');
    await page.getByRole('button', { name: '切换主题' }).click();
    assert.notEqual(await page.locator('body').getAttribute('data-theme'), theme);
    await page.getByRole('button', { name: '切换主题' }).click();
  }
  const result = await page.evaluate(() => ({
    width: innerWidth, overflow: document.documentElement.scrollWidth - innerWidth,
    input: document.querySelector('.authentication input').getBoundingClientRect().height,
    submit: document.querySelector('.authentication button[type=submit]').getBoundingClientRect().height
  }));
  assert.equal(result.overflow, 0); assert.ok(result.input >= 44 && result.submit >= 44);
  state.auth.push(result);
  await shot(page, width === 360 ? '02-remote-auth-mobile.png' : '01-remote-auth-desktop.png');
  await page.close();
}

async function dock(page) {
  await page.goto(address + '/#/settings');
  const debug = page.locator('#settings-debug');
  const toggle = name => debug.locator('nexus-switch-setting').filter({ has: page.getByText(name, { exact: true }) }).getByRole('switch');
  await debug.locator('.panel-heading').click();
  await debug.getByRole('tab', { name: '性能调试' }).click();
  await toggle('显示前端性能信息浮标').click();
  await debug.getByRole('tab', { name: '提示预览' }).click();
  const toastButton = debug.getByRole('button', { name: '触发信息 Toast' });
  const warnings = ['预览「配置诊断异常」提醒', '预览「数据库恢复受限」提醒', '预览「服务需重启」提示条'];
  for (const width of [1280, 820, 360]) {
    await page.setViewportSize({ width, height: 800 });
    for (const scene of ['toast', 'pill', 'cards']) {
      if (scene === 'pill') {
        for (const warning of warnings) await toggle(warning).press('Space');
        await page.locator('.debug-warning-collapse').first().click();
      } else if (scene === 'cards') await page.locator('.debug-warning-pill').click();
      await toastButton.press('Enter');
      const toast = page.locator('.debug-preview-toast');
      await toast.waitFor();
      await page.waitForFunction(() => {
        const toast = document.querySelector('.debug-preview-toast').getBoundingClientRect();
        const dock = document.querySelector('.app-debug-notices')?.getBoundingClientRect();
        return toast.bottom === (dock ? dock.top - 10 : innerHeight - 16);
      });
      const result = await page.evaluate(() => {
        const toast = document.querySelector('.debug-preview-toast');
        const hud = document.querySelector('.debug-perf');
        const dock = document.querySelector('.app-debug-notices');
        const t = toast.getBoundingClientRect(), h = hud.getBoundingClientRect(), d = dock?.getBoundingClientRect();
        const padding = node => [getComputedStyle(node).paddingBlockStart, getComputedStyle(node).paddingInlineStart];
        return { width: innerWidth, hudBottom: innerHeight - h.bottom, right: innerWidth - t.right,
          bottomDifference: (d?.bottom ?? t.bottom) - h.bottom, toastHeight: t.height, hudHeight: h.height,
          dockHeight: d?.height, gap: d && d.top - t.bottom, rightDifference: d && d.right - t.right,
          notices: dock?.querySelectorAll('.debug-warning').length ?? 0, dockOverflow: dock && 'visible' === getComputedStyle(dock).overflow,
          overflow: document.documentElement.scrollWidth - innerWidth, toastPadding: padding(toast), hudPadding: padding(hud) };
      });
      state.dock.push({ scene, ...result });
      assert.deepEqual([result.hudBottom, result.right, result.bottomDifference, result.overflow], [16, 16, 0, 0]);
      assert.deepEqual(result.toastPadding, ['8px', '14px']); assert.deepEqual(result.hudPadding, result.toastPadding);
      if (scene === 'toast') assert.deepEqual([result.hudHeight, result.toastHeight], [36, 36]);
      else assert.deepEqual([result.gap, result.rightDifference, result.dockOverflow], [10, 0, true]);
      if (scene === 'pill') assert.equal(result.dockHeight, result.hudHeight);
      if (scene === 'cards') assert.equal(result.notices, 3);
      if (width === 1280 && scene !== 'pill')
        await shot(page, scene === 'toast' ? '03-bottom-dock-toast-only.png' : '04-bottom-dock-3-cards-toast.png');
    }
    for (const warning of warnings) await toggle(warning).press('Space');
  }
}

async function running(page) {
  let frameRequests = 0;
  page.on('request', request => { if (/\/media\/previews\/[^/]+\/frame$/.test(new URL(request.url()).pathname)) frameRequests++; });
  const [rootId, gameRoot, scriptId, userId, bindingId] = Array.from({ length: 5 }, () => randomUUID());
  const game = path.join(root, 'game');
  fs.cpSync(path.dirname(workerExe), game, { recursive: true });
  const worker = { rootId, relative: path.basename(workerExe) };
  const gameWorker = { rootId: gameRoot, relative: worker.relative };
  const marker = path.join(root, 'window');
  const main = path.join(root, 'main');
  const roots = [[rootId, 'Script worker', path.dirname(workerExe)], [gameRoot, 'Game window', game]]
    .map(([id, name, location]) => ({ id, name, expectedRevision: 0, kind: 'external', path: location }));
  const script = { id: scriptId, name: '隔离截图验证', kind: 'generic', rootId, executable: worker,
    arguments: ['process-output', 'wait', main], configurationPaths: [], logPaths: [], adapterResources: [],
    updateConfigurationAtFinish: false, limits: { maximumAttempts: 1, stallTimeoutSeconds: 60, totalTimeoutSeconds: 120 },
    judgement: { language: 'keywords', successKeywords: ['fixture-finished'], failureKeywords: [] },
    target: { kind: 'pc', launchByHost: true, waitSeconds: 15, forceCloseAtEnd: true,
      pc: { launchExecutable: gameWorker, readyExecutable: gameWorker, readinessMode: 'visibleWindow',
        arguments: ['capture-window-fixture', marker, 'wide-frame'] } } };
  const catalog = await call('automation/change', { format: 'nexus.control.automation-change', version: 1,
    operationId: randomUUID(), expectedCatalogRevision: 0, roots, scripts: [{ expectedRevision: 0, value: script }],
    users: [{ expectedRevision: 0, value: { id: userId, name: '测试账号', order: 0 } }],
    bindings: [{ expectedRevision: 0, value: { id: bindingId, userId, scriptId, enabled: true, priority: 0,
      notifyEnabled: false, notificationTaskIds: [] } }], schedules: [], queues: [], removed: [] });
  const settings = await call('settings');
  const selection = { format: 'nexus.control.execution-selection', version: 1, expectedCatalogRevision: catalog.catalogRevision,
    expectedSettingsRevision: settings.saved.revision, target: { kind: 'binding', bindingId } };
  const preview = await call('execution/preview', selection);
  assert.equal(preview.hasRunnable, true, JSON.stringify(preview));
  await page.setViewportSize({ width: 1280, height: 720 });
  await page.goto(address + '/#/dispatch');
  await page.locator('.app-shell').waitFor();
  const operation = randomUUID();
  active = { operation, ...await call('execution/start/' + operation, selection) };
  const item = page.locator('.running-item[data-run-id="' + active.runId + '"]');
  await item.locator('.screenshot-panel').waitFor();
  const measure = () => item.evaluate(element => {
    const log = element.querySelector('.script-log-live').getBoundingClientRect();
    const panel = element.querySelector('.screenshot-panel').getBoundingClientRect();
    const workspace = element.closest('.workspace');
    const scroll = workspace.closest('.workspace-scroll').shadowRoot.querySelector('.viewport');
    const cardBottom = element.closest('.dispatch-running').getBoundingClientRect().bottom;
    return { outerScroll: scroll.scrollHeight - scroll.clientHeight,
      bottomGap: workspace.getBoundingClientRect().bottom - parseFloat(getComputedStyle(workspace).paddingBottom) - cardBottom,
      topDifference: panel.top - log.top, bottomDifference: panel.bottom - log.bottom, height: log.height, bottom: log.bottom,
      overflow: document.documentElement.scrollWidth - innerWidth };
  });
  const initial = await measure();
  const image = item.locator('.screenshot-image');
  await image.waitFor({ timeout: 20000 });
  const frame = await image.evaluate(element => [element.naturalWidth, element.naturalHeight]);
  assert.equal(frame[0] / frame[1], 16 / 9);
  const loaded = await measure();
  state.running = { initial, loaded, frame };
  for (const row of [initial, loaded]) {
    assert.deepEqual([row.topDifference, row.bottomDifference, row.overflow], [0, 0, 0]);
    assert.equal(row.outerScroll, 0);
    assert(Math.abs(row.bottomGap) <= 1);
    assert(row.bottom <= 720);
  }
  assert.equal(initial.height, loaded.height);
  await item.getByRole('button', { name: '放大日志' }).click();
  const log = page.getByRole('dialog', { name: '实时日志' });
  assert.equal((await log.boundingBox()).width, 960);
  assert.equal((await log.boundingBox()).height, 452);
  await log.getByRole('button', { name: '关闭' }).last().click();
  await item.getByRole('button', { name: '立即刷新' }).waitFor();
  await item.getByRole('button', { name: '暂停预览' }).waitFor();
  await shot(page, '05-running-log-screenshot-aligned.png');
  await item.getByRole('button', { name: '暂停预览' }).click();
  assert(await image.isVisible());
  const pausedAt = frameRequests;
  await delay(5200);
  assert.equal(frameRequests, pausedAt);
  const resumed = page.waitForResponse(response => /\/media\/previews\/[^/]+\/frame$/.test(new URL(response.url()).pathname),
    { timeout: 4000 });
  await item.getByRole('button', { name: '继续预览' }).click();
  await resumed;
  const refreshed = page.waitForRequest(request => /\/media\/previews\/[^/]+\/frame$/.test(new URL(request.url()).pathname),
    { timeout: 4000 });
  await item.getByRole('button', { name: '立即刷新' }).click();
  await refreshed;
  state.running.pauseAndRefresh = true;
}

try {
  address = await ready();
  const settings = (await call('settings')).saved.values;
  await stopHost();
  const settingsPath = path.join(runtime, 'data/config/settings.json');
  settings.debug = { enabled: true };
  settings.service.allowRemoteAccess = true;
  fs.writeFileSync(settingsPath, JSON.stringify(settings, null, 2) + '\n');
  address = await ready();
  const ip = Object.values(os.networkInterfaces()).flat().find(item => item?.family === 'IPv4' && !item.internal);
  assert.ok(ip, 'A non-loopback address is required to exercise remote access');
  const remote = new URL(address); remote.hostname = ip.address;
  browser = await chromium.launch({ executablePath: edge, headless: true, args: ['--no-proxy-server'] });
  await auth(1280, 800, remote.href);
  await auth(360, 780, remote.href);
  const page = await browser.newPage({ viewport: { width: 1280, height: 800 }, reducedMotion: 'reduce' });
  page.setDefaultTimeout(12000);
  observe(page, [403, 409]);
  await dock(page);
  await page.setViewportSize({ width: 1280, height: 681 });
  state.headings = {};
  for (const route of ['dashboard', 'queues', 'scripts', 'users', 'emulators', 'history', 'plugins', 'notifications', 'settings', 'dispatch']) {
    await page.evaluate(next => { location.hash = '#/' + next; }, route);
    const heading = page.locator('.workspace-scroll[data-page="' + route + '"] .workspace-header h1');
    await heading.waitFor();
    const { x, y } = await heading.boundingBox();
    state.headings[route] = { x, y };
    assert.deepEqual(state.headings[route], state.headings.dashboard, route);
  }
  await running(page);
  assert.deepEqual(state.consoleErrors, []);
  state.status = 'PASS';
} catch (error) {
  state.status = 'FAIL';
  state.error = String(error.stack ?? error);
  process.exitCode = 1;
} finally {
  if (active) {
    try {
      await call(`execution/${active.operation}/cancel/${randomUUID()}`, { format: 'nexus.control.execution-cancellation',
        version: 1, runId: active.runId, attemptId: active.attemptId });
    } catch (error) { state.cleanup = String(error); process.exitCode = 1; }
  }
  await browser?.close();
  await stopHost();
  fs.writeFileSync(path.join(output, 'screenshots-receipt.json'), JSON.stringify(state, null, 2) + '\n');
  console.log(JSON.stringify({ status: state.status, output, error: state.error }));
}
