import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { executionFixtureHttp, executionFixtureInputs, finishFixtureRuns, startFixtureRun } from './execution-fixture-http.mjs';
import { waitForRecovery } from './runtime-ready.mjs';

const input = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'));
const token = process.env[input.tokenEnvironment];
if (!token || input.context?.bindings?.length !== 2 || !path.isAbsolute(input.output)) throw Error('screenshot_inputs_required');
const { chromium } = await import(pathToFileURL(path.join(input.modules, 'playwright-core/index.mjs')).href);
const executable = input.browser;
if (!path.isAbsolute(executable || '') || !fs.statSync(executable).isFile()) throw new Error('explicit_browser_required');
const sources = executionFixtureInputs(process.argv[1], executable);
const checks = [], errors = [], frames = [], grants = new Map(), runs = [], requests = [], calls = [];
const admissions = [], starts = [];
const { call: readControl, until: waitForReady } = executionFixtureHttp(input.address, token, 30000);
let browser, page, slow = false;
let failure, activeAtFailure;
const cleanupErrors = [];
const describeError = error => String(error?.stack || error).replaceAll(token, '[redacted]');
const heldFrames = [];
let fault; const faults = [], observerFailures = [], httpFailures = [];
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
async function json(route, body) {
  const call = { route, started: Date.now() }; calls.push(call);
  let response;
  try { response = await fetch(new URL(route, input.address), { method: body === undefined ? 'GET' : 'POST',
    headers: { Authorization: 'Bearer ' + token, ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
    ...(body === undefined ? {} : { body: JSON.stringify(body) }), signal: AbortSignal.timeout(20000) }); }
  catch (error) { call.error = String(error); throw Error(route + ':' + error); }
  finally { call.elapsed = Date.now() - call.started; }
  call.status = response.status;
  if (!response.ok) throw Error(route + ':' + response.status + ':' + await response.text());
  return response.json();
}
async function until(check, message, timeout = 30000) {
  const deadline = Date.now() + timeout;
  while (!await check()) { if (Date.now() > deadline) throw Error(message); await delay(50); }
}
async function cancel(run) {
  return json(`/control/v1/execution/${run.operationId}/cancel/${crypto.randomUUID()}`,
    { format: 'nexus.control.execution-cancellation', version: 1, runId: run.runId, attemptId: run.attemptId });
}
try {
  browser = await chromium.launch({ executablePath: executable, headless: true });
  page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
  page.setDefaultTimeout(30000); page.on('pageerror', error => errors.push(String(error)));
  page.on('response', async response => {
    if (response.status() >= 400) httpFailures.push({ path: new URL(response.url()).pathname, status: response.status(), at: Date.now() });
    if (new URL(response.url()).pathname === '/control/v1/media/previews' && response.ok()) {
      try { const grant = await response.json(); grants.set(grant.previewId, grant); }
      catch (error) { observerFailures.push(String(error)); }
    }
  });
  await page.route('**/control/v1/media/previews/*/frame', async route => {
    const previewId = new URL(route.request().url()).pathname.split('/').at(-2);
    const started = Date.now(); requests.push({ previewId, started });
    try {
      const response = await route.fetch();
      const bytes = await response.body();
      if (response.ok()) {
        const capturedAt = response.headers()['x-captured-at'];
        frames.push({ previewId, started, received: Date.now(), capturedAt,
          width: bytes.readUInt32BE(16), height: bytes.readUInt32BE(20), sha256: hashBytes(bytes) });
        if (slow) await new Promise(resolve => heldFrames.push(resolve));
      }
      if (response.ok() && fault && grants.get(previewId)?.runId === runs[0]?.runId) {
        const injected = fault; fault = undefined; faults.push(injected);
        if (injected === 'disconnect') { await route.abort('connectionreset'); return; }
        await route.fulfill({ response, body: bytes.subarray(0, 33),
          headers: { ...response.headers(), 'content-length': '33' } }); return;
      }
      await route.fulfill({ response, body: bytes });
    } catch (error) {
      if (!/cancel|closed|abort|disposed/i.test(String(error))) errors.push(String(error));
    }
  });
  await page.goto(input.address);
  await page.locator('a[href="#/dispatch"]').first().click();
  await waitForRecovery(readControl, waitForReady);
  for (const bindingId of input.context.bindings) {
    const definitions = await json('/control/v1/automation'), settings = await json('/control/v1/settings');
    const operationId = crypto.randomUUID();
    const selection = { format: 'nexus.control.execution-selection', version: 1,
      expectedCatalogRevision: definitions.catalogRevision, expectedSettingsRevision: settings.saved.revision,
      target: { kind: 'binding', bindingId } };
    const preview = await json('/control/v1/execution/preview', selection);
    admissions.push({ operationId, bindingId, preview });
    assert.equal(preview.hasRunnable, true, 'native_capture_admission:' + preview.reasonCode);
    runs.push(await startFixtureRun(starts, operationId, () => json('/control/v1/execution/start/' + operationId, selection)));
  }
  await until(() => page.locator('.running-item .screenshot-image:visible').count().then(count => count === 2), 'two_native_previews_missing');
  for (const [index, run] of runs.entries()) {
    const image = page.locator(`.running-item[data-run-id="${run.runId}"] .screenshot-image`);
    assert.deepEqual(await image.evaluate(node => [node.naturalWidth, node.naturalHeight]), input.context.dimensions[index]);
    if (input.context.pixels[index]) assert.deepEqual(await image.evaluate(node => {
      const canvas = document.createElement('canvas'); canvas.width = node.naturalWidth; canvas.height = node.naturalHeight;
      const context = canvas.getContext('2d'); context.drawImage(node, 0, 0);
      return Array.from(context.getImageData(Math.floor(canvas.width * .75), Math.floor(canvas.height * .5), 1, 1).data).slice(0, 3);
    }), input.context.pixels[index]);
  }
  assert.ok(frames.every(frame => frame.width > 0 && frame.height > 0 && frame.height <= 360 &&
    Number.isFinite(Date.parse(frame.capturedAt)) && Date.parse(frame.capturedAt) <= frame.received));
  checks.push('actual native frames reach distinct production surfaces at their expected preview dimensions with Host capture time');
  const firstCount = frames.length;
  await until(() => frames.length >= firstCount + 2, 'five_second_samples_missing');
  for (const run of runs) {
    const samples = frames.filter(frame => grants.get(frame.previewId)?.runId === run.runId);
    assert.ok(samples.length >= 2);
    assert.ok(samples.every(frame => grants.get(frame.previewId).attemptId === run.attemptId));
    for (let index = 1; index < samples.length; index++) assert.ok(samples[index].started - samples[index - 1].started >= 4500);
  }
  checks.push('five second sampling binds each grant to its original run and attempt');
  slow = true;
  await until(() => heldFrames.length === 2, 'two_slow_frames_missing');
  const heldCount = requests.length;
  await delay(5200); assert.equal(requests.length, heldCount);
  await page.locator('a[href="#/users"]').first().click();
  for (const release of heldFrames.splice(0)) release();
  await delay(7500); assert.equal(requests.length, heldCount);
  checks.push('slow actual responses never overlap and hidden surfaces reject late frames without new reads');
  slow = false;
  await page.locator('a[href="#/dispatch"]').first().click();
  await until(() => page.locator('.running-item .screenshot-image:visible').count().then(count => count === 2), 'restored_frames_missing');
  const item = page.locator('.running-item').first();
  const panel = item.locator('.screenshot-panel');
  const geometry = () => item.evaluate(element => {
    const log = element.querySelector('.script-log-live').getBoundingClientRect();
    const screenshot = element.querySelector('.screenshot-panel').getBoundingClientRect();
    return { topDifference: screenshot.top - log.top, bottomDifference: screenshot.bottom - log.bottom, height: log.height,
      horizontalOverflow: document.documentElement.scrollWidth - innerWidth };
  });
  const initial = await geometry();
  assert.equal(initial.topDifference, 0); assert.equal(initial.bottomDifference, 0); assert.equal(initial.horizontalOverflow, 0);
  const separator = await item.locator('.log-resize').boundingBox();
  await page.mouse.move(separator.x + separator.width / 2, separator.y + separator.height / 2);
  await page.mouse.down(); await page.mouse.move(separator.x + separator.width / 2, separator.y + 48); await page.mouse.up();
  const resized = await geometry();
  assert.equal(resized.topDifference, 0); assert.equal(resized.bottomDifference, 0);
  assert.ok(resized.height > initial.height);
  await page.screenshot({ path: path.join(input.output, '05-running-log-screenshot-aligned.png') });
  fs.writeFileSync(path.join(input.output, 'running-geometry.json'), JSON.stringify({ initial, resized }, null, 2));
  checks.push('log and preview borders align before and after a pointer resize');
  await panel.getByRole('button', { name: '暂停预览' }).click();
  await panel.getByText('已暂停').last().waitFor();
  await panel.locator('.screenshot-image').waitFor({ state: 'detached' });
  const stopped = requests.filter(request => grants.get(request.previewId)?.runId === runs[0].runId).length;
  await delay(5500);
  assert.equal(requests.filter(request => grants.get(request.previewId)?.runId === runs[0].runId).length, stopped);
  await panel.getByRole('button', { name: '继续预览' }).click();
  await panel.locator('.screenshot-image').waitFor();
  const beforeRefresh = frames.length;
  await panel.getByRole('button', { name: '立即刷新' }).click();
  await until(() => frames.length > beforeRefresh && frames.at(-1).previewId &&
    grants.get(frames.at(-1).previewId)?.runId === runs[0].runId, 'manual_refresh_missing', 4000);
  checks.push('manual pause releases the frame and resume and refresh capture immediately');
  for (const injected of ['decode', 'disconnect']) {
    const count = faults.length; fault = injected;
    await until(() => faults.length > count, injected + '_fault_missing');
    const image = page.locator(`.running-item[data-run-id="${runs[0].runId}"] .screenshot-image:visible`);
    await until(() => image.count().then(value => value === 0), injected + '_frame_not_released');
    await until(() => image.count().then(value => value === 1), injected + '_recovery_missing');
    checks.push('actual ' + injected + ' failure releases its frame and a later current sample recovers');
  }
  const cancelStarted = Date.now();
  for (const run of runs) await cancel(run);
  const active = await json('/control/v1/execution/active');
  for (const run of runs) {
    const stopping = active.items.find(item => item.runId === run.runId && item.attemptId === run.attemptId);
    if (stopping) { assert.equal(stopping.cancellationRequested, true); assert.equal(stopping.canCancel, false); }
  }
  await until(() => page.locator('.running-item .screenshot-image').count().then(count => count === 0), 'canceled_previews_remain', 5000);
  const stoppedAt = requests.length; await delay(5500); assert.equal(requests.length, stoppedAt);
  await until(() => page.locator('.running-item').count().then(count => count === 0), 'canceled_runs_remain', 90000);
  calls.push({ route: 'cancel-to-safe-retirement', elapsed: Date.now() - cancelStarted });
  await delay(1000); const finished = requests.length; await delay(5500); assert.equal(requests.length, finished);
  checks.push('cancel removes both run surfaces and stops preview requests');
  assert.equal(errors.length, 0);
  assert.deepEqual(executionFixtureInputs(process.argv[1], executable), sources);
  await page.screenshot({ path: path.join(input.output, 'completed.png') });
  checks.push('production browser closes without unhandled errors and source bytes remain unchanged');
} catch (error) {
  failure = describeError(error);
  try { activeAtFailure = await json('/control/v1/execution/active'); }
  catch (error) { cleanupErrors.push({ stage: 'activeAtFailure', reason: describeError(error) }); }
  try { await page?.screenshot({ path: path.join(input.output, 'failure.png') }); }
  catch (error) { cleanupErrors.push({ stage: 'failureScreenshot', reason: describeError(error) }); }
} finally {
  for (const release of heldFrames.splice(0)) release();
  const cleanup = await finishFixtureRuns(starts, () => json('/control/v1/execution/active'), cancel,
    (check, reason) => until(check, reason, 12000), describeError);
  let ownerCleanupFailed = false;
  for (const marker of input.context.markers) {
    try { fs.writeFileSync(marker + '.main.release', 'release'); }
    catch (error) { ownerCleanupFailed = true; cleanupErrors.push({ stage: 'releaseMarker', reason: describeError(error) }); }
  }
  try { await browser?.close(); }
  catch (error) { ownerCleanupFailed = true; cleanupErrors.push({ stage: 'browserClose', reason: describeError(error) }); }
  const status = failure || cleanup.cleanupUnknown || ownerCleanupFailed ? 'FAIL' : 'PASS';
  fs.writeFileSync(path.join(input.output, 'result.json'), JSON.stringify({ status, failure, checks, frames,
    requests, grants: [...grants.values()], runs, sources, errors, calls, faults, observerFailures, httpFailures, admissions,
    activeAtFailure, cleanup, cleanupErrors,
    scope: 'Actual loopback Test Host and production browser with controlled native window and Android sources' }, null, 2));
  if (status === 'FAIL') process.exitCode = 1;
}
function hashBytes(bytes) { return crypto.createHash('sha256').update(bytes).digest('hex'); }
