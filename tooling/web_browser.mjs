import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { pathToFileURL } from 'node:url';
import { spawnSync } from 'node:child_process';
import { ordinaryPath, externalDirectory } from './artifact_paths.mjs';
import { checkAmbientMotion, checkImageOwnership } from '../tests/frontend/browser-lifecycle.mjs';

function prepareBrowserDependencies(root, runtime) {
  const directory = path.join(runtime, 'browser-tools');
  const owner = path.join(directory, '.nexus-browser-tools');
  if (fs.existsSync(directory) && fs.readdirSync(directory).length && !fs.existsSync(owner))
    throw new Error('Browser dependency directory is not owned by this runner');
  fs.mkdirSync(directory, { recursive: true });
  fs.writeFileSync(owner, 'nexus.browser-tools/1\n');
  const source = path.join(root, 'tests/browser-tools');
  const files = ['package.json', 'package-lock.json'];
  const manifest = JSON.parse(fs.readFileSync(path.join(source, 'package.json')));
  const lock = JSON.parse(fs.readFileSync(path.join(source, 'package-lock.json')));
  if (lock.lockfileVersion !== 3 || JSON.stringify(lock.packages[''].dependencies) !== JSON.stringify(manifest.dependencies)) throw new Error('Browser dependency lock differs');
  const hash = crypto.createHash('sha256');
  for (const name of files) {
    const bytes = fs.readFileSync(path.join(source, name)); hash.update(bytes);
    const target = path.join(directory, name);
    if (!fs.existsSync(target) || !fs.readFileSync(target).equals(bytes)) fs.writeFileSync(target, bytes);
  }
  const identity = hash.digest('hex'), marker = path.join(directory, 'node_modules/.nexus-lock');
  if (!fs.existsSync(marker) || fs.readFileSync(marker, 'utf8') !== identity) {
    const npm = process.platform === 'win32' ? path.join(path.dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js') : 'npm';
    const command = ['ci', '--ignore-scripts', '--no-audit', '--no-fund', '--cache', path.join(runtime, 'cache/npm')];
    const result = spawnSync(process.platform === 'win32' ? process.execPath : npm,
      process.platform === 'win32' ? [npm, ...command] : command, { cwd: directory, encoding: 'utf8', timeout: 120000,
        env: { ...process.env, TEMP: path.join(runtime, 'cache/tmp'), TMP: path.join(runtime, 'cache/tmp') } });
    if (result.status !== 0 || result.error) throw new Error('Browser dependency preparation failed: ' + (result.error?.message || result.stderr));
    fs.writeFileSync(marker, identity);
  }
  return { modules: path.join(directory, 'node_modules'), dependencySha256: identity };
}

async function runControls({ root, modules, browser, runtime, output, chromium, scenario }) {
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
      const touch = await launched.newPage({ viewport: { width: 320, height: 780 }, hasTouch: true });
      touch.on('pageerror', error => errors.push(String(error)));
      await touch.goto(page.url());
      const touchChecks = await touch.evaluate(async () => {
        const { registerElements } = await import('/apps/web/src/ui/register-elements.ts');
        registerElements(customElements);
        const { numberLayout } = await import('/tests/frontend/painted-controls-contract.ts');
        const checks = [];
        numberLayout(document.body, true, (condition, name) => { if (!condition) throw Error(name); checks.push(name); });
        return checks;
      });
      addChecks('touch-number-input', touchChecks);
      await touch.close();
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

function runDesktopFixture({ root, runtime, output, manifest, scenario }) {
  const engine = path.join(output, 'engine');
  fs.mkdirSync(engine);
  for (const item of manifest.files.filter(item => item.owner === 'electron-runtime')) {
    const target = path.resolve(engine, item.path);
    if (!target.startsWith(engine + path.sep)) throw new Error('Desktop runtime member leaves engine');
    fs.mkdirSync(path.dirname(target), { recursive: true });
    try { fs.linkSync(path.join(runtime, item.path), target); }
    catch (error) {
      if (error.code !== 'EXDEV') throw error;
      fs.copyFileSync(path.join(runtime, item.path), target, fs.constants.COPYFILE_EXCL);
    }
  }
  const profile = path.join(output, 'profile');
  for (const child of ['', 'session', 'dumps']) fs.mkdirSync(path.join(profile, child), { recursive: true });
  const target = path.join(root, 'tests/frontend/desktop-runtime.cjs');
  const mode = scenario === 'desktop-native' ? 'desktop' : scenario === 'desktop-failed' ? 'failed' : 'browser';
  const bootstrap = path.join(output, 'fixture-bootstrap.cjs');
  const script = [
    "const { app } = require('electron');",
    `app.setPath('userData', ${JSON.stringify(profile)});`,
    `app.setPath('sessionData', ${JSON.stringify(path.join(profile, 'session'))});`,
    `app.setPath('crashDumps', ${JSON.stringify(path.join(profile, 'dumps'))});`,
    `process.argv = [process.execPath, ${JSON.stringify(target)}, '--output', ${JSON.stringify(output)}, '--mode', ${JSON.stringify(mode)}];`,
    `require(${JSON.stringify(target)});`
  ].join('\n') + '\n';
  fs.writeFileSync(bootstrap, script, { flag: 'wx' });
  const executable = path.join(engine, 'NexusPipeline.Desktop.exe');
  const command = [bootstrap, '--user-data-dir=' + profile];
  const temporary = path.join(output, 'cache/tmp');
  fs.mkdirSync(temporary, { recursive: true });
  const result = spawnSync(executable, command, { encoding: 'utf8', timeout: 90000,
    env: { ...process.env, TEMP: temporary, TMP: temporary } });
  fs.writeFileSync(path.join(output, 'native.log'), (result.stdout || '') + (result.stderr || ''));
  const receipts = fs.readdirSync(output).filter(name => /^receipt-.*\.json$/.test(name));
  if (result.status !== 0 || result.error || receipts.length !== 1) throw new Error('Desktop fixture did not complete: ' + JSON.stringify({ exitCode: result.status, signal: result.signal, error: result.error?.message, receipts: receipts.length }));
  const native = JSON.parse(fs.readFileSync(path.join(output, receipts[0])));
  if (native.status !== 'PASS' || !native.cases?.length) throw new Error('Desktop fixture failed or had zero cases');
  const sha = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
  return { ...native, scenario, nativeReport: receipts[0], fixtureLaunch: {
    executable, command, bootstrapSha256: sha(bootstrap), fixtureSha256: sha(target),
    runtimeInput: runtime, engineExecutableSha256: sha(executable)
  } };
}

const args = process.argv.slice(2), options = new Map();
for (let index = 0; index < args.length; index += 2) {
  if (!['--root', '--modules', '--browser', '--scenario', '--runtime', '--output', '--host-input'].includes(args[index]) ||
      !args[index + 1] || options.has(args[index])) throw new Error('Unknown, missing or repeated browser option');
  options.set(args[index], args[index + 1]);
}
const absolute = name => {
  const value = options.get(name);
  if (!value || !path.isAbsolute(value)) throw new Error('Explicit absolute ' + name + ' required');
  return ordinaryPath(value);
};
const root = absolute('--root'), modules = absolute('--modules'), browser = absolute('--browser');
const runtime = absolute('--runtime'), output = absolute('--output'), scenario = options.get('--scenario');
const scenarios = {
  controls: 'controls', 'controls-painted': 'controls', 'controls-help': 'controls',
  'host-automation': 'automation-module.mjs', 'host-source': 'source-module.mjs', 'host-installed': 'installed-module.mjs',
  'host-checkin': 'checkin-module.mjs', 'host-activities': 'activities-module.mjs', 'host-screenshot': 'screenshot-module.mjs',
  'host-plugin-list': 'plugin-list-module.mjs',
  'desktop-native': 'desktop', 'desktop-browser': 'desktop', 'desktop-failed': 'desktop'
};
if (!Object.hasOwn(scenarios, scenario)) throw new Error('Unknown browser scenario');
externalDirectory(root, runtime);
externalDirectory(root, output);
if (!fs.statSync(browser).isFile() || [runtime, output].some(directory => directory === root || directory.startsWith(root + path.sep) || root.startsWith(directory + path.sep)))
  throw new Error('Browser artifacts must be disjoint from source');
if (fs.existsSync(output) && fs.readdirSync(output).length) throw new Error('Browser output must be new or empty');
fs.mkdirSync(output, { recursive: true });
const digest = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const started = performance.now();
let report = { status: 'FAIL', scenario, sourceMode: 'local-uncommitted', sourceCommit: null, sourceTree: null,
  command: process.argv, cases: [], browserSha256: digest(browser), nodeVersion: process.version };
function bindSource() {
  const source = JSON.parse(fs.readFileSync(path.join(runtime, 'source-receipt.json')));
  if (digest(source.sourceManifestPath) !== source.sourceSnapshotHash) throw new Error('Source manifest changed');
  const manifest = JSON.parse(fs.readFileSync(source.sourceManifestPath));
  if (!manifest.files?.length) throw new Error('Empty source inventory');
  for (const item of manifest.files) {
    const file = path.resolve(root, item.path);
    if (!file.startsWith(root + path.sep)) throw new Error('Source input leaves repository');
    ordinaryPath(file);
    if (fs.statSync(file).size !== item.sizeBytes || digest(file) !== item.sha256) throw new Error('Prepare current source before browser tests: ' + item.path);
  }
  return source;
}
function checkedInput(record) {
  if (!record || !path.isAbsolute(record.path) || !/^[a-f0-9]{64}$/.test(record.sha256)) throw new Error('Bound artifact required');
  ordinaryPath(record.path);
  if (digest(record.path) !== record.sha256) throw new Error('Bound artifact changed');
  return JSON.parse(fs.readFileSync(record.path));
}
function verifyAssembly(candidate, receiptPath) {
  const application = path.dirname(receiptPath);
  if (!candidate.files?.length || !candidate.files.some(item => item.path === 'NexusPipeline.exe'))
    throw new Error('Complete assembled Host required');
  for (const item of candidate.files) {
    const member = path.resolve(application, item.path);
    if (!member.startsWith(application + path.sep)) throw new Error('Product member leaves application');
    ordinaryPath(member);
    if (fs.statSync(member).size !== item.sizeBytes || digest(member) !== item.sha256) throw new Error('Assembled product changed');
  }
}

try {
  if (scenarios[scenario] === 'desktop') {
    const manifest = JSON.parse(fs.readFileSync(path.join(runtime, 'desktop-bundle.json')));
    if (manifest.status !== 'PASS' || manifest.format !== 'nexus.desktop.bundle') throw new Error('Verified Electron bundle required');
    if (path.resolve(browser) !== path.join(runtime, 'NexusPipeline.Desktop.exe')) throw new Error('Desktop scenario requires the explicit bundled Electron executable');
    const verified = spawnSync('python', ['-B', path.join(root, 'tooling/desktop_bundle.py'), '--root', root, '--bundle', runtime],
      { encoding: 'utf8', windowsHide: true, timeout: 30000 });
    if (verified.error || verified.status !== 0) throw new Error('Desktop bundle source verification failed: ' + (verified.stderr || verified.error));
    report.runtime = { manifestSha256: digest(path.join(runtime, 'desktop-bundle.json')), runtime: manifest.runtime };
    report = { ...report, ...runDesktopFixture({ root, runtime, output, manifest, scenario }) };
  } else {
    const source = bindSource(); report.source = source;
    fs.mkdirSync(path.join(runtime, 'cache/tmp'), { recursive: true });
    const dependencies = prepareBrowserDependencies(root, runtime); report.dependencies = dependencies;
    if (scenarios[scenario] === 'controls') {
      const { chromium } = await import(pathToFileURL(path.join(dependencies.modules, 'playwright-core/index.mjs')));
      report = { ...report, ...await runControls({ root, modules, browser, runtime, output, chromium, scenario }) };
    } else {
      const input = JSON.parse(fs.readFileSync(absolute('--host-input')));
      if (!path.isAbsolute(input.fixtureRoot || '') || !fs.statSync(input.fixtureRoot).isDirectory() ||
          !/^[A-Z][A-Z0-9_]{0,79}$/.test(input.tokenEnvironment || '') || !process.env[input.tokenEnvironment] || !input.instanceId)
        throw new Error('Host fixture root, instance and credential environment name required');
      ordinaryPath(input.fixtureRoot);
      if (input.context?.directory && (!path.isAbsolute(input.context.directory) ||
          !path.resolve(input.context.directory).startsWith(path.resolve(input.fixtureRoot) + path.sep)))
        throw new Error('Host scenario files leave the explicit fixture root');
      const candidate = checkedInput(input.productReceipt);
      const assembled = candidate.status === 'PASS_APPLICATION_ASSEMBLED' && candidate.format === 'nexus.product.assembly' && candidate.version === 1;
      if (assembled) verifyAssembly(candidate, input.productReceipt.path);
      if ((!assembled && candidate.status !== 'PASS') || candidate.source?.sourceSnapshotHash !== source.sourceSnapshotHash || !Array.isArray(input.pluginReceipts))
        throw new Error('Host product and current source are not bound');
      const plugins = input.pluginReceipts.map(record => {
        const plugin = checkedInput(record);
        if (plugin.status !== 'PASS' || plugin.sdkHostSource?.sourceSnapshotHash !== source.sourceSnapshotHash ||
            !plugin.extensionId || !plugin.artifact || digest(plugin.artifact.path) !== plugin.artifact.sha256)
          throw new Error('Plugin package is not bound to this Host source');
        ordinaryPath(plugin.artifact.path);
        return plugin.extensionId;
      });
      if (new Set(plugins).size !== plugins.length) throw new Error('Repeated plugin package input');
      const address = new URL(input.address);
      if (address.protocol !== 'http:' || !['127.0.0.1', 'localhost'].includes(address.hostname) || address.username || address.password)
        throw new Error('Explicit isolated loopback Host required');
      const response = await fetch(new URL('/control/v1/capabilities', address), { headers: { Authorization: 'Bearer ' + process.env[input.tokenEnvironment] }, signal: AbortSignal.timeout(5000) });
      if (!response.ok || (await response.json()).instanceId !== input.instanceId) throw new Error('Host fixture identity differs');
      const nativeInput = { ...input, modules: dependencies.modules, browser, output };
      const inputPath = path.join(output, 'input.json'); fs.writeFileSync(inputPath, JSON.stringify(nativeInput, null, 2) + '\n');
      const child = spawnSync(process.execPath, [path.join(root, 'tests/integration/browser', scenarios[scenario]), inputPath], {
        encoding: 'utf8', timeout: 120000, env: { ...process.env, TEMP: path.join(runtime, 'cache/tmp'), TMP: path.join(runtime, 'cache/tmp') } });
      fs.writeFileSync(path.join(output, 'native.log'), (child.stdout || '') + (child.stderr || ''));
      const resultPath = path.join(output, 'result.json');
      if (child.status !== 0 || child.error || !fs.existsSync(resultPath)) throw new Error('Host browser scenario did not complete');
      const native = JSON.parse(fs.readFileSync(resultPath));
      if (native.status !== 'PASS' || !native.checks?.length) throw new Error('Host browser report failed or had zero cases');
      report = { ...report, status: 'PASS', scope: 'Selected isolated Host browser scenario',
        cases: [{ name: scenario, checks: native.checks }], nativeReport: resultPath, productReceipt: input.productReceipt, pluginReceipts: input.pluginReceipts };
    }
    if (bindSource().sourceSnapshotHash !== source.sourceSnapshotHash) throw new Error('Source changed during browser scenario');
  }
  if (!report.cases.length) throw new Error('Zero browser cases');
} catch (error) { report.status = 'FAIL'; report.error = error.stack || String(error); process.exitCode = 1; }
report.elapsedMilliseconds = performance.now() - started;
fs.writeFileSync(path.join(output, 'receipt.json'), JSON.stringify(report, null, 2) + '\n');
console.log(JSON.stringify({ status: report.status, scenario, cases: report.cases.length, output, error: report.error }));
