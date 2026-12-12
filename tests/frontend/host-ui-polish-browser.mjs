import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { mkdir, mkdtemp, writeFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { pathToFileURL } from 'node:url';

const [hostExe, playwrightModules, browserExe, output] = process.argv.slice(2);
assert.ok([hostExe, playwrightModules, browserExe, output].every(value => value && path.isAbsolute(value)),
  'Pass the isolated Test Host, Playwright modules, Edge, and output as absolute paths.');
const { chromium } = await import(pathToFileURL(path.join(playwrightModules, 'playwright-core/index.mjs')));
const run = await mkdtemp(path.join(output, 'screenshot-host-'));
const runtime = path.join(run, 'runtime');
const screenshots = path.join(output, 'screenshots');
await mkdir(screenshots, { recursive: true });
const listener = createServer().listen(0, '127.0.0.1');
await once(listener, 'listening');
const { port } = listener.address();
await new Promise(resolve => listener.close(resolve));
const origin = 'http://127.0.0.1:' + port;
const host = spawn(hostExe, ['serve', '--runtime-root', runtime, '--port', String(port)], { windowsHide: true });
const stopped = once(host, 'exit');
const errors = [];
const completed = [];
const scrollRestores = [];
let browser;
let page;
let failure;

try {
  const ready = AbortSignal.timeout(30000);
  while (true) {
    const response = await fetch(origin + '/control/v1/capabilities', { signal: ready }).catch(() => null);
    if (response?.ok) break;
    assert.equal(host.exitCode, null, 'The isolated Test Host exited before it became ready.');
    await delay(100, undefined, { signal: ready });
  }
  browser = await chromium.launch({ executablePath: browserExe, headless: true });
  page = await browser.newPage({ viewport: { width: 1280, height: 800 }, locale: 'zh-CN' });
  page.setDefaultTimeout(10000);
  page.on('console', message => {
    if (message.type() === 'error') errors.push({ message: message.text(), url: message.location().url });
  });
  page.on('pageerror', error => errors.push(error.message));
  await page.goto(origin + '/#/scripts');
  const control = (route, body) => page.evaluate(async ({ route, body }) => {
    const response = await fetch('/control/v1/' + route, body === undefined ? undefined : {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
    });
    if (!response.ok) throw new Error(route + ': ' + response.status + ' ' + await response.text());
    return response.json();
  }, { route, body });

  const fixtureRoot = path.join(run, 'fixtures');
  await mkdir(fixtureRoot);
  await writeFile(path.join(fixtureRoot, 'fixture.exe'), '');
  const [rootId, scriptId, userId, bindingId] = Array.from({ length: 4 }, () => randomUUID());
  const define = value => ({ expectedRevision: 0, value });
  const catalog = await control('automation');
  await control('automation/change', {
    format: 'nexus.control.automation-change', version: 1, operationId: randomUUID(),
    expectedCatalogRevision: catalog.catalogRevision,
    roots: [{ id: rootId, expectedRevision: 0, name: '验收脚本', kind: 'external', path: fixtureRoot }],
    scripts: [define({
      id: scriptId, name: '验收 - BetterGI', kind: 'generic', rootId, order: 0,
      executable: { rootId, relative: 'fixture.exe' }, arguments: [], configurationPaths: [], logPaths: [],
      limits: { maximumAttempts: 1, stallTimeoutSeconds: 300, totalTimeoutSeconds: 7200 },
      judgement: { successKeywords: [], failureKeywords: [], language: 'keywords' },
      updateConfigurationAtFinish: false, adapterResources: []
    })],
    users: [define({ id: userId, name: '前端界面验收', order: 0 })],
    bindings: [define({ id: bindingId, userId, scriptId, enabled: false, priority: 0,
      notifyEnabled: false, notificationTaskIds: [] })],
    queues: [], schedules: [], removed: []
  });
  const taskId = randomUUID();
  const notifications = await control('notifications');
  await control('notifications/save', {
    format: 'nexus.control.notification-command', version: 1, action: 'save', operationId: randomUUID(),
    expectedCatalogRevision: notifications.revision, taskId, expectedTaskRevision: 0, secrets: [],
    input: { name: '截图用通知', remark: '', kind: 'webhook', isEnabled: false, configuration: {
      screenshotEnabled: false, timeoutSeconds: 5, webhookKind: 'generic', webhookTemplate: '{"text":{text}}',
      feishuAppId: '', slackChannelId: '', smtpHost: '', smtpPort: 465, smtpSecurity: 'auto',
      smtpUser: '', smtpFrom: '', smtpTo: '', smtpSubjectPrefix: '[NexusPipeline]'
    } }
  });

  // The chooser needs two selectable options. Its adapter card uses a read-only fixture.
  await page.route(url => url.pathname === '/control/v1/extensions', route => route.fulfill({
    json: { hasReleaseTrust: false, items: [
      { extensionId: 'bettergi', artifactName: '更好的原神', kind: 'data-specialized',
        installedRevision: 1, isInstalled: true, desiredEnabled: true, activationId: randomUUID(),
        unavailableReason: null, capabilities: ['task.adapt'] }
    ] }
  }));
  await page.route('**/control/v1/extensions/bettergi/icon', route => route.fulfill({
    path: path.resolve('apps/web/src/assets/script-icons/generic.ico'), contentType: 'image/x-icon'
  }));
  await page.route('**/control/v1/extensions/bettergi/details', route => route.fulfill({
    json: { extensionId: 'bettergi', packageVersion: '1.0.0', installedRevision: 1,
      manifest: { extensionId: 'bettergi', kind: 'data-specialized', capabilities: ['task.adapt'] },
      documents: {}, diagnosticLocales: {} }
  }));
  await page.reload();

  const button = name => page.getByRole('button', { name, exact: true });
  const dialog = () => page.getByRole('dialog');
  const modal = () => page.locator('nexus-modal').filter({ has: page.locator('dialog[open]') });
  const close = () => modal().getByRole('button', { name: '关闭', exact: true });
  const back = () => modal().getByRole('button', { name: '返回', exact: true });
  const navigate = route => page.locator(`a[href="#/${route}"]`).first().click();

  async function sameShell(action, title) {
    const shell = await dialog().elementHandle();
    await shell.evaluate(element => {
      element.addEventListener('close', () => { element.dataset.stepWasClosed = 'true'; }, { once: true });
    });
    await action();
    await page.getByRole('dialog', { name: title, exact: true }).waitFor();
    assert.ok(await shell.evaluate(element => element.open && element.matches(':modal') &&
      !element.dataset.stepWasClosed && element.getAttribute('aria-label')), 'The initial dialog shell stayed open.');
    assert.ok(await back().isVisible());
    assert.equal(await page.evaluate(() => document.activeElement?.textContent?.trim()), title);
    await shell.dispose();
  }

  async function capture(file) {
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
    for (const panel of await page.locator('nexus-modal dialog[open] .panel').all()) {
      assert.equal(await panel.evaluate(element => element.scrollWidth > element.clientWidth + 1), false);
    }
    await page.screenshot({ path: path.join(screenshots, file), animations: 'disabled' });
    completed.push(file);
  }

  async function requireWidth(size, width) {
    await page.locator('nexus-modal dialog[open][data-size="' + size + '"]').waitFor();
    assert.deepEqual(await dialog().evaluate(element => ({
      width: element.offsetWidth, resizing: element.getAnimations().some(animation => animation.transitionProperty === 'max-width')
    })), { width, resizing: false });
  }

  async function checkScrollSwitch(action, pane, incoming, scrollTop, targetTop) {
    const hostModal = modal();
    await pane.evaluate(element => { element.style.minHeight = '1100px'; });
    const before = await hostModal.evaluate((element, top) => {
      element.scrollTop = top;
      return element.scrollTop;
    }, scrollTop);
    assert.equal(before, scrollTop);
    await action.evaluate(button => button.click());
    await incoming.waitFor();
    assert.equal(await pane.isVisible(), false);
    assert.equal(await incoming.evaluate(element => element.getAnimations().length), 0);
    assert.equal(await hostModal.evaluate(element => element.scrollTop), targetTop);
    scrollRestores.push({ from: before, to: targetTop });
  }

  async function requireTrend(id, emptyMessage, filename) {
    const trend = page.locator(`[data-item-id="${id}"] .outcome-trend`);
    await trend.getByRole('img').waitFor();
    assert.deepEqual(await trend.locator('.trend-guide').evaluateAll(guides => guides.map(guide => {
      const style = getComputedStyle(guide);
      const start = guide.getPointAtLength(0);
      const end = guide.getPointAtLength(guide.getTotalLength());
      return { startY: start.y, endY: end.y, dashed: style.strokeDasharray !== 'none', hasStroke: style.stroke !== 'none' };
    })), [8, 34].map(y => ({ startY: y, endY: y, dashed: true, hasStroke: true })));
    const failure = trend.locator('.trend-failure-line');
    if (emptyMessage) {
      await trend.getByText(emptyMessage, { exact: true }).waitFor();
      assert.equal(await failure.count(), 0);
    } else {
      await failure.waitFor({ state: 'attached' });
      assert.equal(await failure.getAttribute('stroke-dasharray'), '4 3');
      assert.equal(await trend.locator('.trend-success-line').count(), 1);
    }
    await capture(filename);
  }

  await requireTrend(scriptId, '近 15 天暂无执行记录', '07-scripts-empty-trend.png');
  await button('新建脚本实例').click();
  await requireWidth('normal', 680);
  await capture('05-new-script-modal-normal-width.png');
  const specialized = modal().getByRole('button', { name: /更好的原神/ });
  await sameShell(() => specialized.click(), '新建脚本实例 · 更好的原神');
  await requireWidth('wide', 960);
  assert.equal(await modal().locator('.editor-pane').evaluate(element => element.getAnimations().length), 0);
  assert.equal(await specialized.isVisible(), false);
  await capture('01-script-create-step2.png');
  await back().click();
  await requireWidth('normal', 680);
  assert.ok(await specialized.evaluate(element => document.activeElement === element));
  await close().click();

  await navigate('notifications');
  await requireTrend(taskId, '近 15 天暂无推送记录', '08-notifications-empty-trend.png');
  await button('添加通知任务').click();
  await requireWidth('normal', 680);
  await capture('06-new-notification-modal-normal-width.png');
  await sameShell(() => button('SMTP').click(), '添加通知任务 · SMTP');
  await requireWidth('wide', 960);
  assert.equal(await modal().locator('.notification-fields').evaluate(element => element.parentElement.getAnimations().length), 0);
  assert.equal(await button('SMTP').isVisible(), false);
  assert.ok(await modal().getByRole('button', { name: '保存', exact: true }).isVisible());
  await capture('02-notification-create-step2.png');
  await back().click();
  await requireWidth('normal', 680);
  assert.ok(await button('SMTP').evaluate(element => document.activeElement === element));
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await sameShell(() => button('Webhook').click(), '添加通知任务 · Webhook');
  await requireWidth('wide', 960);
  await close().click();
  await page.emulateMedia({ reducedMotion: 'no-preference' });

  await navigate('users');
  await button('用户管理').click();
  const entry = modal().getByRole('button', { name: /验收 - BetterGI/ });
  await sameShell(() => entry.click(), '用户管理 · 验收 - BetterGI');
  assert.equal(await modal().locator('.editor-breadcrumb').count(), 0);
  await capture('03-user-binding-step2.png');
  await back().click();
  await entry.waitFor();
  await page.waitForFunction(() => document.activeElement?.matches('.binding-entry'));
  const accountFields = modal().locator('.account-fields');
  const bindingDetail = modal().locator('.binding-detail');
  const notes = accountFields.locator('nexus-text-area[aria-label="备注"] textarea');
  await notes.fill('保留列表草稿');
  await checkScrollSwitch(entry, accountFields, bindingDetail, 220, 0);
  await checkScrollSwitch(back(), bindingDetail, accountFields, 180, 220);
  assert.equal(await notes.inputValue(), '保留列表草稿');
  await close().click();

  const { saved } = await control('settings');
  saved.values.service.webPort = port === 58733 ? 58734 : 58733;
  await control('settings', { format: 'nexus.control.host-settings', version: 1,
    operationId: randomUUID(), expectedRevision: saved.revision, values: saved.values });
  await navigate('settings');
  const dock = page.locator('.app-debug-notices');
  const restart = dock.getByRole('button', { name: '立即重启', exact: true });
  const pill = dock.getByRole('button', { name: /待重启.*Web 端口/ });
  const collapse = dock.getByRole('button', { name: '收起', exact: true });
  await pill.waitFor();
  const viewportHeight = () => page.locator('.workspace-scroll').evaluate(node => node.clientHeight);
  const beforeHeight = await viewportHeight();
  await pill.click();
  await restart.waitFor();
  assert.equal(await viewportHeight(), beforeHeight);
  assert.equal(await dock.evaluate(node => getComputedStyle(node).position), 'fixed');
  const serviceTab = page.locator('button[aria-controls="settings-service"]');
  if (await serviceTab.getAttribute('aria-expanded') !== 'true') await serviceTab.click();
  const webPort = page.locator('#settings-service .web-port');
  await webPort.locator('input').waitFor();
  assert.ok(await webPort.locator('strong').first().isVisible());
  assert.equal(await webPort.locator('[data-tab-id=auto]').isVisible(), false);
  assert.equal(await webPort.getByRole('tab', { selected: true }).innerText(), '自定义端口');
  assert.equal(await webPort.locator('input').inputValue(), String(saved.values.service.webPort));
  assert.equal(await page.locator('.restart-notice').count(), 1);
  assert.equal(await page.locator('.settings-page .restart-notice').count(), 0);
  assert.ok(await restart.isEnabled());
  assert.match(await dock.innerText(), /Web 端口/);
  await restart.click();
  const confirm = page.locator('nexus-confirm-dialog');
  await confirm.getByRole('button', { name: '取消' }).click();
  await confirm.waitFor({ state: 'detached' });
  await page.waitForFunction(() => {
    const dock = document.querySelector('.app-debug-notices');
    const probe = document.createElement('div');
    probe.style.cssText = 'position:fixed;visibility:hidden;block-size:var(--nx-toast-reserved-block)';
    document.body.append(probe);
    const reserved = probe.getBoundingClientRect().height;
    probe.remove();
    return reserved > dock.getBoundingClientRect().height;
  });
  await capture('02-settings-restart-dock-only.png');
  await collapse.click();
  await pill.waitFor();
  assert.equal(await restart.count(), 0);
  assert.ok(await pill.evaluate(button => document.activeElement === button));
  await navigate('dashboard');
  await pill.click();
  assert.ok(await restart.isVisible());
  assert.ok(await collapse.evaluate(button => document.activeElement === button));
  for (const [route, endpoint, field, id] of [
    ['scripts', '/control/v1/records/summary/scripts/days', 'scriptId', scriptId],
    ['notifications', '/control/v1/notifications/summary/days', 'taskId', taskId]
  ]) {
    await page.route(url => url.pathname === endpoint, async route => {
      const response = await route.fetch();
      const summary = await response.json();
      await route.fulfill({ response, json: { ...summary, items: [{
        [field]: id, succeeded: summary.dates.map((_, index) => index === 12 ? 3 : 0),
        failed: summary.dates.map((_, index) => index === 13 ? 1 : 0)
      }] } });
    });
    await navigate(route);
    await requireTrend(id, '', '09-' + route + '-populated-trend.png');
  }
  assert.deepEqual(errors, []);
} catch (error) {
  failure = error;
  if (page) console.error(await page.locator('nexus-modal').filter({ has: page.locator('dialog[open]') }).allTextContents());
  throw error;
} finally {
  await browser?.close();
  host.kill();
  await stopped;
  await writeFile(path.join(output, 'screenshots-receipt.json'), JSON.stringify({
    status: failure ? 'FAIL' : 'PASS', completed, scrollRestores, errors, failure: failure?.message
  }, null, 2) + '\n');
}
