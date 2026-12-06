import { readFileSync } from 'node:fs';
import { createServer, type ServerResponse } from 'node:http';
import type { AddressInfo } from 'node:net';
import type { Plugin } from 'vite';

interface SavedTest {
  operationId: string;
  taskId: string;
  posts: number;
  reads: number;
  released: boolean;
}

const observerPath = '/control/v1/maintenance/restart-observer.js';
const resultPath = '/control/v1/maintenance/restart/';
const testPath = '/control/v1/notifications/test';
const settingsPath = '/control/v1/settings';
const authorization = 'Bearer restart-browser-fixture';
const hostSettings = {
  autoStart: false, historyRetentionDays: 30, logLevel: 'info', locale: 'enUs',
  desktop: { mode: 'browser', minimizeToTray: false, openOnStartup: false },
  service: { webPort: 0, allowRemoteAccess: true, mcpEnabled: false, mcpWriteEnabled: false, mcpPort: 58731 },
  proxy: { mode: 'none', url: null, userName: '' },
  updates: { checkEnabled: false, autoApplyEnabled: false, pluginAutoUpdateEnabled: false,
    channel: 'stable', sourceUrl: null, pluginSource: 'stable' },
  automaticRetry: { enabled: false, backoffSeconds: 0 }, extensions: []
};

function json(response: ServerResponse, status: number, body: unknown): void {
  response.writeHead(status, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
  response.end(JSON.stringify(body));
}

export function notificationAndRestartBrowserFixtures(): Plugin {
  const source = readFileSync(new URL('../../apps/host/Control/Http/MaintenanceControl.cs', import.meta.url), 'utf8');
  const script = /private const string RestartObserver = """\r?\n([\s\S]*?)\r?\n\s*""";/.exec(source)?.[1];
  if (!script) throw new Error('Production restart observer script missing');
  const notifications = new Map<string, SavedTest>();
  const settings = new Map<string, { operationId: string; saved: { revision: number; values: typeof hostSettings } }>();
  const restarts = new Map<string, {
    instanceId: string; mode: string; preflights: number; authenticated: number; reads: number;
  }>();
  const target = createServer((request, response) => {
    const operationId = request.url?.slice(resultPath.length) ?? '';
    const attempt = request.url?.startsWith(resultPath) && restarts.get(operationId);
    if (!attempt || !request.headers.origin) { response.writeHead(404).end(); return; }
    response.setHeader('Access-Control-Allow-Origin', request.headers.origin);
    response.setHeader('Vary', 'Origin');
    if (request.method === 'OPTIONS') {
      if (request.headers['access-control-request-method'] !== 'GET' ||
          request.headers['access-control-request-headers'] !== 'authorization') { response.writeHead(403).end(); return; }
      attempt.preflights++;
      response.setHeader('Access-Control-Allow-Methods', 'GET');
      response.setHeader('Access-Control-Allow-Headers', 'Authorization');
      response.writeHead(204).end();
      return;
    }
    attempt.reads++;
    if (request.headers.authorization !== authorization || request.headers.cookie) { response.writeHead(401).end(); return; }
    attempt.authenticated++;
    if (attempt.mode === '401' || attempt.mode === '403') { response.writeHead(Number(attempt.mode)).end(); return; }
    if (attempt.mode === 'timeout') { response.writeHead(503).end(); return; }
    const wrongIdentity = attempt.mode === 'stale' && attempt.reads === 1;
    json(response, 200, { operationId, instanceId: wrongIdentity ? 'other-instance' : attempt.instanceId,
      processId: 321, port: (target.address() as AddressInfo).port, state: 'ready' });
  });

  return {
    name: 'notification-and-restart-http-fixtures',
    async configureServer(server) {
      await new Promise<void>((resolve, reject) => {
        target.once('error', reject);
        target.listen(0, '127.0.0.1', () => { target.off('error', reject); resolve(); });
      });
      server.httpServer?.once('close', () => target.close());
      const port = (target.address() as AddressInfo).port;
      server.middlewares.use(async (request, response, next) => {
        const url = new URL(request.url!, 'http://localhost');
        if (url.pathname === observerPath && request.method === 'GET') {
          response.writeHead(200, { 'Content-Type': 'text/javascript',
            'Content-Security-Policy': `default-src 'none'; connect-src 'self' http://${request.headers.host?.split(':')[0]}:*` });
          response.end(script);
          return;
        }
        if (request.method === 'POST' && url.pathname.startsWith(resultPath)) {
          if (request.headers.authorization !== authorization) { response.writeHead(401).end(); return; }
          const operationId = url.pathname.slice(resultPath.length);
          const instanceId = String(request.headers['x-fixture-instance']);
          restarts.set(operationId, { instanceId, mode: String(request.headers['x-fixture-mode']), preflights: 0, authenticated: 0, reads: 0 });
          json(response, 202, { operationId, instanceId, processId: 321, port, state: 'restarting' });
          return;
        }
        if (url.pathname.startsWith('/fixtures/restart/')) {
          const attempt = restarts.get(url.pathname.split('/').at(-1)!);
          if (!attempt) { response.writeHead(404).end(); return; }
          json(response, 200, { preflights: attempt.preflights, authenticated: attempt.authenticated, reads: attempt.reads });
          return;
        }
        if (url.pathname.startsWith('/fixtures/notifications/')) {
          const accepted = notifications.get(url.pathname.split('/').at(-1)!);
          if (!accepted) { response.writeHead(404).end(); return; }
          if (request.method === 'POST') accepted.released = true;
          json(response, 200, { posts: accepted.posts });
          return;
        }
        const mode = request.headers['x-fixture-mode'];
        const key = request.headers['x-fixture-instance'];
        if (typeof key !== 'string' || typeof mode !== 'string') { next(); return; }
        if (url.pathname === settingsPath && request.method === 'GET') {
          const saved = settings.get(key)?.saved ?? { revision: 1, values: hostSettings };
          json(response, 200, { saved, effective: hostSettings, restartReasons: ['webPort'] });
          return;
        }
        if (url.pathname === settingsPath && request.method === 'POST') {
          let body = '';
          for await (const chunk of request.setEncoding('utf8')) body += chunk;
          const { operationId, expectedRevision, values } = JSON.parse(body);
          const saved = { revision: expectedRevision + 1, values };
          settings.set(key, { operationId, saved });
          if (mode === 'disable-lost') {
            response.writeHead(200, { 'Content-Type': 'application/json', 'Content-Length': 256 });
            response.write('{', () => response.destroy());
          } else json(response, 200, { operationId, saved });
          return;
        }
        if (mode === 'disable-lost' && url.pathname === '/control/v1/operations/' + settings.get(key)?.operationId) {
          json(response, 403, { code: 'access_denied' });
          return;
        }
        if (url.pathname === testPath && request.method === 'POST') {
          let body = '';
          for await (const chunk of request.setEncoding('utf8')) body += chunk;
          const { operationId, taskId } = JSON.parse(body);
          const existing = notifications.get(key);
          if (existing) { existing.posts++; response.writeHead(409).end(); return; }
          notifications.set(key, { operationId, taskId, posts: 1, reads: 0, released: false });
          if (mode === 'lost') {
            response.writeHead(202, { 'Content-Type': 'application/json', 'Content-Length': 256 });
            response.write('{', () => response.destroy());
          }
          else json(response, 202, { operationId, taskId, isNew: true });
          return;
        }
        if (url.pathname.startsWith(testPath + '/')) {
          const accepted = notifications.get(key);
          if (!accepted || url.pathname !== testPath + '/' + accepted.operationId) { response.writeHead(404).end(); return; }
          const read = ++accepted.reads;
          if (mode === 'lost' && read === 1) { response.destroy(); return; }
          const stale = read === 2 && mode === 'stale';
          const pending = read === 1 ? 'queued' : 'sending';
          const outcome = mode === 'failure' ? 'failed' : 'succeeded';
          const current = accepted.released && read > 1 ? outcome : pending;
          const state = stale ? 'succeeded' : current;
          const taskId = stale ? 'other-task' : accepted.taskId;
          json(response, 200, { operationId: accepted.operationId, taskId, state,
            protocolStatusCode: state === 'failed' ? 503 : state === 'succeeded' ? 200 : null });
          return;
        }
        if (url.pathname.endsWith('/credentials')) {
          const taskId = url.pathname.split('/').at(-2);
          const fields = ['webhook-url', 'webhook-secret', 'feishu-app-secret', 'slack-bot-token', 'smtp-password']
            .map(field => ({ field, revision: 1, isConfigured: true, isReadable: true }));
          json(response, 200, { taskId, catalogRevision: 1, fields });
          return;
        }
        next();
      });
    }
  };
}
