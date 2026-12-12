'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const net = require('node:net');
const crypto = require('node:crypto');
const electron = require('electron');
const { app, BrowserWindow, shell, dialog, nativeTheme } = electron;
const args = process.argv.slice(2);
if (args.length !== 4 || args[0] !== '--output' || !path.isAbsolute(args[1]) || args[2] !== '--mode' ||
    !['desktop', 'browser', 'failed'].includes(args[3])) throw new Error('explicit_output_and_mode_required');
const output = path.resolve(args[1]);
fs.mkdirSync(output, { recursive: true });
process.prependListener('uncaughtException', error => fs.writeFileSync(path.join(output, 'uncaught.log'), String(error.stack)));
const runId = new Date().toISOString().replaceAll(/[-:.]/g, '');
const mode = args[3];
const theme = mode === 'desktop' ? 'light' : mode === 'failed' ? 'system' : 'dark';
const lightBackground = 'rgb(252, 252, 253)';
const darkBackground = 'rgb(19, 31, 51)';
const started = performance.now();
const source = path.resolve(__dirname, '../../apps/desktop');
const files = fs.readdirSync(source).filter(name => /\.(?:cjs|js|html|css)$/.test(name)).sort().map(name => ({
  path: name, sha256: crypto.createHash('sha256').update(fs.readFileSync(path.join(source, name))).digest('hex')
}));
const identity = { instanceId: crypto.randomUUID(), clientId: crypto.randomUUID(), sessionId: crypto.randomUUID() };
const key = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
const verificationKey = key.publicKey.export({ type: 'spki', format: 'der' }).toString('base64');
let locale = 'zh-CN'; let revision = 1; let currentMode = mode;
let rightClick, leftClick, doubleClick, nextAction = 0, peer, lastMenu;
const presentations = []; let dismissed = false;
let modeSaves = 0; let deniedSaves = false; let closePermits = 0;
let closeRecoveryPending = false;
const warnings = [], opened = [], cases = [];
const reclaimMetrics = [], credentialWarnings = [];
const browserClients = new Set(), nativeClients = new Set(), streams = new Set();
const pluginFixture = process.env.NEXUS_PLUGIN_TRAY_FIXTURE;
const editors = new Map();
const values = { autoStart: false, desktop: { mode, minimizeToTray: true, openOnStartup: false }, extensions: [] };
const pipeName = 'NexusDesktop-' + crypto.randomUUID().replaceAll('-', '');
const nonce = crypto.randomUUID().replaceAll('-', '');
const pipes = net.createServer(socket => {
  peer = socket; let pending = '';
  socket.on('data', data => {
    pending += data.toString('utf8'); let index;
    while ((index = pending.indexOf('\n')) >= 0) {
      const message = JSON.parse(pending.slice(0, index)); pending = pending.slice(index + 1);
      if (message.kind === 'hello') assert.equal(message.nonce, nonce);
      else if (message.kind === 'dismiss') dismissed = true;
      else if (message.kind === 'presented') presentations.push(message.surface);
      else if (message.kind === 'menu') {
        lastMenu = message; socket.write(JSON.stringify({ kind: 'menu', id: message.id, action: nextAction }) + '\n');
      }
    }
  });
});
const trayOn = electron.Tray.prototype.on;
electron.Tray.prototype.on = function(name, callback) {
  if (name === 'right-click') rightClick = callback;
  if (name === 'click') leftClick = callback;
  if (name === 'double-click') doubleClick = callback;
  return trayOn.call(this, name, callback);
};
shell.openExternal = async value => { opened.push(value); };
electron.Tray.prototype.displayBalloon = value => credentialWarnings.push(value.content);
dialog.showMessageBox = async options => { warnings.push(options.message); return { response: 0 }; };
function sign(value) {
  const payload = Buffer.from(JSON.stringify(value));
  return { format: 'nexus.desktop.proof', version: 1, algorithm: 'ES256', payloadBase64: payload.toString('base64'),
    signatureBase64: crypto.sign('sha256', payload, { key: key.privateKey, dsaEncoding: 'ieee-p1363' }).toString('base64') };
}
const page = `<!doctype html><html><head><meta charset="utf-8"></head><body><input id="draft"><input id="secret" type="password"><script>
window.acceptExit=true;window.exitStates=[];
nexusDesktopChannel.onExitState(state=>window.exitStates.push(state));
(async()=>{window.session=await nexusDesktopChannel.connect();
const id=crypto.randomUUID(), token=id.replaceAll('-','').repeat(2);
await nexusDesktopChannel.bindFrontend(id, token);
window.feed=new EventSource('/fixture/events');
const trayDraft=await nexusDesktopChannel.takeTrayDraft();
if (${JSON.stringify(!!pluginFixture)}) {
  const { mountCheckin }=await import('/fixture/tray.js');
  window.checkin=await mountCheckin(window.session.instanceId,trayDraft,window.feed,token);
} else document.querySelector('#draft').value=JSON.parse(trayDraft ?? '""');
nexusDesktopChannel.prepareReclaim(() => window.checkin ? window.checkin.capture(!!window.pendingSave) :
  window.pendingSave ? undefined : JSON.stringify(document.querySelector('#draft').value),
  () => {}, () => window.checkin?.hasCredentials() || Boolean(document.querySelector('#secret').value));
nexusDesktopChannel.prepareExit(async()=>{
if(!window.deferExit)return window.acceptExit?'ready':'pending-writes';
window.waitingForExit=true;
try{return await new Promise(resolve=>window.resolveExit=resolve);}finally{window.waitingForExit=false;}});
await nexusDesktopChannel.preparation({stage:'准备页面数据',done:2,total:5});window.ready=true;
if(HOLD_PREPARATION)await new Promise(resolve=>window.releaseStartup=resolve);await nexusDesktopChannel.presented();})();
</script></body></html>`;
let holdPage = mode === 'desktop';
let releaseLocale;
const localeReady = mode === 'desktop' ? new Promise(resolve => { releaseLocale = resolve; }) : Promise.resolve();
const server = http.createServer(async (request, response) => {
  try {
    const url = new URL(request.url, 'http://127.0.0.1');
    const chunks = [];
    for await (const chunk of request) chunks.push(chunk);
    const body = chunks.length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : null;
    let value;
    if (url.pathname === '/') {
      response.writeHead(200, { 'Content-Type': 'text/html', 'Cache-Control': 'no-store' });
      response.end(page.replace('HOLD_PREPARATION', String(holdPage))); holdPage = false; return;
    }
    if (pluginFixture && ['/fixture/tray.js', '/fixture/checkin.js'].includes(url.pathname)) {
      response.writeHead(200, { 'Content-Type': 'text/javascript' });
      response.end(fs.readFileSync(path.join(pluginFixture, path.basename(url.pathname)))); return;
    }
    if (pluginFixture && url.pathname === '/fixture/checkin-editor') {
      assert(browserClients.has(body.clientId));
      const editor = crypto.randomUUID();
      editors.set(body.clientId, editor);
      response.end(editor); return;
    }
    if (url.pathname.endsWith('/desktop/session')) {
      value = sign({ format: 'nexus.desktop.session', version: 1,
        ...identity, correlationId: url.searchParams.get('correlationId'), capabilities: ['close.request', 'file.select', 'folder.select', 'external.open'] });
    }
    else if (url.pathname.endsWith('/desktop/maintenance')) { response.writeHead(204); response.end(); return; }
    else if (url.pathname.endsWith('/desktop/login')) value = sign({ ...body, type: 'offers', offers: [] });
    else if (url.pathname === '/fixture/events') {
      streams.add(response);
      response.on('close', () => streams.delete(response));
      response.writeHead(200, { 'Content-Type': 'text/event-stream' }); response.write(': connected\n\n'); return;
    }
    else if (url.pathname.endsWith('/desktop/frontend/bind')) {
      browserClients.add(request.headers['x-nexus-frontend-client']); nativeClients.add(body.frontendClientId);
      value = sign(body);
    }
    else if (url.pathname.endsWith('/desktop/frontend/retire')) {
      nativeClients.delete(body.frontendClientId); value = sign(body);
    }
    else if (url.pathname.endsWith('/extensions/clients/retire')) {
      editors.delete(request.headers['x-nexus-frontend-client']);
      browserClients.delete(request.headers['x-nexus-frontend-client']); response.writeHead(204); response.end(); return;
    }
    else if (url.pathname.endsWith('/desktop/mode')) { currentMode = body.mode; value = sign(body); }
    else if (url.pathname.endsWith('/desktop/authorize')) {
      if (['file.select', 'folder.select'].includes(body.type)) value = sign({ ...body, type: 'reply', isApproved: true });
      else if (closeRecoveryPending) {
        value = sign({ ...body, type: 'close.rejected', isApproved: false, code: 'recovery_pending' });
        response.writeHead(409, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
        response.end(JSON.stringify(value)); return;
      }
      else {
        closePermits++;
        value = sign({ ...body, type: 'close.permit', isApproved: true, permitId: crypto.randomUUID(),
          expiresAt: new Date(Date.now() + 30000).toISOString() });
      }
    } else if (url.pathname.endsWith('/settings/interface')) {
      await localeReady; value = { values: { locale } };
    }
    else if (url.pathname.endsWith('/settings')) {
      if (request.method === 'POST') {
        if (deniedSaves) { response.writeHead(409); response.end('{}'); return; }
        assert.equal(body.expectedRevision, revision);
        values.desktop = body.values.desktop; revision++; modeSaves++;
      }
      value = { saved: { revision, values } };
    } else { response.writeHead(404); response.end(); return; }
    response.writeHead(200, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' }); response.end(JSON.stringify(value));
  } catch { response.writeHead(500); response.end(); }
});
function receipt(status, error) {
  const unchanged = files.every(file => crypto.createHash('sha256').update(fs.readFileSync(path.join(source, file.path))).digest('hex') === file.sha256);
  if (!unchanged) status = 'FAIL';
  fs.writeFileSync(path.join(output, 'receipt-' + runId + '.json'), JSON.stringify({ status,
    scope: 'Actual pinned Electron main, Tray, BrowserWindow, startup view and IPC; controlled signed HTTP, startup pipe and native-menu selection, not integrated Host',
    initialMode: mode, command: process.argv, electronVersion: process.versions.electron, processId: process.pid,
    runtimeSha256: crypto.createHash('sha256').update(fs.readFileSync(process.execPath)).digest('hex'),
    files, sourceUnchanged: unchanged, fixtureSha256: crypto.createHash('sha256').update(fs.readFileSync(__filename)).digest('hex'),
    cases, modeSaves, currentMode, closePermits, opened, warnings, reclaimMetrics, credentialWarnings,
    elapsedMilliseconds: performance.now() - started,
    processMetrics: app.isReady() ? app.getAppMetrics() : [], error: error?.stack }, null, 2) + '\n');
}
async function waitFor(condition) {
  const until = performance.now() + 15000;
  while (!await condition()) {
    if (performance.now() >= until) throw new Error('desktop_fixture_timeout');
    await new Promise(resolve => setTimeout(resolve, 25));
  }
}
async function renderer() {
  await waitFor(async () => BrowserWindow.getAllWindows().length === 1 &&
    await BrowserWindow.getAllWindows()[0].webContents.executeJavaScript('window.ready === true'));
  return BrowserWindow.getAllWindows()[0];
}
async function click(action) { nextAction = action; await rightClick(); }

let accelerateTray = false;
const trayReclaim = require(path.join(source, 'tray-reclaim.cjs'));
assert.equal(trayReclaim.TRAY_RECLAIM_MS, 300_000);
const createReclaim = trayReclaim.createTrayReclaim;
trayReclaim.createTrayReclaim = release => createReclaim(release,
  (callback, delay) => setTimeout(callback, accelerateTray && delay === trayReclaim.TRAY_RECLAIM_MS ? 400 : delay), clearTimeout);

async function editPluginTask(window) {
  const execute = script => window.webContents.executeJavaScript(script);
  await waitFor(() => execute("!!document.querySelector('nexus-icon-button[data-action=edit]')"));
  await execute("document.querySelector('nexus-icon-button[data-action=edit]').click()");
  await waitFor(() => execute("!!document.querySelector('.checkin-editor .checkin-note')"));
  return execute(`(() => {
    const change = (selector, value) => {
      const field = document.querySelector(selector);
      field.value = value;
      field.dispatchEvent(new CustomEvent('nexus-change', { detail: { value } }));
    };
    change('.checkin-main-fields nexus-text-input', 'Tray check-in');
    change('.checkin-note', 'Tray note');
    change('.checkin-main-fields nexus-switch-setting', false);
    const schedule = document.querySelector('nexus-schedule-card');
    schedule.expanded = true;
    schedule.dispatchEvent(new CustomEvent('nexus-toggle', { detail: { expanded: true } }));
    schedule.dispatchEvent(new CustomEvent('nexus-schedule-change',
      { detail: { weekdays: [2,3], time: '13:45', enabled: false } }));
    document.querySelector('.checkin-game-entry').click();
    change('.checkin-credential nexus-text-input', 'synthetic-plugin-cookie');
    return checkin.session();
  })()`);
}

async function checkPluginTask(window, oldEditor) {
  const execute = script => window.webContents.executeJavaScript(script);
  await waitFor(() => execute("!!document.querySelector('.checkin-editor .editor-breadcrumb') && checkin.count() === 2"));
  const restored = await execute(`(() => {
    const schedule = document.querySelector('nexus-schedule-card');
    return { name: document.querySelector('.checkin-main-fields nexus-text-input').value,
      remark: document.querySelector('.checkin-note').value,
      enabled: document.querySelector('.checkin-main-fields nexus-switch-setting').value,
      schedule: [schedule.time, schedule.weekdays, schedule.enabled, schedule.expanded],
      credential: document.querySelector('.checkin-credential nexus-text-input').value };
  })()`);
  assert.deepEqual(restored, { name: 'Tray check-in', remark: 'Tray note', enabled: false,
    schedule: ['13:45', [2, 3], false, true], credential: '' });
  assert.notEqual(await execute('checkin.session()'), oldEditor);
  assert.equal(editors.size, 1);
  cases.push('checkin-frontend-reopens-a-clean-editor-after-tray-reclaim');
}

async function reclaimWindow(window) {
  accelerateTray = true;
  const record = (stage, renderer) => reclaimMetrics.push({ stage, renderer, at: performance.now(), epochMs: Date.now(),
    browserClients: browserClients.size, nativeClients: nativeClients.size, streams: streams.size, processes: app.getAppMetrics() });
  const rendererPid = window.webContents.getOSProcessId();
  await window.webContents.executeJavaScript(`document.querySelector('#draft').value='ordinary-draft';
    document.querySelector('#secret').value=${JSON.stringify(pluginFixture ? '' : 'synthetic-secret')}; window.pendingSave=true;`);
  const oldEditor = pluginFixture ? await editPluginTask(window) : undefined;
  record('visible', rendererPid);
  window.minimize();
  await new Promise(resolve => setTimeout(resolve, 500));
  assert.equal(window.isDestroyed(), false);
  window.restore();
  cases.push('taskbar-minimize-never-schedules-tray-reclamation');
  window.close();
  await waitFor(() => credentialWarnings.length !== 0);
  assert.match(credentialWarnings.at(-1), /5 分钟|5 minutes/);
  record('hidden', rendererPid);
  await new Promise(resolve => setTimeout(resolve, 650));
  assert.equal(window.isDestroyed(), false);
  await window.webContents.executeJavaScript('window.pendingSave=false; nexusDesktopChannel.reclaimChanged()');
  await waitFor(() => window.isDestroyed());
  const exited = () => {
    try { process.kill(rendererPid, 0); return false; }
    catch (error) { if (error.code === 'ESRCH') return true; throw error; }
  };
  await waitFor(exited);
  await waitFor(() => browserClients.size === 0 && nativeClients.size === 0 && streams.size === 0 && editors.size === 0);
  record('released', rendererPid);
  await doubleClick();
  const rebuilt = await renderer();
  await waitFor(() => browserClients.size === 1 && nativeClients.size === 1 && streams.size === 1);
  assert.notEqual(rebuilt.webContents.getOSProcessId(), rendererPid);
  assert.equal(await rebuilt.webContents.executeJavaScript("document.querySelector('#draft').value"), 'ordinary-draft');
  assert.equal(await rebuilt.webContents.executeJavaScript("document.querySelector('#secret').value"), '');
  assert.equal(await rebuilt.webContents.executeJavaScript('nexusDesktopChannel.takeTrayDraft()'), undefined);
  if (pluginFixture) await checkPluginTask(rebuilt, oldEditor);
  record('rebuilt', rebuilt.webContents.getOSProcessId());
  cases.push('tray-waits-for-save-retires-renderer-and-restores-only-ordinary-draft');
  accelerateTray = false;
  return rebuilt;
}

async function run() {
  await new Promise(resolve => pipes.listen('\\\\.\\pipe\\' + pipeName, resolve));
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const address = 'http://127.0.0.1:' + server.address().port + '/';
  const profile = path.join(output, 'profile');
  for (const name of ['', 'session', 'dumps']) fs.mkdirSync(path.join(profile, name), { recursive: true });
  nativeTheme.themeSource = mode === 'failed' ? 'light' : 'dark';
  process.argv.push('--nexus-bootstrap=' + Buffer.from(JSON.stringify({ startupPipe: pipeName, nonce, locale, theme,
    instanceId: identity.instanceId, verificationKey, profilePath: profile, visible: mode !== 'browser',
    route: '/', minimizeToTray: true, mode: mode === 'failed' ? 'desktop' : mode })).toString('base64'));
  require(path.join(source, 'main.cjs'));
  await app.whenReady(); await waitFor(() => peer && rightClick);
  let progressWindow;
  if (mode !== 'browser') {
    await waitFor(() => BrowserWindow.getAllWindows().length === 1 && BrowserWindow.getAllWindows()[0].isVisible());
    progressWindow = BrowserWindow.getAllWindows()[0];
    assert.equal(progressWindow.contentView.children.length, 1);
    const view = progressWindow.contentView.children[0].webContents;
    assert.equal(new URL(view.getURL()).searchParams.get('theme'), theme);
    assert.equal(await view.executeJavaScript('getComputedStyle(document.documentElement).backgroundColor'), lightBackground);
    assert.equal(await view.executeJavaScript('getComputedStyle(document.querySelector("main")).backgroundColor'), lightBackground);
    cases.push(theme === 'light' ? 'saved-light-theme-overrides-system-dark-before-presentation' : 'system-light-theme-before-presentation');
    progressWindow.close(); assert.equal(progressWindow.isVisible(), false);
    cases.push('early-progress-window-close-hides-without-cancelling');
  } else {
    assert.equal(BrowserWindow.getAllWindows().length, 0);
    cases.push('browser-startup-has-no-renderer');
  }
  await click(0); assert.equal(lastMenu.busy, true);
  cases.push('startup-menu-disables-unavailable-actions');
  if (mode === 'failed') {
    peer.write(JSON.stringify({ kind: 'failed', reason: 'fixture_admission_rejected', errorCode: 7 }) + '\n');
    const view = progressWindow.contentView.children[0].webContents;
    await waitFor(() => view.executeJavaScript('document.querySelector("#actions").hidden === false'));
    assert.equal(await view.executeJavaScript('getComputedStyle(document.querySelector("main")).backgroundColor'), lightBackground);
    nativeTheme.themeSource = 'dark';
    await waitFor(async () =>
      await view.executeJavaScript('getComputedStyle(document.querySelector("main")).backgroundColor') === darkBackground);
    cases.push('failure-diagnostics-follow-system-theme-changes');
    assert.equal(await view.executeJavaScript('document.querySelector("#diagnostic").textContent'), 'fixture_admission_rejected\n7');
    peer.write(JSON.stringify({ kind: 'stage', stage: 1, total: 12, elapsedMilliseconds: 10 }) + '\n');
    await leftClick();
    assert.equal(progressWindow.isVisible(), true);
    await click(0); assert.equal(lastMenu.busy, false);
    await view.executeJavaScript('document.querySelector("#exit").click()');
    await waitFor(() => dismissed);
    cases.push('failed-startup-remains-readable-and-exits-only-on-request');
    receipt('PASS'); server.close(); pipes.close(); app.exit(0); return;
  }
  peer.write(JSON.stringify({ kind: 'stage', stage: 11, total: 12, elapsedMilliseconds: 9000 }) + '\n');
  peer.write(JSON.stringify({ kind: 'ready', config: { address, mode, route: '/', minimizeToTray: true } }) + '\n');
  peer.write(JSON.stringify({ kind: mode === 'desktop' ? 'present' : 'complete' }) + '\n');
  if (mode === 'desktop') {
    const preparingWindow = await renderer();
    const connected = await preparingWindow.webContents.executeJavaScript('window.session');
    for (const name of ['instanceId', 'clientId', 'sessionId']) assert.equal(connected[name], identity[name]);
    cases.push('initial-document-connects-to-the-signed-host-session');
    const view = preparingWindow.contentView.children[0].webContents;
    await waitFor(() => view.executeJavaScript('document.querySelector("#stage").textContent.includes("2/5")'));
    assert.equal(presentations.includes('console'), false);
    assert.equal(preparingWindow.isVisible(), false);
    // The startup clock pauses while hidden. Recall through the tray before checking elapsed time.
    await leftClick();
    await waitFor(() => view.executeJavaScript('!document.hidden'));
    const elapsed = () => view.executeJavaScript('Number(document.querySelector("#elapsed").textContent.match(/\\d+/)?.[0] || 0)');
    await waitFor(async () => await elapsed() >= 10);
    const before = await elapsed();
    for (let done = 3; done <= 5; done++) {
      await preparingWindow.webContents.executeJavaScript(`nexusDesktopChannel.preparation({stage:'准备页面数据',done:${done},total:5})`);
      await new Promise(resolve => setTimeout(resolve, 300));
      assert.ok(await elapsed() >= before);
    }
    await waitFor(async () => await elapsed() > before);
    cases.push('startup-elapsed-keeps-advancing-through-repeated-preparation-updates');
    preparingWindow.close();
    assert.equal(preparingWindow.isVisible(), false);
    await preparingWindow.webContents.executeJavaScript('window.releaseStartup()');
    cases.push('frontend-preparation-updates-overlay-and-waits-for-first-usable-render');
  }
  await waitFor(() => presentations.includes(mode === 'desktop' ? 'console' : 'tray'));
  if (mode === 'desktop') {
    assert.equal(progressWindow.contentView.children.length, 0);
    await click(3);
    assert.equal(lastMenu.busy, true);
    assert.equal(closePermits, 0);
    cases.push('console-presents-before-host-ready-with-tray-actions-blocked');
    peer.write(JSON.stringify({ kind: 'complete' }) + '\n');
    releaseLocale(); cases.push('console-presentation-does-not-wait-for-tray-locale');
    await waitFor(async () => { await click(0); return !lastMenu.busy; });
  }
  await click(0); assert.equal(lastMenu.busy, false);
  if (mode === 'desktop') {
    const currentWindow = await renderer();
    assert.equal(currentWindow.isVisible(), false);
    assert.equal(currentWindow.contentView.children.length, 0);
    cases.push('ready-console-keeps-user-hidden-intent-and-releases-startup-view');
    await leftClick();
  } else {
    await leftClick(); assert.deepEqual(opened, [address]);
    await click(1); assert.equal(currentMode, 'desktop');
  }
  let window = await renderer();
  assert.equal(window.isVisible(), true);
  if (mode === 'desktop') {
    const scope = crypto.randomUUID(), folder = path.join(output, 'profile');
    const initialDirectories = [];
    const original = dialog.showOpenDialog;
    try {
      dialog.showOpenDialog = async (parent, options) => {
        assert.equal(parent, window); initialDirectories.push(options.defaultPath);
        return { canceled: false, filePaths: [options.properties.includes('openFile') ? path.join(folder, 'selected.txt') : folder] };
      };
      await window.webContents.executeJavaScript(`nexusDesktopChannel.chooseFile(${JSON.stringify(scope)})`);
      await window.webContents.executeJavaScript(`nexusDesktopChannel.chooseFolder(${JSON.stringify(scope)})`);
      await window.webContents.executeJavaScript(`nexusDesktopChannel.releasePathPicker(${JSON.stringify(scope)})`);
      await window.webContents.executeJavaScript(`nexusDesktopChannel.chooseFile(${JSON.stringify(crypto.randomUUID())})`);
      assert.deepEqual(initialDirectories, [app.getPath('documents'), folder, app.getPath('documents')]);
      cases.push('signed-file-and-folder-actions-share-only-the-open-editor-directory');
    } finally { dialog.showOpenDialog = original; }
  }
  await leftClick(); await waitFor(() => window.isVisible());
  await window.webContents.executeJavaScript('document.querySelector("input").value="ordinary-draft"');
  window.close(); assert.equal(window.isVisible(), false);
  await leftClick(); await waitFor(() => window.isVisible());
  assert.equal(await window.webContents.executeJavaScript('document.querySelector("input").value'), 'ordinary-draft');
  cases.push('actual-hide-show-retains-document-and-draft');
  if (mode === 'desktop') window = await reclaimWindow(window);
  await window.webContents.executeJavaScript('window.acceptExit=false');
  await click(2);
  assert.equal(await window.webContents.executeJavaScript('document.querySelector("input").value'), 'ordinary-draft');
  const savesBefore = modeSaves;
  await click(1); assert.equal(modeSaves, savesBefore); assert.equal(BrowserWindow.getAllWindows().length, 1);
  await window.webContents.executeJavaScript('window.acceptExit=true');
  cases.push('renderer-refusal-prevents-reload-and-mode-save');
  await click(2); window = await renderer();
  assert.equal(await window.webContents.executeJavaScript('document.querySelector("input").value'), '');
  cases.push('actual-reload-after-renderer-preparation');
  deniedSaves = true; await click(1);
  assert.equal(BrowserWindow.getAllWindows().length, 1); assert.equal(currentMode, 'desktop');
  deniedSaves = false;
  await click(1); await waitFor(() => BrowserWindow.getAllWindows().length === 0);
  assert.equal(currentMode, 'browser'); await click(0); assert.equal(lastMenu.browser, true);
  await leftClick(); assert.equal(opened.at(-1), address);
  await click(1); window = await renderer(); assert.equal(currentMode, 'desktop');
  cases.push('successful-mode-save-releases-and-recreates-real-window');
  locale = 'en-US';
  await window.webContents.executeJavaScript('nexusDesktopChannel.setLocale("en-US")');
  await click(0); assert.equal(lastMenu.locale, 'en-US');
  cases.push('existing-renderer-updates-native-menu-language');
  await window.webContents.executeJavaScript('window.deferExit=true');
  window.close(); assert.equal(window.isVisible(), false);
  const warningCount = warnings.length;
  const waitingClose = click(3);
  await waitFor(() => window.webContents.executeJavaScript('window.waitingForExit === true'));
  await leftClick(); assert.equal(window.isVisible(), true);
  await click(0); assert.equal(lastMenu.busy, true);
  cases.push('pending-exit-keeps-real-window-activation-and-native-menu-channel-available');
  window.close();
  await new Promise(resolve => setTimeout(resolve, 11000)); await waitingClose;
  assert.equal(warnings.length, warningCount); assert.equal(closePermits, 0);
  assert.equal(window.isDestroyed(), false); assert.equal(window.isVisible(), true);
  assert.equal(await window.webContents.executeJavaScript('window.exitStates.at(-1).code'), 'desktop_draft_preparation_timeout');
  await window.webContents.executeJavaScript('window.resolveExit("ready");window.deferExit=false');
  cases.push('unresponsive-hidden-renderer-times-out-restores-interaction-and-ignores-late-readiness');
  await window.webContents.executeJavaScript('window.acceptExit=false'); await click(3);
  assert.equal(closePermits, 0); assert.equal(window.isDestroyed(), false);
  assert.equal(warnings.length, warningCount);
  await click(0); assert.equal(lastMenu.busy, false);
  await window.webContents.executeJavaScript('window.acceptExit=true;document.querySelector("input").value="retained-draft"');
  closeRecoveryPending = true; await click(3); closeRecoveryPending = false;
  assert.equal(closePermits, 0); assert.equal(window.isDestroyed(), false);
  assert.equal(await window.webContents.executeJavaScript('window.exitStates.at(-1).code'), 'recovery_pending');
  assert.equal(await window.webContents.executeJavaScript('document.querySelector("input").value'), 'retained-draft');
  cases.push('signed-recovery-rejection-releases-native-exit-and-retains-the-renderer-draft');
  window.close(); assert.equal(window.isVisible(), false);
  cases.push('real-writes-refuse-exit-with-status-and-hidden-drafts-do-not-require-confirmation');
  const closed = new Promise(resolve => window.once('closed', () => {
    assert.equal(closePermits, 1);
    cases.push('signed-close-permit-destroys-real-window-and-quits');
    receipt('PASS'); server.close(); pipes.close(); resolve();
  }));
  const quitting = click(3);
  await closed;
  await quitting;
}
void run().catch(error => {
  receipt('FAIL', error); console.error(error); server.close(); app.exit(1);
});
