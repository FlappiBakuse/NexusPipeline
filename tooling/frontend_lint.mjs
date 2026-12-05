import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { parseArgs } from 'node:util';

const { values: options } = parseArgs({ options: {
  root: { type: 'string' }, modules: { type: 'string' }, repo: { type: 'string' },
  include: { type: 'string', multiple: true }, output: { type: 'string' },
  'strict-debt': { type: 'boolean' }, baseline: { type: 'string' },
  'update-baseline': { type: 'string' }
} });
if (!options.root || !options.modules || !['host', 'plugins'].includes(options.repo)) {
  throw Error('Expected --root, --modules and --repo host|plugins');
}

const baseline = options.baseline;
const updateBaseline = options['update-baseline'];
if (baseline !== undefined && updateBaseline !== undefined) {
  throw Error('Choose --baseline or --update-baseline');
}

const root = path.resolve(options.root);
const require = createRequire(path.resolve(path.dirname(path.resolve(options.modules)), 'package.json'));
const ts = require(path.join(path.resolve(options.modules), 'typescript'));
const report = { status: 'PASS', repo: options.repo, files: 0, errors: [], debt: [], warnings: [] };
const excluded = new Set(['.git', 'node_modules', 'bin', 'obj', 'dist', '.vs', '__pycache__']);
const visited = new Set();
const kinds = new Map(Object.entries({
  '.ts': ts.ScriptKind.TS, '.tsx': ts.ScriptKind.TSX, '.js': ts.ScriptKind.JS,
  '.mjs': ts.ScriptKind.JS, '.cjs': ts.ScriptKind.JS, '.jsx': ts.ScriptKind.JSX,
  '.mts': ts.ScriptKind.TS, '.cts': ts.ScriptKind.TS
}));
const controls = new Set([
  ts.SyntaxKind.IfStatement, ts.SyntaxKind.ForStatement, ts.SyntaxKind.ForInStatement,
  ts.SyntaxKind.ForOfStatement, ts.SyntaxKind.WhileStatement, ts.SyntaxKind.DoStatement,
  ts.SyntaxKind.SwitchStatement, ts.SyntaxKind.TryStatement, ts.SyntaxKind.ConditionalExpression
]);

function commentsIn(tree, source) {
  const comments = new Map();
  const collect = (start, end) => comments.set(start, source.slice(start, end).replace(/^(?:\/\/|\/\*)|\*\/$/g, ''));
  function walk(node) {
    const children = node.getChildren(tree);
    if (children.length) children.forEach(walk);
    else if (node.kind !== ts.SyntaxKind.SyntaxList) {
      ts.forEachLeadingCommentRange(source, node.getFullStart(), collect);
      ts.forEachTrailingCommentRange(source, node.end, collect);
    }
  }
  walk(tree);
  return [...comments];
}

function commentRules(comments, lineAt, add) {
  const allowances = new Map();
  const directives = [];
  for (const [offset, body] of comments) {
    body.split('\n').forEach((raw, index) => {
      const line = lineAt(offset) + index;
      const text = raw.trim().replace(/^\*\s+(?=[^*])/, '');
      const match = /^lint-allow:\s*([A-Z][A-Z0-9_]+)\s+-\s+\S.*$/.exec(text);
      if (match) {
        if (!allowances.has(line)) allowances.set(line, new Set());
        allowances.get(line).add(match[1]);
      } else if (text.startsWith('lint-allow')) {
        add('errors', line, 'LINT_UNJUSTIFIED_SUPPRESSION', 'Expected lint-allow with a rule ID and reason', '<module>');
      }
      if (/^(?:#(?:end)?region\b|(?:-{6,}|={6,}|\*{6,})$)/.test(text)) {
        add('errors', line, 'LLM_NO_NOISE_COMMENTS', 'Remove region markers and decorative separators', '<module>');
      }
      const suppression = /^@ts-(?:ignore|expect-error)\b(.*)$/.exec(text);
      if (suppression && !suppression[1].replace(/^[\s:/#-]+/, '').trim()) directives.push(line);
    });
  }
  const allowed = (line, rule) => allowances.get(line)?.has(rule) || allowances.get(line - 1)?.has(rule);
  for (const line of directives) {
    if (!allowed(line, 'LINT_UNJUSTIFIED_SUPPRESSION')) {
      add('errors', line, 'LINT_UNJUSTIFIED_SUPPRESSION', 'Justify the TypeScript suppression', '<module>');
    }
  }
  return allowed;
}

function memberName(expression) {
  if (ts.isPropertyAccessExpression(expression)) return expression.name.text;
  if (ts.isElementAccessExpression(expression) && ts.isStringLiteral(expression.argumentExpression)) {
    return expression.argumentExpression.text;
  }
  return ts.isIdentifier(expression) ? expression.text : undefined;
}

function contains(node, predicate) {
  return predicate(node) || ts.forEachChild(node, child => contains(child, predicate) || undefined);
}

function recursiveTimeout(node, owner, tree) {
  const [callback, interval] = node.arguments;
  if (!owner?.body || !callback || !interval ||
      !(ts.isNumericLiteral(interval) || ts.isIdentifier(interval) || ts.isPropertyAccessExpression(interval))) return false;
  const binding = ts.isVariableDeclaration(owner.parent) ? owner.parent.name : owner.name;
  if (!binding) return false;
  const name = binding.getText(tree);
  const callsOwner = candidate => ts.isCallExpression(candidate) && candidate.expression.getText(tree) === name;
  if (callback.getText(tree) !== name && !(ts.isFunctionLike(callback) && contains(callback, callsOwner))) return false;
  const readsVisibility = item => ts.isPropertyAccessExpression(item) &&
    ['hidden', 'visibilityState'].includes(item.name.text) &&
    /^(?:(?:window|globalThis)\.)?document$/.test(item.expression.getText(tree));
  for (let parent = node.parent; parent !== owner; parent = parent.parent) {
    if (ts.isIfStatement(parent) && contains(parent.expression, readsVisibility) ||
        ts.isConditionalExpression(parent) && contains(parent.condition, readsVisibility)) return false;
  }
  return !ts.isBlock(owner.body) || !owner.body.statements.some(statement =>
    statement.end <= node.pos && ts.isIfStatement(statement) &&
    contains(statement.expression, readsVisibility) &&
    (ts.isReturnStatement(statement.thenStatement) ||
     ts.isBlock(statement.thenStatement) && ts.isReturnStatement(statement.thenStatement.statements.at(-1) ?? statement)));
}

function declarationPath(node, tree) {
  const names = [];
  for (let owner = node; owner && owner !== tree; owner = owner.parent) {
    if (ts.isVariableDeclaration(owner) || ts.isFunctionLike(owner) || ts.isClassLike(owner) ||
        ts.isPropertyAssignment(owner) || ts.isPropertyDeclaration(owner)) {
      if (ts.isConstructorDeclaration(owner)) names.push('constructor');
      else if (owner.name) names.push(owner.name.getText(tree));
    }
  }
  return names.reverse().join(' > ') || '<module>';
}

function checkScript(relative, source, kind, offset, reportAt, comments) {
  const tree = ts.createSourceFile(relative, source, ts.ScriptTarget.Latest, true, kind);
  comments.push(...commentsIn(tree, source).map(([position, body]) => [offset + position, body]));
  for (const diagnostic of tree.parseDiagnostics) {
    reportAt('errors', offset + diagnostic.start, 'TYPESCRIPT_SYNTAX', ts.flattenDiagnosticMessageText(diagnostic.messageText, ' '));
  }
  const tests = relative.split('/').includes('tests') || /\.(?:test|spec)\.[^.]+$/.test(relative);
  const publicEntry = /^sdk\/frontend\/(?:src\/)?index\.[^.]+$/.test(relative);
  const adapter = /^(?:adapter-runtime\/|plugins\/specialized\/[^/]+\/adapter\/)/.test(relative)
    && !relative.endsWith('/strict-jsonc.js');
  const emit = (severity, node, rule, message) => reportAt(severity, offset + node.getStart(tree), rule, message, declarationPath(node, tree));

  function visit(node, owner, depth, inWhile) {
    if (ts.isFunctionLike(node)) {
      owner = node;
      depth = 0;
      inWhile = false;
      if (!tests && !relative.startsWith('sdk/frontend/')) {
        for (const parameter of node.parameters) {
          if (parameter.initializer) emit('errors', parameter, 'LLM_NO_DEFAULT_PARAMETERS', 'Explicit function argument required');
        }
      }
    }
    if (controls.has(node.kind) && !(ts.isIfStatement(node) && ts.isIfStatement(node.parent) && node.parent.elseStatement === node)) {
      depth++;
      if (depth === 5) emit('debt', node, 'LLM_MAX_NESTING_DEPTH', 'Control flow exceeds four levels');
    }
    if (ts.isWhileStatement(node)) inWhile = true;
    if (ts.isCallExpression(node)) {
      const method = memberName(node.expression);
      if (!tests && (method === 'setInterval' || (method === 'setTimeout' && recursiveTimeout(node, owner, tree)))) {
        emit('errors', node, 'PERF_NO_FRONTEND_POLLING', 'Avoid fixed-interval frontend polling');
      }
      if (adapter && inWhile && ['charAt', 'charCodeAt'].includes(method)) {
        emit('errors', node, 'PERF_NO_JINT_CHAR_JSON_SCAN', 'Use bounded JSON parsing instead of scanning character by character');
      }
      if (tests && /^(?:vi|jest)(?:\.mock|\[['"]mock['"]\])$/.test(node.expression.getText(tree))) {
        emit('errors', node, 'TEST_NO_MOCK_FRAMEWORKS', 'Use real dependencies in frontend tests');
      }
    }
    if (tests && ts.isStringLiteral(node) && /^sinon(?:\/|$)/.test(node.text) &&
        (ts.isImportDeclaration(node.parent) || ts.isExternalModuleReference(node.parent) ||
        (ts.isCallExpression(node.parent) && ['require', 'import'].includes(node.parent.expression.getText(tree))))) {
      emit('errors', node, 'TEST_NO_MOCK_FRAMEWORKS', 'Sinon is forbidden in frontend tests');
    }
    if (ts.isCatchClause(node) && !node.block.statements.length) {
      emit('errors', node, 'LLM_NO_SILENT_CATCH', 'Handle or justify the empty catch');
    }
    if (!publicEntry && ts.isExportDeclaration(node) && node.moduleSpecifier && !node.exportClause) {
      emit('errors', node, 'LLM_NO_BARREL_REEXPORT', 'Use explicit exports outside public entry points');
    }
    ts.forEachChild(node, child => visit(child, owner, depth, inWhile));
  }
  visit(tree, undefined, 0, false);
}

function check(file, relative) {
  report.files++;
  const source = fs.readFileSync(file, 'utf8');
  const starts = [0];
  for (const match of source.matchAll(/\n/g)) starts.push(match.index + 1);
  const lineAt = offset => {
    let lo = 0;
    let hi = starts.length;
    while (hi - lo > 1) {
      const middle = (lo + hi) >> 1;
      if (offset < starts[middle]) hi = middle;
      else lo = middle;
    }
    return lo + 1;
  };
  const add = (severity, line, rule, message, symbol) =>
    report[severity].push({ path: relative, line, rule, message, symbol });
  const pending = [];
  const comments = [];
  const reportAt = (severity, offset, rule, message, symbol) => pending.push([severity, lineAt(offset), rule, message, symbol]);
  if (file.endsWith('.vue')) {
    const vue = require(path.join(path.resolve(options.modules), '@vue/compiler-sfc'));
    const { descriptor, errors } = vue.parse(source, { filename: relative });
    for (const error of errors) reportAt('errors', error.loc?.start.offset ?? 0, 'VUE_SYNTAX', error.message ?? String(error), '<module>');
    const scripts = [descriptor.script, descriptor.scriptSetup].filter(Boolean);
    for (const script of scripts) {
      checkScript(relative, script.content, kinds.get('.' + (script.lang ?? 'js')) ?? ts.ScriptKind.TS,
        script.loc.start.offset, reportAt, comments);
    }
    for (const match of source.matchAll(/<!--([\s\S]*?)-->/g)) {
      if (!scripts.some(script => script.loc.start.offset <= match.index && match.index < script.loc.end.offset)) {
        comments.push([match.index, match[1]]);
      }
    }
  } else {
    checkScript(relative, source, kinds.get(path.extname(file)), 0, reportAt, comments);
  }
  const allowed = commentRules(comments, lineAt, add);
  for (const item of pending) {
    if (item[2].endsWith('_SYNTAX') || !allowed(item[1], item[2])) add(...item);
  }
}

function walk(folder) {
  for (const entry of fs.readdirSync(folder, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) {
    if (excluded.has(entry.name) || entry.isSymbolicLink()) continue;
    const file = path.join(folder, entry.name);
    if (entry.isDirectory()) walk(file);
    else if (!visited.has(file) && !entry.name.includes('.generated.') &&
             (kinds.has(path.extname(file)) || file.endsWith('.vue'))) {
      visited.add(file);
      check(file, path.relative(root, file).split(path.sep).join('/'));
    }
  }
}

const scanRoots = [];
for (const include of options.include ?? ['.']) {
  const folder = path.resolve(root, include);
  const relative = path.relative(root, folder);
  if (path.isAbsolute(relative) || relative.split(path.sep).includes('..')) throw Error('Include must be inside --root');
  scanRoots.push(relative.split(path.sep).join('/'));
  walk(folder);
}
function applyBaseline() {
  const file = baseline ?? updateBaseline;
  if (file === undefined) return 0;
  const document = baseline !== undefined || fs.existsSync(file)
    ? JSON.parse(fs.readFileSync(file, 'utf8'))
    : { format: 'nexus.lint-baseline', version: 1, engines: {} };
  if (document.format !== 'nexus.lint-baseline' || document.version !== 1) {
    throw Error(`Unsupported lint baseline: ${file}`);
  }
  const fields = ['rule', 'path', 'symbol'];
  const keyOf = item => JSON.stringify(fields.map(field => item[field]));
  const counts = new Map();
  for (const item of report.debt) {
    const key = keyOf(item);
    const entry = counts.get(key) ?? { rule: item.rule, path: item.path, symbol: item.symbol, count: 0 };
    entry.count++;
    counts.set(key, entry);
  }
  if (updateBaseline !== undefined) {
    document.engines.frontend = [...counts.values()].sort((a, b) => {
      for (const field of fields) {
        if (a[field] < b[field]) return -1;
        if (a[field] > b[field]) return 1;
      }
      return 0;
    });
    fs.writeFileSync(file, JSON.stringify(document, null, 2) + '\n');
    return 0;
  }
  const entries = (document.engines.frontend ?? []).filter(entry =>
    scanRoots.some(folder => !folder || entry.path.startsWith(folder + '/')));
  const limits = new Map(entries.map(entry => [keyOf(entry), entry.count]));
  const seen = new Map();
  report.debt = report.debt.filter(item => {
    const key = keyOf(item);
    const occurrence = (seen.get(key) ?? 0) + 1;
    seen.set(key, occurrence);
    const limit = limits.get(key) ?? 0;
    if (occurrence <= limit) return true;
    report.errors.push({ ...item, message: `${item.message} (exceeds lint baseline: actual ${counts.get(key).count} > baseline ${limit})` });
    return false;
  });
  return [...limits].filter(([key, limit]) => (counts.get(key)?.count ?? 0) < limit).length;
}

report.staleBaselineCount = applyBaseline();
if (report.errors.length || (options['strict-debt'] && report.debt.length)) report.status = 'FAIL';
const json = JSON.stringify(report, null, 2) + '\n';
if (options.output) fs.writeFileSync(options.output, json);
else process.stdout.write(json);
process.exitCode = Number(report.status === 'FAIL');
