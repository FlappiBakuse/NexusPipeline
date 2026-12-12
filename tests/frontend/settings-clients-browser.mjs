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
await mkdir(output, { recursive: true });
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

const browser = await chromium.launch({ executablePath: browserExe, headless: true });
const errors = [];
const captures = [];
const make = async (width, height) => {
  const page = await browser.newPage({ viewport: { width, height }, reducedMotion: 'reduce', locale: 'zh-CN' });
  page.setDefaultTimeout(8000);
  page.on('pageerror', error => errors.push(error.message));
  return page;
};
const tab = (page, id) => page.locator('.categories [aria-controls=settings-' + id + ']');
async function choose(page, id) {
  const button = tab(page, id);
  await button.waitFor();
  if (await button.getAttribute('aria-expanded') !== 'true') await button.click();
  await page.locator('#settings-' + id + ' .disclosure-reveal:not([inert])').waitFor({ state: 'attached' });
}
async function capture(page, name) {
  await page.evaluate(() => document.fonts.ready.then(() => new Promise(resolve =>
    requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))));
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await page.screenshot({ path: path.join(screenshots, name + '.png'), animations: 'disabled' });
  captures.push(name);
}
async function clients() {
  const desktop = await make(1280, 759), phone = await make(402, 874);
  const changes = [];
  for (const page of [desktop, phone]) page.on('request', request => {
    if (request.method() === 'POST' && request.url().endsWith('/settings/interface/change')) changes.push(request.url());
  });
  // Isolated loopback Host. Model the initial remote credential challenge in the phone context.
  await phone.route('**/control/v1/capabilities', route => route.request().headers().authorization
    ? route.continue() : route.fulfill({ status: 401, json: { code: 'access_denied' } }));
  await desktop.goto(origin + '/#/settings');
  await choose(desktop, 'proxy');
  await phone.goto(origin + '/#/settings');
  await phone.locator('#remote-auth-token').fill(randomUUID());
  await phone.locator('.authentication button[type=submit]').click();
  await choose(phone, 'remote');
  const theme = page => page.locator('body').getAttribute('data-theme');
  const original = await theme(desktop);
  await phone.getByRole('button', { name: '切换主题' }).click();
  await phone.waitForFunction(previous => document.body.dataset.theme !== previous, original);
  await choose(phone, 'service');
  await choose(phone, 'remote');
  assert.equal(await theme(desktop), original);
  assert.deepEqual(changes, []);
  const viewport = desktop.locator('.workspace-scroll');
  const position = () => viewport.evaluate(node => [node.scrollTop, node.clientHeight]);
  const before = await position();
  const switches = phone.locator('#settings-remote nexus-switch-setting');
  await switches.nth(1).locator('button').click();
  await desktop.locator('.debug-warning-pill').waitFor();
  await phone.locator('.restart-notice').waitFor();
  assert.equal(await tab(desktop, 'proxy').getAttribute('aria-expanded'), 'true');
  assert.deepEqual(await position(), before);
  await capture(desktop, 'passive');
  await capture(phone, 'initiator');
  await desktop.locator('.debug-warning-pill').click();
  await phone.locator('.debug-warning-collapse').click();
  assert.equal(await desktop.locator('.restart-notice').count(), 1);
  assert.deepEqual(await position(), before);
  await choose(desktop, 'remote');
  await desktop.locator('.workspace-scroll').evaluate(el => { el.scrollTop = el.scrollHeight; });
  const bottom = await desktop.locator('.settings-page').evaluate(el => el.getBoundingClientRect().bottom);
  const top = await desktop.locator('.app-debug-notices').evaluate(el => el.getBoundingClientRect().top);
  assert.ok(bottom <= top, 'the final settings control scrolls clear of the floating card');
  // Keep the listener on this test's ephemeral port so both clients can reconnect to the same origin.
  await choose(desktop, 'service');
  await desktop.getByRole('tab', { name: '自定义端口' }).click();
  const field = desktop.locator('.web-port input');
  await field.fill(String(port));
  await field.press('Tab');
  await desktop.getByText('2 项更改待重启').waitFor();
  await choose(desktop, 'proxy');
  await desktop.locator('.restart-notice .primary').click();
  await desktop.locator('nexus-confirm-dialog').getByRole('button', { name: '确认', exact: true }).click();
  for (const [client, category] of [[desktop, 'proxy'], [phone, 'remote']]) {
    await client.locator('.app-debug-notices').waitFor({ state: 'detached', timeout: 50000 });
    await client.locator('.connection-toast').waitFor({ state: 'detached', timeout: 30000 });
    await tab(client, category).waitFor();
    assert.equal(await tab(client, category).getAttribute('aria-expanded'), 'true');
    assert.equal(new URL(client.url()).hash, '#/settings');
    await capture(client, 'reconnected-' + category);
  }
  await desktop.close();
  await phone.close();
}
async function gallery() {
  const page = await make(402, 874);
  let scene, theme;
  const settings = await (await fetch(origin + '/control/v1/settings')).json();
  const status = await (await fetch(origin + '/control/v1/status')).json();
  const appearance = await (await fetch(origin + '/control/v1/settings/interface')).json();
  await page.route('**/control/v1/settings/interface', route => route.fulfill({ json: {
    ...appearance, values: { ...appearance.values, theme }
  } }));
  await page.route(url => url.pathname === '/control/v1/settings', route => {
    const model = structuredClone(settings);
    const service = model.saved.values.service;
    service.allowRemoteAccess = scene !== 'off';
    model.effective.service.allowRemoteAccess = !['pending', 'off'].includes(scene);
    model.effective.service.mcpEnabled = false;
    service.mcpEnabled = scene === 'blocked';
    service.webPort = scene === 'fixed' ? 59001 : 0;
    model.effective.service.webPort = 0;
    model.restartReasons = ['pending', 'blocked', 'fixed'].includes(scene) ? ['service'] : [];
    return route.fulfill({ json: model });
  });
  await page.route('**/control/v1/status', route => route.fulfill({ json: {
    ...status, currentWebPort: scene === 'busy' ? 59482 : 58731,
    accessAddresses: { lan: ['http://192.168.124.12:58731', 'http://172.19.48.1:58731'], public: [] }
  } }));
  await page.route('**/control/v1/local/lan-access', route => route.fulfill({ json: {
    state: scene === 'blocked' ? 'blocked' : 'allowed', canRepair: scene === 'blocked',
    address: '192.168.124.12', adapter: 'WLAN', adapters: { '172.19.48.1': 'Hyper-V' }
  } }));
  for (const [width, height, palette] of [[402, 874, 'dark'], [1280, 759, 'dark'], [360, 800, 'light'], [1280, 800, 'light']]) {
    theme = palette;
    await page.setViewportSize({ width, height });
    for (scene of ['pending', 'blocked', 'normal', 'off', 'default', 'busy', 'fixed']) {
      const portView = ['default', 'busy', 'fixed'].includes(scene);
      await page.goto(origin + '/?case=' + scene + width + height + '#/settings');
      await choose(page, portView ? 'service' : 'remote');
      if (['pending', 'blocked', 'fixed'].includes(scene)) {
        await page.locator('.debug-warning-pill').click();
        await page.locator('.restart-notice').waitFor();
        assert.equal(await page.locator('.restart-notice .primary').count(), 1);
      }
      if (scene === 'pending' && width <= 402) {
        const rect = await page.locator('.token-input').evaluate(el => [...el.children].map(x => x.getBoundingClientRect().toJSON()));
        assert.ok(Math.abs(rect[0].right - rect[2].right) < 1 && rect[2].height >= 44);
      }
      if (['blocked', 'normal'].includes(scene)) {
        await page.locator('.diagnosis .result').waitFor();
        assert.equal(await page.locator('.path i').count(), 3);
        await page.locator('.address').evaluate(el => el.scrollIntoView({ block: 'start' }));
      }
      if (portView) await page.locator('.web-port').evaluate(el => el.scrollIntoView({ block: 'start' }));
      if (portView || ['blocked', 'normal'].includes(scene)) await page.locator('.workspace-scroll').evaluate(el => { el.scrollTop -= 18; });
      await capture(page, width + '-' + theme + '-' + scene);
      if (scene === 'blocked') {
        await page.getByRole('button', { name: '查看修复方案' }).click();
        const modal = page.locator('nexus-modal:visible');
        await modal.getByText('TCP 58731').waitFor();
        const actions = await modal.locator('[slot=footer]').evaluateAll(items => items.map(el => el.getBoundingClientRect().toJSON()));
        assert.equal(actions.length, 2);
        assert.equal(actions[0].top, actions[1].top);
        assert.ok(actions[1].left - actions[0].right >= 8);
        await capture(page, width + '-' + theme + '-approval');
        await modal.getByRole('button', { name: '取消' }).click();
        await page.locator('.debug-warning-collapse').click();
        await capture(page, width + '-' + theme + '-folded');
      }
    }
  }
}
try {
  const ready = AbortSignal.timeout(30000);
  while (!(await fetch(origin + '/control/v1/capabilities', { signal: ready }).catch(() => null))?.ok) {
    assert.equal(host.exitCode, null);
    await delay(100, undefined, { signal: ready });
  }
  await gallery();
  await clients();
  assert.deepEqual(errors, []);
  await writeFile(path.join(output, 'receipt.json'), JSON.stringify({ captures, errors }, null, 2));
  console.log('Verified', captures.length, 'screenshots and two independent sessions');
} catch (error) {
  console.error(captures.at(-1), errors);
  for (const [i, context] of browser.contexts().entries())
    await context.pages()[0]?.screenshot({ path: path.join(output, 'failure-' + i + '.png') });
  throw error;
} finally {
  host.kill();
  await stopped;
  await browser.close();
}
