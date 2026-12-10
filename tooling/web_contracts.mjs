import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { run } from 'node:test';
import { ordinaryPath, externalDirectory } from './artifact_paths.mjs';

async function runNodeContract(root, modules, directory, suite, entry, cases) {
  const temp = path.join(directory, 'tmp');
  fs.mkdirSync(temp);
  const events = [];
  let summary;
  try {
    const stream = run({ files: [path.join(root, entry)], isolation: 'process', timeout: 30000,
      signal: AbortSignal.timeout(60000), env: { ...process.env, TEMP: temp, TMP: temp,
        NEXUS_FRONTEND_TYPESCRIPT: path.join(modules, 'typescript'),
        NEXUS_FRONTEND_SOURCE: path.join(root, 'apps/web/src/control') } });
    for await (const event of stream) {
      events.push(event);
      if (event.type === 'test:summary' && !event.data.file) summary = event.data;
      if (event.type === 'test:pass' || event.type === 'test:fail') {
        const { name, skip, todo, details } = event.data;
        const status = skip || todo ? 'SKIP' : event.type === 'test:pass' ? 'PASS' : 'FAIL';
        cases.push({ suite, name, status, elapsedMilliseconds: details?.duration_ms });
      }
    }
    if (!summary?.success || !summary.counts.tests || cases.some(item => item.suite === suite && item.status !== 'PASS'))
      throw new Error('Node contract incomplete or failed: ' + suite);
  } finally {
    fs.writeFileSync(path.join(directory, 'events.json'), JSON.stringify(events,
      (_key, value) => value instanceof Error ? { name: value.name, message: value.message, stack: value.stack } : value, 2) + '\n');
  }
}

await main().catch(error => {
  console.error(error);
  guidance(error.message);
  process.exitCode = 1;
});

function guidance(reason, root, modules, output, suites = []) {
  const verify = root
    ? 'node tooling/web_contracts.mjs --root "' + root + '" --modules "' + modules + '" --output "' +
      output + '-retry-' + Date.now() + '"' + suites.map(suite => ' --suite ' + suite).join('')
    : 'node tooling/web_contracts.mjs --root "<Host 绝对路径>" --modules "<锁定依赖的 node_modules 绝对路径>" ' +
      '--output "<新的仓外绝对路径>" --suite plugin-command';
  console.error(
    '  原因: ' + reason + '\n' +
    '  禁止绕过: 禁止删除断言、缩减失败套件或手改回执。\n' +
    '  替代方案: 检查 --root、锁定的 --modules 和新仓外输出目录。按套件日志或 events.json ' +
    '修复测试命中的契约定义和调用方；仅随契约变更更新断言。\n' +
    '  复验命令: ' + verify,
  );
}

async function main() {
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
  const bundles = Object.fromEntries(selected.filter(suite => entries[suite].endsWith('.ts')).map(suite => [suite, 'NOT_RUN']));
  const tests = Object.fromEntries(selected.map(suite => [suite, 'NOT_RUN']));
  const report = { status: 'RUNNING', scope: 'Selected reactive owner and Control contracts; no product side effects',
    sourceMode: 'local-uncommitted', sourceCommit: null, sourceTree: null, command: process.argv,
    preparation: { bundles }, responsibilities: { lint: 'NOT_RUN', typecheck: 'NOT_RUN', test: tests, build: 'NOT_RUN' },
    nodeVersion: process.version, selectedSuites: selected, cases: [], errors: [] };
  const started = performance.now();
  let bundle;
  try {
    for (const suite of selected) {
      const directory = path.join(output, suite); fs.mkdirSync(directory, { recursive: true });
      if (entries[suite].endsWith('.test.cjs')) {
        tests[suite] = 'FAIL';
        await runNodeContract(root, modules, directory, suite, entries[suite], report.cases);
        tests[suite] = 'PASS';
        continue;
      }
      bundles[suite] = 'FAIL';
      bundle ??= (await import(pathToFileURL(path.join(modules, 'vite/dist/node/index.js')))).build;
      await bundle({ configFile: false, root, resolve: { alias: { vue: path.join(modules, 'vue/dist/vue.runtime.esm-bundler.js'),
        'pinyin-pro': path.join(modules, 'pinyin-pro/dist/index.mjs') } },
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
    report.status = 'PASS';
  } catch (reason) { report.status = 'FAIL'; report.errors.push(reason.stack || String(reason)); process.exitCode = 1; }
  report.elapsedMilliseconds = performance.now() - started;
  fs.writeFileSync(path.join(output, 'receipt.json'), JSON.stringify(report, null, 2) + '\n');
  console.log(JSON.stringify({ status: report.status, suites: selected, cases: report.cases.length, errors: report.errors, output }));
  if (report.status === 'FAIL') guidance(report.errors[0].split(/\r?\n/, 1)[0], root, modules, output, selected);
}
