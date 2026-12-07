const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');
const modules = path.dirname(process.env.NEXUS_FRONTEND_TYPESCRIPT);
const ts = require(process.env.NEXUS_FRONTEND_TYPESCRIPT);
const vue = require(path.join(modules, 'vue'));
const { parse, compileScript } = require(path.join(modules, 'vue/compiler-sfc'));
const source = path.resolve(__dirname, '../../apps/web/src');
const id = '7d5ae050-3133-4873-837b-6c39358f53a3';
const endpoint = '/control/v1/automation/scripts/' + id + '/icon';
const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAADAAAAAwCAAAAAByaaZbAAAAGUlEQVR4nO3BgQAAAADDoPlT3+AEVQEA8AwJMAAB6TBqdgAAAABJRU5ErkJggg==', 'base64');
const icon = () => new Response(png, { headers: { 'Content-Type': 'image/png' } });
const flush = async () => { await new Promise(resolve => setImmediate(resolve)); await vue.nextTick(); };

function node(tag, text = '') { return { tag, text, children: [], props: {} }; }
function textContent(element) { return element.text + element.children.map(textContent).join(''); }
function find(parent, predicate) {
  if (predicate(parent)) return parent;
  for (const child of parent.children) {
    const match = find(child, predicate);
    if (match) return match;
  }
}
function remove(child) {
  if (child.parent) child.parent.children.splice(child.parent.children.indexOf(child), 1);
  child.parent = undefined;
}
const renderer = vue.createRenderer({
  createElement: tag => node(tag), createText: text => node('#text', text), createComment: () => node('#comment'),
  setText: (child, text) => { child.text = text; },
  setElementText: (child, text) => { child.text = text; child.children = []; },
  patchProp: (child, key, _previous, value) => { child.props[key] = value; },
  insert(child, parent, anchor = null) {
    remove(child);
    child.parent = parent;
    parent.children.splice(anchor ? parent.children.indexOf(anchor) : parent.children.length, 0, child);
  },
  remove, parentNode: child => child.parent,
  nextSibling: child => child.parent?.children[child.parent.children.indexOf(child) + 1]
});

function fixture(context, { kind = 'scripts', respond = icon, dimensions = [48, 48], decode = async () => {} } = {}) {
  const requests = [], urls = [], revoked = [], closed = [], errors = [];
  const mocks = {
    vue,
    'control/extension-icons': { loadedExtensionIcon: () => undefined, clearExtensionIcons() {} },
    'control/extensions': {},
    'extensions/ExtensionOutlet.vue': { default: {}, useSurfaceAvailability: () => vue.ref(false) },
    'pages/AccountAvatar.vue': { default: {} },
    'pages/execution-plan': { completionLabels: {} },
    'control/extension-metadata': {}
  };
  const loaded = new Map();
  const globals = {
    AbortController, AbortSignal, Blob, Headers, Map, URL: class extends URL {
      static createObjectURL(blob) { assert.equal(blob.type, 'image/png'); return 'blob:script-' + urls.push(blob); }
      static revokeObjectURL(url) { revoked.push(url); }
    },
    async createImageBitmap() {
      await decode();
      return { width: dimensions[0], height: dimensions[1], close() { closed.push(true); } };
    }
  };
  function load(relative) {
    if (Object.hasOwn(mocks, relative)) return mocks[relative];
    if (loaded.has(relative)) return loaded.get(relative);
    const filename = path.join(source, relative + (relative.endsWith('.vue') ? '' : '.ts'));
    let input = fs.readFileSync(filename, 'utf8');
    if (relative.endsWith('.vue')) {
      const { descriptor } = parse(input, { filename });
      input = compileScript(descriptor, { id: 'automation-rows', inlineTemplate: true,
        templateOptions: { compilerOptions: { isCustomElement: tag => tag.startsWith('nexus-') } } }).content;
    }
    const { outputText } = ts.transpileModule(input, { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } });
    const exports = {};
    vm.runInNewContext(outputText, { ...globals, exports, require: name => load(
      name.startsWith('.') ? path.posix.normalize(path.posix.join(path.posix.dirname(relative), name)) : name
    ) }, { filename });
    loaded.set(relative, exports);
    return exports;
  }
  const { ControlClient } = load('control/client');
  const client = new ControlClient('http://fixture.invalid', (url, options) => {
    requests.push({ path: url.pathname + url.search, signal: options.signal, cache: options.cache });
    return respond(requests.length);
  });
  const script = { id, kind: 'generic', name: '通用', rootId: 'root', executable: { rootId: 'root', relative: 'first.exe' },
    limits: {}, judgement: { language: 'keywords', successKeywords: [], failureKeywords: [] } };
  const queue = { id: 'queue', name: '队列', scriptIds: [id], completionAction: 'none' };
  const snapshot = { catalogRevision: 1, revisions: [{ kind: 'script', id, revision: 1 }],
    roots: [{ id: 'root', path: 'D:/Scripts/First' }],
    bundle: { scripts: [script], queues: [queue], users: [], schedules: [], bindings: [] } };
  const access = { instanceId: 'first', capabilities: ['automation.read'] };
  const state = vue.reactive({ page: kind, automation: snapshot, capabilities: access });
  const store = { client, state, can: () => true, report: error => errors.push(error) };
  const Rows = load('pages/AutomationRows.vue').default;
  const preparation = load('app/script-icon-preparation').startScriptIconPreparation(store);
  const root = node('root');
  const app = renderer.createApp({ render: () => vue.h(Rows, {
    kind, rows: state.automation.bundle[kind], bundle: state.automation.bundle, store, visible: true, locked: false,
    summaries: new Map(), summaryNow: 0, onError: store.report
  }) });
  app.config.errorHandler = store.report;
  app.mount(root);
  context.after(() => { app.unmount(); preparation.dispose(); });
  const avatar = () => find(root, child => typeof child.props.class === 'string' && child.props.class.split(' ').includes('script-avatar'));
  return { client, state, snapshot, script, access, requests, urls, revoked, closed, errors, preparation, avatar,
    image: () => find(root, child => child.tag === 'img')?.props.src };
}

for (const kind of ['scripts', 'queues']) {
  test(kind + ' cards repaint their memoized avatar when a generic PNG arrives', async context => {
    let deliver;
    const f = fixture(context, { kind, respond: () => new Promise(resolve => { deliver = resolve; }) });
    await f.preparation.ready;
    assert.equal(f.requests[0]?.path, endpoint);
    assert.equal(f.requests[0].cache, 'no-store');
    assert.equal(f.image(), undefined);
    deliver(icon());
    await flush();
    assert.equal(f.image(), 'blob:script-1');
    assert.equal(f.closed.length, 1);
    assert.deepEqual(f.errors, []);
  });
}

test('a 204 keeps the grapheme fallback and is cached without reporting errors', async context => {
  const f = fixture(context, { respond: () => new Response(null, { status: 204 }) });
  await flush();
  assert.equal(f.requests[0]?.path, endpoint);
  assert.equal(textContent(f.avatar()), '通');
  assert.equal(f.image(), undefined);
  f.state.page = 'users';
  await flush();
  f.state.page = 'scripts';
  await flush();
  assert.equal(f.requests.length, 1);
  assert.deepEqual(f.errors, []);
});

test('saving the executable or moving its root refreshes the URL and deletion releases it', async context => {
  const f = fixture(context, { kind: 'queues' });
  await flush();
  assert.equal(f.image(), 'blob:script-1');
  const bundle = { ...f.snapshot.bundle, scripts: [{ ...f.script, executable: { rootId: 'root', relative: 'new.exe' } }] };
  f.state.automation = { ...f.snapshot, revisions: [{ kind: 'script', id, revision: 2 }], bundle };
  await flush();
  assert.equal(f.image(), 'blob:script-2');
  assert.deepEqual(f.revoked, ['blob:script-1']);
  f.state.automation = { ...f.state.automation, roots: [{ id: 'root', path: 'D:/Scripts/Second' }] };
  await flush();
  assert.equal(f.image(), 'blob:script-3');
  assert.deepEqual(f.requests.map(request => request.path), [endpoint, endpoint, endpoint]);
  f.state.automation = { ...f.snapshot, bundle: { ...f.snapshot.bundle, scripts: [] } };
  await flush();
  assert.equal(f.image(), undefined);
  assert.deepEqual(f.revoked, ['blob:script-1', 'blob:script-2', 'blob:script-3']);
});

test('instance changes, authentication and disconnect release URLs and cancel stale requests', async context => {
  let deliver;
  const f = fixture(context, { respond: count => count === 2 ? new Promise(resolve => { deliver = resolve; }) : icon() });
  await flush();
  assert.equal(f.image(), 'blob:script-1');
  f.state.capabilities = { ...f.access, instanceId: 'second' };
  await flush();
  assert.deepEqual(f.revoked, ['blob:script-1']);
  assert.equal(f.image(), undefined);
  f.client.authenticate('refreshed');
  assert.equal(f.requests[1].signal.aborted, true);
  deliver(icon());
  f.state.capabilities = { ...f.access, instanceId: 'second' };
  await flush();
  assert.equal(f.image(), 'blob:script-2');
  f.state.feedError = 'disconnected';
  await flush();
  assert.equal(f.image(), undefined);
  assert.deepEqual(f.revoked, ['blob:script-1', 'blob:script-2']);
  assert.deepEqual(f.errors, []);
});

test('disposing preparation aborts reads and closes a bitmap that finishes decoding later', async context => {
  let finish;
  const f = fixture(context, { decode: () => new Promise(resolve => { finish = resolve; }) });
  await flush();
  assert.equal(typeof finish, 'function');
  f.preparation.dispose();
  assert.equal(f.requests[0].signal.aborted, true);
  finish();
  await flush();
  assert.equal(f.closed.length, 1);
  assert.equal(f.urls.length, 0);
  assert.equal(textContent(f.avatar()), '通');
});

for (const [name, respond, dimensions] of [
  ['wrong content type', () => new Response(png, { headers: { 'Content-Type': 'image/x-icon' } })],
  ['wrong PNG signature', () => new Response('invalid PNG', { headers: { 'Content-Type': 'image/png' } })],
  ['over 256 KiB', () => new Response(new Uint8Array(256 * 1024 + 1), { headers: { 'Content-Type': 'image/png' } })],
  ['wrong declared dimensions', () => {
    const wrongSize = Buffer.from(png);
    wrongSize.writeUInt32BE(49, 16);
    return new Response(wrongSize, { headers: { 'Content-Type': 'image/png' } });
  }],
  ['wrong decoded dimensions', icon, [48, 49]],
  ['failed request', () => new Response(null, { status: 404 })]
]) {
  test(name + ' silently leaves the fallback', async context => {
    const f = fixture(context, { respond, dimensions });
    await flush();
    assert.equal(f.requests[0]?.path, endpoint);
    assert.equal(textContent(f.avatar()), '通');
    assert.equal(f.urls.length, 0);
    assert.equal(f.closed.length, dimensions ? 1 : 0);
    assert.deepEqual(f.errors, []);
  });
}
