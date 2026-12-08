import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { pathToFileURL } from 'node:url';
import { run } from 'node:test';
import { ordinaryPath, externalDirectory } from './artifact_paths.mjs';

async function runNodeContract({ root, modules, directory, suite, entry, captureInput, cases }) {
  for (const folder of ['apps/web/src', 'apps/desktop']) {
    const base = path.join(root, folder);
    for (const item of fs.readdirSync(base, { recursive: true, withFileTypes: true })) {
      if (item.isFile()) captureInput(path.join(item.parentPath, item.name));
    }
  }
  const file = path.join(root, entry); captureInput(file);
  if (suite === 'login-value-contract') captureInput(path.join(root, 'tests/fixtures/browser-login-values.json'));
  for (const relative of ['apps/web/package-lock.json', 'tooling/web_contracts.mjs']) {
    captureInput(path.join(root, relative));
  }
  const temporary = path.join(directory, 'tmp'); fs.mkdirSync(temporary);
  const events = [], first = cases.length;
  let summary, fileSummary;
  try {
    const stream = run({ files: [file], isolation: 'process', timeout: 30000,
      signal: AbortSignal.timeout(60000), env: { ...process.env, TEMP: temporary, TMP: temporary,
        NEXUS_FRONTEND_TYPESCRIPT: path.join(modules, 'typescript'),
        NEXUS_FRONTEND_SOURCE: path.join(root, 'apps/web/src/control') } });
    for await (const event of stream) {
      events.push(event);
      if (event.type === 'test:summary') {
        if (event.data.file) fileSummary = event.data; else summary = event.data;
      }
      if (event.type === 'test:pass' || event.type === 'test:fail') {
        const data = event.data;
        let status = 'FAIL';
        if (data.skip || data.todo) status = 'SKIP';
        else if (event.type === 'test:pass') status = 'PASS';
        cases.push({ suite, name: data.name, status, elapsedMilliseconds: data.details?.duration_ms });
      }
    }
    if (!fileSummary?.success || !fileSummary.counts.tests || !summary?.success || !summary.counts.tests || summary.counts.failed || summary.counts.cancelled ||
        summary.counts.skipped || summary.counts.todo || cases.length === first ||
        cases.slice(first).some(item => item.status !== 'PASS')) throw new Error('Node contract incomplete or failed: ' + suite);
  } finally {
    fs.writeFileSync(path.join(directory, 'events.json'), JSON.stringify(events,
      (_key, value) => value instanceof Error ? { name: value.name, message: value.message, stack: value.stack,
        cause: value.cause, code: value.code } : value, 2) + '\n');
  }
}

const options = new Map(), selected = [];
const args = process.argv.slice(2);
const entries = Object.fromEntries(['plugin-command', 'automation', 'account-summary', 'plugin-list', 'control-models', 'execution-plan', 'history-formatting']
  .map(name => [name, 'tests/web/' + name + '.ts']));
for (let index = 0; index < args.length; index += 2) {
  const [key, value] = args.slice(index, index + 2);
  if (!value || !['--root', '--modules', '--output', '--suite'].includes(key)) throw new Error('Unknown or missing contract option');
  if (key === '--suite') {
    if (selected.includes(value)) throw new Error('Repeated suite');
    selected.push(value);
  } else {
    if (options.has(key) || !path.isAbsolute(value)) throw new Error('Explicit absolute contract option required');
    options.set(key, ordinaryPath(value));
  }
}
const root = options.get('--root'), modules = options.get('--modules'), output = options.get('--output');
if (!root || !modules || !output || output === root || output.startsWith(root + path.sep))
  throw new Error('Pass disjoint absolute --root, --modules and --output');
for (const file of fs.readdirSync(path.join(root, 'tests/frontend'))) {
  if (file.endsWith('.test.cjs')) entries[file.slice(0, -9)] = 'tests/frontend/' + file;
}
for (const suite of selected) if (!Object.hasOwn(entries, suite)) throw new Error('Unknown suite: ' + suite);
externalDirectory(root, output);
if (fs.existsSync(output) && fs.readdirSync(output).length) throw new Error('Contract output must be new or empty');
if (!selected.length) selected.push('plugin-command');
fs.mkdirSync(output, { recursive: true });
const digest = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const bundles = Object.fromEntries(selected.filter(suite => entries[suite].endsWith('.ts')).map(suite => [suite, 'NOT_RUN']));
const tests = Object.fromEntries(selected.map(suite => [suite, 'NOT_RUN']));
const report = { status: 'RUNNING', scope: 'Selected reactive owner and Control contracts; no product side effects',
  sourceMode: 'local-uncommitted', sourceCommit: null, sourceTree: null, command: process.argv,
  preparation: { bundles }, responsibilities: { lint: 'NOT_RUN', typecheck: 'NOT_RUN', test: tests, build: 'NOT_RUN' },
  nodeVersion: process.version, selectedSuites: selected, inputs: [], cases: [], errors: [] };
const started = performance.now();
let bundle;
const inputs = new Map();
const captureInput = file => {
  const absolute = path.resolve(file);
  if (!inputs.has(absolute)) inputs.set(absolute, digest(absolute));
};
try {
  for (const suite of selected) {
    const directory = path.join(output, suite); fs.mkdirSync(directory, { recursive: true });
    if (entries[suite].endsWith('.test.cjs')) {
      tests[suite] = 'FAIL';
      await runNodeContract({ root, modules, directory, suite, entry: entries[suite], captureInput, cases: report.cases });
      tests[suite] = 'PASS';
      continue;
    }
    bundles[suite] = 'FAIL';
    bundle ??= (await import(pathToFileURL(path.join(modules, 'vite/dist/node/index.js')))).build;
    await bundle({ configFile: false, root, resolve: { alias: { vue: path.join(modules, 'vue/dist/vue.runtime.esm-bundler.js'),
      'pinyin-pro': path.join(modules, 'pinyin-pro/dist/index.mjs') } },
      plugins: [{ name: 'contract-inputs', transform(source, id) {
        const file = id.split('?')[0];
        if (path.isAbsolute(file) && fs.existsSync(file) && fs.statSync(file).isFile()) captureInput(file);
      } }],
      build: { ssr: path.join(root, entries[suite]), outDir: directory, emptyOutDir: false,
        rolldownOptions: { output: { entryFileNames: 'suite.mjs' } } },
      ssr: { noExternal: ['vue', '@vue/reactivity', '@vue/shared', 'pinyin-pro'] } });
    bundles[suite] = 'PASS';
    tests[suite] = 'FAIL';
    const test = await import(pathToFileURL(path.join(directory, 'suite.mjs')));
    const cases = await test.run();
    if (!Array.isArray(cases) || !cases.length || new Set(cases).size !== cases.length || cases.some(name => typeof name !== 'string' || !name))
      throw new Error('Missing, duplicate or zero cases in ' + suite);
    report.cases.push(...cases.map(name => ({ suite, name, status: 'PASS' })));
    tests[suite] = 'PASS';
  }
  if (!inputs.size) throw new Error('Empty contract input closure');
  for (const [file, sha256] of inputs) if (digest(file) !== sha256) throw new Error('Contract input changed');
  report.status = 'PASS';
} catch (reason) { report.status = 'FAIL'; report.errors.push(reason.stack || String(reason)); process.exitCode = 1; }
report.inputs = [...inputs].map(([file, sha256]) => ({ path: file, sha256 }));
report.elapsedMilliseconds = performance.now() - started;
fs.writeFileSync(path.join(output, 'receipt.json'), JSON.stringify(report, null, 2) + '\n');
console.log(JSON.stringify({ status: report.status, suites: selected, cases: report.cases.length, errors: report.errors, output }));
