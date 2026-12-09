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
const scrollTransitions = [];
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
    await page.waitForFunction(() => !document.querySelector(
      '.step-forward-enter-active, .step-forward-leave-active, .step-back-enter-active, .step-back-leave-active'));
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
    for (const panel of await page.locator('nexus-modal dialog[open] .panel').all()) {
      assert.equal(await panel.evaluate(element => element.scrollWidth > element.clientWidth + 1), false);
    }
    await page.screenshot({ path: path.join(screenshots, file), animations: 'disabled' });
    completed.push(file);
  }

  async function requireWidth(size, width) {
    await page.waitForFunction(({ size, width }) => {
      const modal = document.querySelector('nexus-modal[open]');
      const dialog = modal?.shadowRoot?.querySelector('dialog');
      return dialog?.dataset.size === size && Math.abs(dialog.getBoundingClientRect().width - width) < 1;
    }, { size, width });
  }

  async function checkScrollTransition(action, pane, hostModal, scrollTop, targetTop) {
    await pane.evaluate(element => { element.style.minHeight = '1100px'; });
    const before = await hostModal.evaluate((element, top) => {
      element.scrollTop = top;
      return element.scrollTop;
    }, scrollTop);
    assert.equal(before, scrollTop);
    await pane.evaluate(element => {
      const before = element.getBoundingClientRect().top;
      const observer = new MutationObserver(() => {
        if (!element.matches('.step-forward-leave-active, .step-back-leave-active')) return;
        observer.disconnect();
        requestAnimationFrame(() => {
          element.dataset.leaveDelta = String(element.getBoundingClientRect().top - before);
        });
      });
      observer.observe(element, { attributes: true, attributeFilter: ['class'] });
    });
    await action.evaluate(button => button.click());
    await pane.and(page.locator('[data-leave-delta]')).waitFor({ state: 'attached' });
    const delta = Number(await pane.getAttribute('data-leave-delta'));
    assert.ok(Math.abs(delta) <= 1, `Outgoing pane moved ${delta}px vertically`);
    await page.waitForFunction(() => !document.querySelector(
      '.step-forward-leave-active, .step-back-leave-active'));
    assert.equal(await pane.evaluate(element => element.style.top), '');
    assert.equal(await hostModal.evaluate(element => element.scrollTop), targetTop);
    scrollTransitions.push({ from: before, to: targetTop, delta });
  }

  await button('新建脚本实例').click();
  await requireWidth('normal', 680);
  await capture('05-new-script-modal-normal-width.png');
  const specialized = modal().getByRole('button', { name: /更好的原神/ });
  await sameShell(() => specialized.click(), '新建脚本实例 · 更好的原神');
  await requireWidth('wide', 960);
  await capture('01-script-create-step2.png');
  await back().click();
  await requireWidth('normal', 680);
  assert.ok(await specialized.evaluate(element => document.activeElement === element));
  await close().click();

  await navigate('notifications');
  await button('添加通知任务').click();
  await requireWidth('normal', 680);
  await capture('06-new-notification-modal-normal-width.png');
  await sameShell(() => button('SMTP').click(), '添加通知任务 · SMTP');
  await requireWidth('wide', 960);
  assert.ok(await modal().getByRole('button', { name: '保存', exact: true }).isVisible());
  await capture('02-notification-create-step2.png');
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await back().click();
  await requireWidth('normal', 680);
  assert.ok(await button('SMTP').evaluate(element => document.activeElement === element));
  await sameShell(() => button('Webhook').click(), '添加通知任务 · Webhook');
  await requireWidth('wide', 960);
  assert.equal(await page.locator('.modal-steps > div:not([inert])').last().evaluate(element => getComputedStyle(element).transform), 'none');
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
  await checkScrollTransition(entry, modal().locator('.account-fields'), modal(), 220, 0);
  await checkScrollTransition(back(), modal().locator('.binding-detail'), modal(), 180, 220);
  await close().click();

  const { saved } = await control('settings');
  saved.values.service.webPort = port === 58733 ? 58734 : 58733;
  await control('settings', { format: 'nexus.control.host-settings', version: 1,
    operationId: randomUUID(), expectedRevision: saved.revision, values: saved.values });
  await navigate('settings');
  const dock = page.locator('.app-debug-notices');
  const restart = dock.getByRole('button', { name: '立即重启服务', exact: true });
  const pill = dock.getByRole('button', { name: /点击展开/ });
  const collapse = dock.getByRole('button', { name: '收起', exact: true });
  await restart.waitFor();
  assert.equal(await page.locator('.restart-notice').count(), 1);
  assert.equal(await page.locator('.settings-page .restart-notice').count(), 0);
  assert.ok(await restart.isEnabled());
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
    status: failure ? 'FAIL' : 'PASS', completed, scrollTransitions, errors, failure: failure?.message
  }, null, 2) + '\n');
}
