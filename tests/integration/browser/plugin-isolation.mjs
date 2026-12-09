import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const [address, edge, modules, output] = process.argv.slice(2);
const { chromium } = await import(pathToFileURL(path.join(modules, 'playwright-core/index.mjs')));
const viewport = { width: 1280, height: 800 };
const png = '02-incompatible-plugin-single-uninstall.png';
const errors = [];
await fs.mkdir(output, { recursive: true });
const browser = await chromium.launch({ executablePath: edge, headless: true });
const page = await browser.newPage({ viewport, locale: 'zh-CN', reducedMotion: 'reduce' });
try {
  page.setDefaultTimeout(15000);
  page.on('pageerror', error => errors.push(String(error)));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
  await page.goto(address);
  await page.locator('a[href="#/plugins"]').first().click();
  const rows = page.locator('.plugin-list-items > .plugin-row');
  const incompatible = rows.filter({ has: page.getByText('不兼容', { exact: true }) });
  const healthy = rows.filter({ has: page.getByText('启用中', { exact: true }) });
  await healthy.waitFor();
  await incompatible.waitFor();
  await incompatible.click();
  const details = page.locator('.plugin-details');
  await details.getByText('不兼容', { exact: true }).waitFor();
  await details.getByText('此插件的清单与当前宿主不兼容。卸载后可安装兼容版本。').waitFor();
  const badges = locator => locator.locator('.badges nexus-badge').evaluateAll(
    items => items.map(item => item.shadowRoot?.querySelector('span')?.textContent));
  const actualBadges = await badges(incompatible);
  assert.ok(actualBadges.length === 2 || actualBadges.length === 3);
  assert.deepEqual(await badges(details), actualBadges);
  assert.equal(await details.locator('dt').filter({ hasText: /^来源$/ }).count(), 0);
  const uninstall = details.locator('.detail-actions').getByRole('button', { name: '卸载插件', exact: true });
  await uninstall.click({ trial: true });
  assert.equal(await page.locator('.plugin-list').getByRole('button', { name: /^卸载插件/ }).count(), 0);
  assert.equal(await page.getByRole('button', { name: /^卸载插件/ }).count(), 1);
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
  assert.equal(overflow, 0);
  await page.screenshot({ path: path.join(output, png), animations: 'disabled' });
  await uninstall.click();
  await page.locator('nexus-confirm-dialog').getByRole('button', { name: '确认', exact: true }).click();
  await incompatible.waitFor({ state: 'detached' });
  await healthy.waitFor();
  assert.deepEqual(errors, []);
  await fs.writeFile(path.join(output, 'receipt.json'), JSON.stringify({ status: 'PASS', browser: browser.version(),
    viewport, screenshot: png, horizontalOverflow: overflow, consoleErrors: errors, uninstall: 'completed' }, null, 2) + '\n');
} catch (error) {
  const rows = await page.locator('.plugin-row').evaluateAll(items => items.map(item => ({
    text: item.textContent?.trim(), statuses: [...item.querySelectorAll('nexus-badge')].map(badge => badge.shadowRoot?.textContent?.trim())
  })));
  throw new Error(JSON.stringify({ rows, errors }), { cause: error });
} finally {
  await browser.close();
}
