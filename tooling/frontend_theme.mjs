import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const options = new Map();
for (let index = 2; index < process.argv.length; index += 2) {
  const [key, value] = process.argv.slice(index, index + 2);
  if (!['--root', '--plugins-root', '--modules'].includes(key) || !value || options.has(key)) throw Error('Invalid theme option');
  options.set(key, value);
}
const root = path.resolve(options.get('--root') || path.join(path.dirname(fileURLToPath(import.meta.url)), '..'));
if (options.has('--modules')) checkSyntax(path.resolve(options.get('--modules')));
const files = directory => fs.readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
  const file = path.join(directory, entry.name);
  return entry.isDirectory() ? files(file) : /\.(css|vue|ts)$/.test(entry.name) ? [file] : [];
});
const text = file => fs.readFileSync(file, 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
const defined = new Set();
// Optional plugin textarea hook; its existing nested fallback uses the public surface token.
defined.add('--nx-color-surface-secondary');
for (const file of files(path.join(root, 'apps/web/src'))) {
  const source = text(file);
  for (const match of source.matchAll(/(--[\w-]+)\s*:/g)) defined.add(match[1]);
  for (const match of source.matchAll(/\.setProperty\(\s*['"](--[\w-]+)['"]/g)) defined.add(match[1]);
}
// These public optional overrides are supplied by the appearance API, rather than a CSS declaration.
for (const prefix of ['appearance', 'theme'])
  for (const color of ['accent', 'surface', 'text', 'muted', 'border', 'danger']) defined.add(`--_nexus-${prefix}-color-${color}`);
const consumers = ['AdapterEditorPanel.vue', 'BindingTaskPlan.vue', 'TaskCards.vue', 'TaskSummary.vue',
  'SettingsPage.vue'].map(file => path.join(root, 'apps/web/src/pages', file));
consumers.push(path.join(root, 'apps/web/src/components/ScriptLogPanel.vue'));
if (options.has('--plugins-root')) consumers.push(path.join(path.resolve(options.get('--plugins-root')),
  'plugins/managed/frontend-ui/src/style.css'));
const errors = consumers.flatMap(file => [...text(file).matchAll(/var\(\s*(--[\w-]+)/g)]
  .filter(match => !defined.has(match[1])).map(match => ({ file, token: match[1] })));
console.log(JSON.stringify({ status: errors.length ? 'FAIL' : 'PASS', consumers: consumers.length, errors }, null, 2));
if (errors.length) process.exitCode = 1;

function checkSyntax(modules) {
  const require = createRequire(path.join(modules, 'package.json'));
  const ts = require('typescript');
  const vue = require('@vue/compiler-sfc');
  const generated = new Set(JSON.parse(fs.readFileSync(path.join(root, 'tooling/generated_sources.json'), 'utf8')).files.map(item => item.path));
  let files = 0;

  function check(file, relative) {
    const source = fs.readFileSync(file, 'utf8');
    let scripts = [source];
    if (relative.endsWith('.vue')) {
      const { descriptor, errors } = vue.parse(source, { filename: relative });
      if (errors.length) throw Error(relative + ': Vue parse failed');
      scripts = [descriptor.script, descriptor.scriptSetup].filter(Boolean).map(script => script.content);
    }
    for (const script of scripts) {
      const tree = ts.createSourceFile(relative + '.ts', script, ts.ScriptTarget.Latest, false, ts.ScriptKind.TS);
      if (tree.parseDiagnostics.length) throw Error(relative + ': TypeScript parse failed');
    }
  }

  function walk(folder) {
    for (const entry of fs.readdirSync(folder, { withFileTypes: true })) {
      if (entry.name === '.git' || entry.name === 'node_modules') continue;
      const full = path.join(folder, entry.name);
      if (entry.isSymbolicLink()) throw Error('Linked source: ' + full);
      if (entry.isDirectory()) walk(full);
      else if (/\.(?:ts|js|mjs|cjs|vue)$/.test(entry.name)) {
        const relative = path.relative(root, full).replaceAll('\\', '/');
        if (generated.has(relative)) continue;
        check(full, relative);
        files++;
      }
    }
  }

  walk(root);
  return files;
}
