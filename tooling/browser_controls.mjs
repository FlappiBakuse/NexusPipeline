import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { pathToFileURL } from 'node:url';
import { checkAmbientMotion, checkImageOwnership } from '../tests/frontend/browser-lifecycle.mjs';

export async function runControls({ root, modules, browser, runtime, output, chromium, scenario }) {
  const { createServer } = await import(pathToFileURL(path.join(modules, 'vite/dist/node/index.js')));
  const { default: vue } = await import(pathToFileURL(path.join(modules, '@vitejs/plugin-vue/dist/index.mjs')));
  const assets = new Map(), errors = [], cases = [];
  const directory = path.join(runtime, 'controls-assets'); fs.mkdirSync(directory, { recursive: true });
  const html = '<!doctype html><html><head><meta charset="utf-8"><script type="importmap">' + JSON.stringify({ imports: {
    vue: '/@fs/' + path.join(modules, 'vue/dist/vue.runtime.esm-bundler.js').replaceAll('\\', '/'),
    '@nexuspipeline/extension-sdk': '/sdk/frontend/src/index.ts' } }) + '</script></head><body>' +
    '<script type="module" src="/tests/frontend/element-contract.ts"></script></body></html>';
  fs.writeFileSync(path.join(directory, 'index.html'), html);
  const server = await createServer({ configFile: false, root, plugins: [vue({ template: { compilerOptions: { isCustomElement: tag => tag.startsWith('nexus-') } } }), {
    name: 'fixture-inputs', transform(_code, id) {
      const file = path.resolve(id.split('?')[0]);
      if (path.isAbsolute(file) && file.startsWith(root + path.sep) && fs.existsSync(file) && fs.statSync(file).isFile())
        assets.set(file, crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex'));
    }, configureServer(server) {
      server.middlewares.use(async (request, response, next) => {
        if (request.url === '/control/v1/status') {
          response.setHeader('Content-Type', 'application/json');
          response.end(JSON.stringify({ fixture: 'native-window-fetch' }));
          return;
        }
        if (request.url !== '/') return next();
        try { response.setHeader('Content-Type', 'text/html'); response.end(await server.transformIndexHtml('/', html)); }
        catch (error) { next(error); }
      });
    }
  }], resolve: { alias: { vue: path.join(modules, 'vue/dist/vue.runtime.esm-bundler.js'),
    dompurify: path.join(modules, 'dompurify/dist/purify.es.mjs'),
    marked: path.join(modules, 'marked/lib/marked.esm.js'),
    'pinyin-pro': path.join(modules, 'pinyin-pro/dist/esm/index.mjs'),
    '@nexuspipeline/extension-sdk': path.join(root, 'sdk/frontend/src/index.ts') } },
    server: { host: '127.0.0.1', port: 0, fs: { allow: [root, modules] } }, optimizeDeps: { noDiscovery: true, include: [] } });
  let launched;
  try {
    await server.listen();
    const address = server.httpServer.address();
    launched = await chromium.launch({ executablePath: browser, headless: true });
    const page = await launched.newPage({ viewport: { width: 1280, height: 900 } }); page.setDefaultTimeout(15000);
    page.on('pageerror', error => errors.push(String(error)));
    await page.goto('http://127.0.0.1:' + address.port + '/', { waitUntil: 'commit' });
    // Vite transforms the fixture's module graph on the first request.
    await page.waitForFunction(() => !!globalThis.nexusUiTests, undefined, { timeout: 60000 });
    const call = name => page.evaluate(async name => await globalThis.nexusUiTests[name](), name);
    const addChecks = (name, checks) => {
      if (!Array.isArray(checks) || !checks.length) throw new Error('Missing browser checks: ' + name);
      cases.push({ name, checks });
    };
    if (scenario === 'controls-help') {
      const { checkFieldHelp } = await import('../tests/frontend/browser-field-help.mjs');
      addChecks('field-help', await checkFieldHelp(page, output));
    } else if (scenario === 'controls-painted') {
      const result = await page.evaluate(async () => {
        const { registerElements } = await import('/apps/web/src/ui/register-elements.ts'); registerElements(customElements);
        const { paintedControls } = await import('/tests/frontend/painted-controls-contract.ts');
        const checks = [], fixture = document.createElement('main'); document.body.append(fixture);
        paintedControls(fixture, (condition, name) => { if (!condition) throw new Error(name); checks.push(name); });
        fixture.remove(); return checks;
      });
      addChecks('painted-controls', result);
    } else {
      addChecks('element-owners-and-painted-controls', await call('structural'));
      for (const width of [1280, 480]) {
        await page.setViewportSize({ width, height: 900 });
        const checks = await page.evaluate(async () => {
          const { cardWorkspaceContract } = await import('/tests/frontend/card-workspace-contract.ts');
          const results = [];
          await cardWorkspaceContract((value, name) => { if (!value) throw Error(name); results.push(name); });
          return results;
        });
        addChecks('card-workspace-' + width, checks);
      }
      await page.setViewportSize({ width: 1280, height: 900 });
      const surfaces = await page.evaluate(async () => {
        const { surfaceDepthContract } = await import('/tests/frontend/surface-depth-contract.ts');
        const results = [];
        await surfaceDepthContract((value, name) => { if (!value) throw Error(name); results.push(name); });
        return results;
      });
      addChecks('surface-depth', surfaces);
      const controls = await page.evaluate(async () => (await import('/tests/frontend/control-contract.ts')).runControlContract());
      addChecks('control-transport-owners', controls);
      await call('prepareAccessibility');
      const session = await page.context().newCDPSession(page);
      const accessible = await session.send('Accessibility.getFullAXTree');
      fs.writeFileSync(path.join(output, 'accessibility.json'), JSON.stringify(accessible, null, 2) + '\n');
      const accessibleLabels = accessible.nodes.map(node =>
        [node.role?.value, node.name?.value, node.description?.value].filter(Boolean).join(':'));
      await page.evaluate(names => globalThis.nexusUiTests.verifyAccessibility(names), accessibleLabels);
      await call('prepareKeyboardSwitch'); await page.keyboard.press('Space'); await call('verifyKeyboardSwitch');
      await call('prepareComposition');
      await session.send('Input.imeSetComposition', { text: '测试', selectionStart: 2, selectionEnd: 2 });
      await call('verifyCompositionPending'); await session.send('Input.insertText', { text: '测试' }); await call('verifyCompositionCommitted');
      await call('prepareDialogs');
      await page.keyboard.press('Escape'); await page.keyboard.press('Escape');
      await page.mouse.click(2, 2); await call('verifyDialogEscape');
      addChecks('keyboard-ime-accessibility-and-modal-focus', await call('finish'));
      await session.detach();
      cases.push({ name: 'ambient-motion-lifecycle', checks: await checkAmbientMotion(page) });
      cases.push({ name: 'media-image-lifecycle', checks: await checkImageOwnership(page) });
    }
    if (errors.length) throw new Error(errors.join('\n'));
    await page.screenshot({ path: path.join(output, 'controls.png') });
    if (!assets.size) throw new Error('Control source inputs were not recorded');
    for (const [file, sha] of assets) if (crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex') !== sha) throw new Error('Control source changed');
    return { status: 'PASS', scope: 'Real browser controls with fixture transport and clock ports', cases, browserVersion: launched.version(),
      assets: [...assets].map(([file, sha256]) => ({ path: path.relative(root, file).replaceAll('\\', '/'), sha256 })),
      htmlSha256: crypto.createHash('sha256').update(html).digest('hex') };
  } finally { await launched?.close(); await server.close(); }
}
