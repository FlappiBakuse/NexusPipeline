import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vitest/config';
import { playwright } from '@vitest/browser-playwright';
import webConfig from '../../apps/web/vite.config.ts';
import { classBBrowserFixtures } from './class-b-browser-fixtures.mts';

const browser = process.env.NEXUS_TEST_BROWSER_EXE;
if (!browser) throw new Error('Set NEXUS_TEST_BROWSER_EXE to the sandbox browser executable.');

const directories = new Map<string, {
  started: ReturnType<typeof Promise.withResolvers<void>>;
  release: ReturnType<typeof Promise.withResolvers<void>>;
  requests: number;
}>();

export default defineConfig({
  ...webConfig,
  root: fileURLToPath(new URL('../..', import.meta.url)),
  server: { ...webConfig.server, host: '127.0.0.1' },
  resolve: { ...webConfig.resolve, dedupe: ['vue'] },
  plugins: [...webConfig.plugins ?? [], classBBrowserFixtures(), {
    name: 'phase6-http-fixtures',
    configureServer(server) {
      server.middlewares.use(async (request, response, next) => {
        const url = new URL(request.url!, 'http://localhost');
        if (url.pathname === '/control/v1/automation/scripts/root' && request.method === 'POST') {
          let body = '';
          for await (const chunk of request.setEncoding('utf8')) body += chunk;
          const { rootPath } = JSON.parse(body);
          response.setHeader('Content-Type', 'application/json');
          response.end(JSON.stringify({ rootPath, isDirectory: true }));
          return;
        }
        const directory = /^\/phase6\/directory\/([^/]+)\/(started|release)$/.exec(url.pathname);
        const key = directory?.[1] ?? (url.pathname === '/control/v1/extensions' ? url.searchParams.get('directory') : null);
        const settings = /^\/control\/v1\/phase6\/settings\/(resource_conflict|revision_conflict)\/(\d+)$/.exec(url.pathname);
        if (settings) {
          response.setHeader('Content-Type', 'application/json');
          response.statusCode = settings[2] === '1' ? 409 : 200;
          response.end(JSON.stringify(settings[2] === '1' ? { code: settings[1] } : {}));
          return;
        }
        if (!key) { next(); return; }
        let fixture = directories.get(key);
        if (!fixture) {
          fixture = { started: Promise.withResolvers<void>(), release: Promise.withResolvers<void>(), requests: 0 };
          directories.set(key, fixture);
        }
        if (directory?.[2] === 'started') await fixture.started.promise;
        else if (directory?.[2] === 'release') fixture.release.resolve();
        else {
          const count = ++fixture.requests;
          fixture.started.resolve();
          await fixture.release.promise;
          response.setHeader('Content-Type', 'application/json');
          response.end(JSON.stringify({ request: count }));
          return;
        }
        response.end();
      });
    }
  }],
  test: {
    include: [
      'tests/frontend/phase5-regressions.test.ts', 'tests/frontend/phase6-control-regressions.test.ts',
      'tests/frontend/execution-plan.test.ts', 'tests/frontend/class-b-regressions.test.ts'
    ],
    browser: {
      enabled: true,
      headless: true,
      provider: playwright({ launchOptions: { executablePath: browser } }),
      instances: [{ browser: 'chromium' }]
    }
  }
});
