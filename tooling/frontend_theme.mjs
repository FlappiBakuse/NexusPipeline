import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

function guidance(reason, repair = '使用 apps/web/src/styles/theme.css 中对应的 --nx-* 语义令牌，需要新语义时在该文件集中定义。') {
  const argumentsText = process.argv.slice(2).map(value => '"' + value + '"').join(' ');
  console.error(
    '  原因: ' + reason + '\n' +
    '  禁止绕过: 禁止跳过主题检查、扩大基线白名单或用另一种颜色字面量隐藏主题色。\n' +
    '  替代方案: ' + repair + '\n' +
    '  复验命令: node tooling/frontend_theme.mjs' + (argumentsText ? ' ' + argumentsText : ''),
  );
}

function main() {
  const options = new Map();
  for (let index = 2; index < process.argv.length; index += 2) {
    const [key, value] = process.argv.slice(index, index + 2);
    if (!['--root', '--plugins-root', '--modules'].includes(key) || !value || options.has(key)) throw Error('Invalid theme option');
    options.set(key, value);
  }
  const root = path.resolve(options.get('--root') || path.join(path.dirname(fileURLToPath(import.meta.url)), '..'));
  if (options.has('--modules')) checkSyntax(root, path.resolve(options.get('--modules')));
  const files = directory => fs.readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const file = path.join(directory, entry.name);
    return entry.isDirectory() ? files(file) : /\.(css|vue|ts)$/.test(entry.name) ? [file] : [];
  });
  const text = file => fs.readFileSync(file, 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
  const defined = new Set();
  // Optional plugin textarea hook; its existing nested fallback uses the public surface token.
  defined.add('--nx-color-surface-secondary');
  const sourceRoot = path.join(root, 'apps/web/src');
  const sourceFiles = files(sourceRoot);
  for (const file of sourceFiles) {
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
  errors.push(...sourceFiles.flatMap(file => rawColorErrors(sourceRoot, file)));
  console.log(JSON.stringify({ status: errors.length ? 'FAIL' : 'PASS', consumers: consumers.length, errors }, null, 2));
  for (const error of errors) {
    const reason = error.rule
      ? error.file + ':' + error.line + ': [' + error.rule + '] ' + error.property + ': ' + error.value
      : error.file + ': 未定义主题变量 ' + error.token;
    guidance(reason);
  }
  if (errors.length) process.exitCode = 1;
}

// Existing brand gradients, compatibility fallbacks and image effects are scoped
// to the exact property and declaration value in their owning source file.
const baseline = new Map([
  ['app/AppDebugNotices.vue', ['box-shadow:0 4px 12px rgb(15 23 42 / 14%)']],
  ['app/AppNavigation.vue', ['background:linear-gradient(135deg, #62a0ff, #7e6cff)']],
  ['app/RemoteAuthGate.vue', ['background:linear-gradient(145deg, #3196ef, #4f46c8)']],
  ['app/SystemNoticeCard.vue', ['box-shadow:0 8px 24px rgb(15 23 42 / 16%)']],
  ['app/draft-presentation.css', ['outline:2px solid var(--nx-color-warning, var(--warning, #d8a339))',
    'outline-color:var(--nx-color-danger, #c74646)']],
  ['components/CardRemark.vue', ['mask-image:linear-gradient(90deg, transparent, #000 10px, #000 calc(100% - 14px), transparent)']],
  ['components/ImageGallery.vue', ['background:#071321dd']],
  ['pages/HistoryImagePreview.vue', ['background:rgba(0, 0, 0, .78)', 'background:#0006']],
]);
const colorLiteral = /(?<![\w#-])#(?:[\da-f]{8}|[\da-f]{6}|[\da-f]{4}|[\da-f]{3})(?![\w-])|(?<![\w-])(?:rgba?|hsla?|hwb|lab|lch|oklab|oklch|color|device-cmyk)\(\s*(?!\s*var\(\s*--nx-)/gi;
const blank = value => value.replace(/[^\r\n]/g, ' ');

function rawColorErrors(sourceRoot, file) {
  const relative = path.relative(sourceRoot, file).split(path.sep).join('/');
  if (relative === 'styles/theme.css' || !/\.(css|vue)$/.test(relative)) return [];
  const source = fs.readFileSync(file, 'utf8').replace(/\/\*[\s\S]*?\*\/|<!--[\s\S]*?-->/g, blank);
  const exemptions = new Set(baseline.get(relative));
  const errors = [];

  function inspect(css, offset) {
    const code = css.replace(/\burl\(\s*(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|[^)]*)\)|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'/gi, blank);
    for (const match of code.matchAll(/(?:^|(?<=[{;}]))\s*([\w-]+)\s*:\s*([^{};]+)(?=;|}|$)/g)) {
      const property = match[1].toLowerCase();
      const value = match[2].trim();
      if (property === 'color' && /^#(?:fff|ffffff)(?:\s*!important)?$/i.test(value)) continue;
      if (exemptions.delete(property + ':' + value.replace(/\s+/g, ' '))) continue;
      const valueStart = offset + match.index + match[0].length - match[2].length;
      for (const color of value.matchAll(colorLiteral)) {
        const line = source.slice(0, valueStart + color.index).split('\n').length;
        errors.push({ file, line, rule: 'FE_NO_RAW_COLOR', property, value, color: color[0].trim() });
      }
    }
  }

  if (relative.endsWith('.css')) inspect(source, 0);
  else {
    for (const style of source.matchAll(/<style\b[^>]*>([\s\S]*?)<\/style\s*>/gi))
      inspect(style[1], style.index + style[0].indexOf('>') + 1);
    const template = source.replace(/<(script|style)\b[^>]*>[\s\S]*?<\/\1\s*>/gi, blank);
    for (const inline of template.matchAll(/\sstyle\s*=\s*(["'])([\s\S]*?)\1/gi))
      inspect(inline[2], inline.index + inline[0].length - inline[2].length - 1);
  }
  return errors;
}


function checkSyntax(root, modules) {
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

try {
  main();
} catch (error) {
  console.error(error);
  guidance(error.message, '修正选项、依赖路径或报告的源码语法，并从 theme.css 引用 --nx-* 语义令牌。');
  process.exitCode = 1;
}
