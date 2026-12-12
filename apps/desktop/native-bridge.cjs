'use strict';
const { describeFailure, recordFailure } = require('./diagnostics.cjs');
const { app, ipcMain, dialog, shell } = require('electron');
const crypto = require('node:crypto');
const path = require('node:path/win32');
const { readProof, readSession, readClosePermit, readCloseRejection, readFrontend, readMode, responseText } = require('./proof-reader.cjs');
const { installLoginBridge } = require('./native-login.cjs');

function installNativeBridge(window, config, authorizedQuit, setLocale, exitChanged, tray) {
  let session;
  let generation = 0;
  let preparing;
  let closing;
  let closeAuthorization;
  let busy = false;
  let lastMaintenanceFailure;
  let timer;
  let ended = false;
  let connecting;
  let frontend;
  let login;
  let trayDraft;
  const pickers = new Map();
  const stopping = new AbortController();
  function releaseAction() {
    busy = false;
    tray?.changed?.();
  }
  function publishExit(stage, code) {
    if (ended) return;
    const state = { stage, ...(code ? { code } : {}) };
    if (window && !window.isDestroyed()) window.webContents.send('desktop.exit-state', state);
    exitChanged(state);
  }
  function validateSender(event) {
    if (!window || window.isDestroyed() || event.sender !== window.webContents || event.senderFrame !== window.webContents.mainFrame ||
        event.senderFrame.url.split('#')[0] !== new URL('/', config.address).href) throw new Error('desktop_source_denied');
  }
  function invalidate() {
    frontend?.invalidate();
    login?.invalidate();
    pickers.clear();
    generation++; session = undefined;
    preparing?.reject(new Error('desktop_document_changed'));
    closeAuthorization?.abort(new Error('desktop_document_changed'));
  }
  const publishWindowState = () => {
    if (window && !window.isDestroyed()) window.webContents.send('desktop.window-state', { maximized: window.isMaximized() });
  };
  function attachWindow(value) {
    window = value;
    if (!value) return;
    value.webContents.on('did-start-navigation', (_event, _url, inPlace, mainFrame) => { if (mainFrame && !inPlace) invalidate(); });
    value.webContents.on('render-process-gone', invalidate);
    value.on('maximize', publishWindowState);
    value.on('unmaximize', publishWindowState);
    value.on('closed', () => { if (window === value) { invalidate(); window = undefined; } });
  }
  attachWindow(window);
  async function connect() {
    const current = generation;
    const challenge = crypto.randomUUID();
    const response = await fetch(new URL('control/v1/desktop/session?correlationId=' + challenge, config.address), { signal: AbortSignal.timeout(5000) });
    const value = readSession(await responseText(response, false), config.verificationKey, config.instanceId, challenge);
    if (current !== generation) throw new Error('desktop_document_changed');
    session = value;
    return value;
  }
  async function connectWhenReady() {
    if (session) return session;
    if (connecting?.generation === generation) return await connecting.work;
    const current = { generation };
    connecting = current;
    current.work = (async () => {
      const until = performance.now() + 30000;
      while (!ended && current.generation === generation) {
        try { return await connect(); }
        catch { if (performance.now() >= until) throw new Error('desktop_host_startup_unavailable'); await new Promise(resolve => setTimeout(resolve, 100)); }
      }
      throw new Error(ended ? 'desktop_window_ended' : 'desktop_document_changed');
    })().finally(() => { if (connecting === current) connecting = undefined; });
    return await current.work;
  }
  async function prepareRenderer(reason) {
    if (!window) return;
    if (preparing || window.isDestroyed() || window.webContents.isCrashed()) throw new Error('desktop_draft_preparation_unavailable');
    const token = crypto.randomUUID(), current = generation, target = window;
    return await new Promise((resolve, reject) => {
      let timeout;
      const preparation = {
        token,
        reason,
        resolve: (readiness, draft) => {
          if (preparing !== preparation) return;
          clearTimeout(timeout); preparing = undefined;
          if (current !== generation) reject(new Error('desktop_document_changed'));
          else if (readiness === 'ready') resolve({ draft, token });
          else reject(new Error('desktop_writes_pending'));
        },
        reject: error => {
          if (preparing !== preparation) return;
          clearTimeout(timeout); preparing = undefined; reject(error);
          if (!target.isDestroyed()) {
            try { target.webContents.send('desktop.cancel-exit', token); }
            catch { console.error('desktop_exit_cancel_unavailable'); }
          }
        }
      };
      preparing = preparation;
      timeout = setTimeout(() => preparation.reject(new Error('desktop_draft_preparation_timeout')), 10000);
      try { target.webContents.send('desktop.prepare-exit', token, reason); }
      catch { preparation.reject(new Error('desktop_draft_preparation_unavailable')); }
    });
  }
  function requestIdentity(correlationId) {
    if (!session) throw new Error('desktop_session_required');
    return { format: 'nexus.desktop.channel', version: 1, instanceId: session.instanceId,
      clientId: session.clientId, sessionId: session.sessionId, correlationId };
  }
  async function consumePermit(text, request, preparedGeneration) {
    const current = preparedGeneration ?? generation;
    const permit = readClosePermit(text, config.verificationKey, request, Date.now());
    if (preparedGeneration === undefined) await prepareRenderer('maintenance');
    if (current !== generation || Date.parse(permit.expiresAt) <= Date.now()) throw new Error('desktop_close_expired');
    await authorizedQuit();
  }
  function requestClose() {
    if (!closing) closing = authorizeClose().finally(() => { closing = undefined; });
    return closing;
  }
  async function authorizeClose() {
    if (busy) throw new Error('desktop_action_busy');
    busy = true;
    let failure;
    try {
      publishExit('preparing');
      const current = generation;
      await prepareRenderer('close');
      publishExit('authorizing');
      await connect();
      if (current !== generation) throw new Error('desktop_document_changed');
      closeAuthorization = new AbortController();
      const request = { ...requestIdentity(crypto.randomUUID()), type: 'close.request' };
      const response = await fetch(new URL('control/v1/desktop/authorize', config.address), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request),
        signal: AbortSignal.any([stopping.signal, closeAuthorization.signal, AbortSignal.timeout(30000)]) });
      if (response.status === 409)
        throw new Error(readCloseRejection(await responseText(response, true), config.verificationKey, request));
      await consumePermit(await responseText(response, false), request, current);
    } catch (error) {
      failure = error.name === 'TimeoutError' ? 'desktop_close_pending' : error.message;
      throw error;
    } finally {
      closeAuthorization = undefined;
      releaseAction();
      publishExit('idle', failure);
    }
  }
  async function pollMaintenance() {
    if (ended) return;
    let acquired = false; let stage = 'connect'; let correlationId;
    try {
      if (!busy) {
        if (!session) await connectWhenReady();
        const current = generation;
        const request = requestIdentity(crypto.randomUUID());
        correlationId = request.correlationId; stage = 'poll';
        const query = new URLSearchParams({ sessionId: request.sessionId, correlationId: request.correlationId });
        const response = await fetch(new URL('control/v1/desktop/maintenance?' + query, config.address), {
          signal: AbortSignal.any([stopping.signal, AbortSignal.timeout(30000)]) });
        if (current !== generation) { await response.body?.cancel(); return; }
        if (response.status === 204) await response.body?.cancel();
        else {
          stage = 'verify';
          const text = await responseText(response, false);
          const permit = readClosePermit(text, config.verificationKey, request, Date.now());
          while (busy && !ended && Date.parse(permit.expiresAt) > Date.now())
            await new Promise(resolve => setTimeout(resolve, 50));
          if (ended || current !== generation) throw new Error('desktop_document_changed');
          busy = true; acquired = true;
          stage = 'consume';
          await consumePermit(text, request);
        }
        lastMaintenanceFailure = undefined;
      }
    } catch (error) {
      if (!ended && error?.message !== 'desktop_document_changed') {
        const { type, reason } = describeFailure(error);
        const failure = `${stage}/${type}/${reason}`;
        if (failure !== lastMaintenanceFailure) recordFailure('desktop-maintenance', stage, error, correlationId);
        lastMaintenanceFailure = failure;
      }
    }
    finally {
      if (acquired) releaseAction();
      // lint-allow: PERF_NO_FRONTEND_POLLING - desktop maintenance permits are pulled serially until bridge shutdown aborts the request and timer
      if (!ended) timer = setTimeout(pollMaintenance, 2000);
    }
  }
  frontend = installFrontendBridge(config, validateSender, connectWhenReady, () => generation);
  login = installLoginBridge(config, () => window, connectWhenReady, () => generation, tray?.changed);
  ipcMain.handle('desktop.reclaim-changed', event => {
    validateSender(event);
    tray?.changed?.();
  });
  ipcMain.handle('desktop.connect', async event => {
    validateSender(event);
    return { ...await connectWhenReady(), route: config.route };
  });
  ipcMain.handle('desktop.tray-draft', event => {
    validateSender(event);
    const draft = trayDraft;
    trayDraft = undefined;
    return draft;
  });
  ipcMain.handle('desktop.tray-credentials', event => {
    validateSender(event);
    if (!window.isVisible()) tray?.warn();
  });
  ipcMain.handle('desktop.prepared', (event, token, readiness, draft) => {
    validateSender(event);
    if (!['ready', 'pending-writes'].includes(readiness)) throw new Error('desktop_preparation_mismatch');
    if (preparing?.token !== token) return false;
    if (draft !== undefined && (preparing.reason !== 'reclaim' || readiness !== 'ready' ||
        typeof draft !== 'string' || Buffer.byteLength(draft) > 4 * 1024 * 1024))
      throw new Error('desktop_draft_invalid');
    preparing.resolve(readiness, draft);
    return true;
  });
  ipcMain.handle('desktop.locale', (event, locale) => {
    validateSender(event);
    if (locale !== 'zh-CN' && locale !== 'en-US') throw new Error('desktop_locale_invalid');
    setLocale(locale);
  });
  ipcMain.handle('desktop.theme', (event, theme) => {
    validateSender(event);
    if (!['dark', 'light', 'system'].includes(theme)) throw new Error('desktop_theme_invalid');
    config.theme = theme;
  });
  ipcMain.handle('desktop.action', async (event, input) => {
    validateSender(event);
    const pickerAction = ['file.select', 'folder.select', 'picker.release'].includes(input?.type);
    if (!session || !input || Object.keys(input).some(key => !['type', 'url', 'sessionId', 'pickerId'].includes(key)) ||
        input.sessionId !== session.sessionId || input.url !== undefined && input.type !== 'external.open' ||
        (pickerAction ? typeof input.pickerId !== 'string' || !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(input.pickerId) : input.pickerId !== undefined))
      throw new Error('desktop_request_rejected');
    if (input.type === 'picker.release') { pickers.delete(input.pickerId); return; }
    if (input.type === 'window.state') return { maximized: window.isMaximized() };
    if (input.type === 'window.minimize') { window.minimize(); return; }
    if (input.type === 'window.maximize') {
      if (window.isMaximized()) window.unmaximize(); else window.maximize();
      return;
    }
    if (input.type === 'window.close') { window.close(); return; }
    if (input.type === 'close.request') return await requestClose();
    if (input.type === 'hide') { if (tray) tray.hide(window); else window.hide(); return; }
    if (input.type === 'show') { window.show(); return; }
    if (busy || !['file.select', 'folder.select', 'external.open'].includes(input.type)) throw new Error('desktop_action_unavailable');
    busy = true;
    const current = generation;
    try {
      const picker = pickerAction ? pickers.get(input.pickerId) || {} : undefined;
      if (picker) pickers.set(input.pickerId, picker);
      const request = { ...requestIdentity(crypto.randomUUID()), type: input.type, ...(input.url === undefined ? {} : { url: input.url }) };
      const response = await fetch(new URL('control/v1/desktop/authorize', config.address), { method: 'POST',
        headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request), signal: AbortSignal.timeout(5000) });
      const reply = readProof(await responseText(response, false), config.verificationKey, 'nexus.desktop.channel');
      validateSender(event);
      if (current !== generation || ['instanceId', 'clientId', 'sessionId', 'correlationId'].some(key => reply[key] !== request[key]))
        throw new Error('desktop_reply_mismatch');
      if (input.type === 'external.open') {
        const url = new URL(input.url);
        if (url.protocol !== 'https:' || url.username || url.password) throw new Error('desktop_url_denied');
        await shell.openExternal(url.href);
        return { opened: true };
      }
      if (pickers.get(input.pickerId) !== picker) return { canceled: true, paths: [] };
      const file = input.type === 'file.select';
      const result = await dialog.showOpenDialog(window, {
        properties: [file ? 'openFile' : 'openDirectory'], defaultPath: picker.directory || app.getPath('documents')
      });
      if (current !== generation || pickers.get(input.pickerId) !== picker) return { canceled: true, paths: [] };
      validateSender(event);
      if (!result.canceled && result.filePaths.length) picker.directory = file ? path.dirname(result.filePaths[0]) : result.filePaths[0];
      return { canceled: result.canceled, paths: result.canceled ? [] : result.filePaths };
    } finally { releaseAction(); }
  });
  async function dispose() {
    frontend.dispose();
    ended = true; stopping.abort(); clearTimeout(timer); invalidate();
    for (const name of ['desktop.connect', 'desktop.prepared', 'desktop.action', 'desktop.locale', 'desktop.theme',
      'desktop.tray-draft', 'desktop.tray-credentials', 'desktop.reclaim-changed']) ipcMain.removeHandler(name);
    await login.dispose();
  }
  async function changeWindow(change) {
    if (busy) throw new Error('desktop_action_busy');
    busy = true;
    let failure;
    try { publishExit('preparing'); await prepareRenderer('close'); return await change(); }
    catch (error) { failure = error.message; throw error; }
    finally { releaseAction(); publishExit('idle', failure); }
  }
  async function reclaim(current, release) {
    if (busy || preparing || login.hasPending()) return false;
    const target = window;
    const document = generation;
    busy = true;
    try {
      const prepared = await prepareRenderer('reclaim');
      if (!current() || document !== generation || login.hasPending()) {
        if (document === generation && !target.isDestroyed()) target.webContents.send('desktop.cancel-exit', prepared.token);
        return false;
      }
      trayDraft = prepared.draft;
      release();
      return true;
    } catch (error) {
      if (!['desktop_writes_pending', 'desktop_document_changed', 'desktop_draft_preparation_timeout',
        'desktop_draft_preparation_unavailable'].includes(error.message)) recordFailure('desktop-tray', 'reclaim', error);
      return false;
    } finally { busy = false; }
  }
  async function publishMode(mode) {
    if (!['desktop', 'browser'].includes(mode)) throw new Error('desktop_mode_invalid');
    await connectWhenReady();
    const request = { ...requestIdentity(crypto.randomUUID()), format: 'nexus.desktop.mode', mode };
    const response = await fetch(new URL('control/v1/desktop/mode', config.address), { method: 'POST',
      headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request), signal: AbortSignal.timeout(5000) });
    readMode(await responseText(response, false), config.verificationKey, request);
  }
  return Object.freeze({ requestClose, changeWindow, publishMode, attachWindow, dispose, invalidate, reclaim,
    notifyHidden: () => window?.webContents.send('desktop.tray-hidden'), start: async () => {
    await connectWhenReady();
    await login.start();
    if (!ended) timer = setTimeout(pollMaintenance, 2000);
  } });
}
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

function installFrontendBridge(config, validateSender, connect, generation) {
  const clients = new Map();
  let retiring = Promise.resolve();
  const identity = session => ({ format: 'nexus.desktop.frontend', version: 1, instanceId: session.instanceId,
    nativeClientId: session.clientId, sessionId: session.sessionId, correlationId: crypto.randomUUID() });
  async function post(path, request, clientId, token, address) {
    const headers = { 'Content-Type': 'application/json' };
    if (token) headers['X-Nexus-Frontend-Client'] = token;
    const response = await fetch(new URL(path, address), { method: 'POST', headers, body: JSON.stringify(request),
      redirect: 'error', signal: AbortSignal.timeout(5000) });
    return readFrontend(await responseText(response, false), config.verificationKey, request, clientId);
  }
  async function retire(clientId, { session, token, address }) {
    const request = { ...identity(session), frontendClientId: clientId };
    await Promise.allSettled([
      post('control/v1/desktop/frontend/retire', request, clientId, undefined, address),
      fetch(new URL('control/v1/extensions/clients/retire', address), {
        method: 'POST', headers: { 'X-Nexus-Frontend-Client': token }, redirect: 'error', signal: AbortSignal.timeout(5000)
      }).then(response => response.body?.cancel())
    ]);
  }
  ipcMain.handle('desktop.frontend.bind', async (event, input) => {
    validateSender(event);
    if (!input || Object.keys(input).length !== 3 || Object.keys(input).some(key => !['clientId', 'token', 'sessionId'].includes(key)) ||
        !uuid.test(input.clientId) || typeof input.token !== 'string' || !/^[a-f0-9]{64}$/.test(input.token))
      throw new Error('desktop_frontend_request_invalid');
    const current = generation(); await retiring;
    const session = await connect(); validateSender(event);
    if (input.sessionId !== session.sessionId || current !== generation()) throw new Error('desktop_document_changed');
    if (clients.size >= 128 && !clients.has(input.clientId)) throw new Error('desktop_frontend_limit');
    const request = { ...identity(session), frontendClientId: input.clientId };
    const client = { session, token: input.token, address: config.address };
    try {
      await post('control/v1/desktop/frontend/bind', request, input.clientId, input.token, config.address);
      if (current !== generation()) throw new Error('desktop_document_changed');
      validateSender(event); clients.set(input.clientId, client); return { clientId: input.clientId };
    } catch (error) {
      await retire(input.clientId, client); throw error;
    }
  });
  ipcMain.handle('desktop.frontend.retire', async (event, input) => {
    validateSender(event);
    if (!input || Object.keys(input).length !== 1 || !uuid.test(input.clientId)) throw new Error('desktop_frontend_request_invalid');
    const client = clients.get(input.clientId); if (!client) return;
    clients.delete(input.clientId); await retire(input.clientId, client); validateSender(event);
  });
  function invalidate() {
    if (clients.size) retiring = Promise.allSettled([retiring, ...[...clients].map(([id, client]) => retire(id, client))]);
    clients.clear();
  }
  return Object.freeze({ invalidate, dispose: () => {
    invalidate(); ipcMain.removeHandler('desktop.frontend.bind'); ipcMain.removeHandler('desktop.frontend.retire');
  } });
}

module.exports = { installNativeBridge };
