import { createApp, h, nextTick, shallowRef } from 'vue';
import { createStore } from '../src/app/store';
import { ControlClient } from '../src/control/client';
import type { AutomationBundle, ControlAutomationChange } from '../src/control/wire.generated';
import type { StorageStatus } from '../src/control/models';
import SettingsDiagnostics from '../src/pages/SettingsDiagnostics.vue';
import ScriptFields from '../src/pages/ScriptFields.vue';
import { AutomationCommands, AutomationEditor, AutomationSave, automationSession } from '../src/pages/automation-editor';
import { scriptPathKey } from '../src/pages/script-paths';
export { cardLayout } from './card-layout';
export { accountExecutionRevision, retryAttemptOrdinals } from './review-regressions';

const instanceId = 'browser-fixture';
function check(condition: unknown, message: string): asserts condition {
  if (!condition) throw new Error(message);
}
async function until(condition: () => unknown) {
  const deadline = performance.now() + 3000;
  while (!condition()) {
    check(performance.now() < deadline, 'Timed out waiting for a fixture response');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}
const emptyDatabase = { reason: undefined, preservedDatabase: undefined };
function status(storage: StorageStatus) {
  return { instanceId, storage, processId: 1, hostVersion: '0.18.0', admission: 'ready',
    currentWebPort: null, pendingOperations: 0, execution: {}, scheduling: {} };
}

export async function diagnostics() {
  let storage: StorageStatus = { mode: 'repair', localActions: true, database: emptyDatabase,
    diagnostics: [{ fileName: 'interface.json', line: 17, code: 'config_json_invalid' }] };
  let doctorReads = 0, statusReads = 0;
  const opened: string[] = [];
  const client = new ControlClient(location.origin, async (input, init) => {
    switch (new URL(String(input)).pathname) {
      case '/control/v1/doctor':
        doctorReads++;
        return Response.json({ admission: 'ready', capturedAtUtc: '2026-12-04T01:00:00Z', details: {
          installedExtensionCount: 0, frameworkVersion: '10.0', processArchitecture: 'X64',
          checks: [{ id: 'host.version', status: 'pass', code: 'host.current', count: null }]
        } });
      case '/control/v1/status':
        statusReads++;
        return Response.json(status(storage));
      case '/control/v1/runtime/storage/open':
        opened.push(JSON.parse(String(init?.body)).kind);
        return Response.json({ opened: true });
      default: throw new Error('Unexpected diagnostics request');
    }
  });
  const store = createStore(client);
  store.state.capabilities = { instanceId, hostVersion: '0.18.0',
    capabilities: ['control.doctor.read', 'configuration.repair'] };
  store.state.status = status(storage);
  const mount = document.body.appendChild(document.createElement('div'));
  mount.style.setProperty('--border', '#888');
  const app = createApp(() => h(SettingsDiagnostics, { store, visible: true }));
  app.mount(mount);
  const count = (state: string) => mount.querySelector(`.diagnostic-totals [data-status="${state}"] dd`)?.textContent;
  const badge = () => mount.querySelector('.diagnostic-title nexus-badge')?.getAttribute('label');
  const finding = () => mount.querySelector('.diagnostic-priority')?.textContent || '';
  const button = (label: string) => {
    const element = [...mount.querySelectorAll<HTMLElement>('button, nexus-button')]
      .find(button => button.textContent?.trim() === label);
    check(element, 'Missing button: ' + label);
    return element;
  };
  const recovery = () => [...mount.querySelectorAll('details')].find(item => item.textContent?.includes('数据与恢复'));
  try {
    await until(() => count('pass') === '1');
    check(count('fail') === '1' && badge() === '存在失败', 'Configuration failures affect the overview');
    for (const text of ['interface.json', '第 17 行', 'config_json_invalid', '手动重启或重载页面']) {
      check(finding().includes(text) && recovery()?.textContent?.includes(text), 'Missing configuration finding: ' + text);
    }
    const labels = ['打开数据目录', '打开配置目录', '打开宿主日志目录'];
    const buttons = [...mount.querySelectorAll('nexus-button')];
    check(buttons.length === 3 && buttons.every((item, index) =>
      item.textContent?.trim() === labels[index] && item.closest('footer')?.parentElement === mount.firstElementChild),
    'Only the three authorized directory buttons appear in the card footer');
    const footer = mount.querySelector('footer')!;
    const actionEdge = buttons.at(-1)!.getBoundingClientRect().right;
    check(Math.abs(actionEdge - footer.getBoundingClientRect().right) <= 1 &&
      getComputedStyle(footer).borderBlockStartWidth === '1px',
    'The directory actions align at the end below a divider');
    for (const label of labels) button(label).click();
    await until(() => opened.length === 3);
    check(opened.join(',') === 'data,config,logs', 'Each directory button opens its intended resource');
    for (const preservedDatabase of ['nexus.db.corrupt.20261204', undefined]) {
      const reason = preservedDatabase ? 'database_corrupt' : 'database_missing';
      storage = { mode: 'recovery', localActions: false, diagnostics: [], database: { reason, preservedDatabase } };
      const previous = [doctorReads, statusReads];
      button('刷新诊断').click();
      await until(() => store.state.status?.storage?.database.reason === reason);
      await nextTick();
      check(doctorReads === previous[0]! + 1 && statusReads === previous[1]! + 1, 'Refresh reads both endpoints once');
      check(count('fail') === '0' && count('warn') === '1' && badge() === '需关注', 'Database recovery replaces the configuration failure');
      for (const text of [reason, '用户资产仍保存在数据目录中', '自动调度与通知已暂停', '/control/v1/runtime/storage/confirm-recovery', '{"confirm":true}', '手动重启或重载页面']) {
        check(finding().includes(text) && recovery()?.textContent?.includes(text), 'Missing database finding: ' + text);
      }
      check(preservedDatabase ? finding().includes(preservedDatabase) : !finding().includes('原数据库已改名保全'),
        'The preserved filename is shown when available');
      check(!mount.querySelector('footer'), 'Remote status omits the directory action footer');
    }
    storage = { mode: 'ready', localActions: true, diagnostics: [], database: emptyDatabase };
    store.state.capabilities.capabilities = ['control.doctor.read'];
    button('刷新诊断').click();
    await until(() => badge() === '正常');
    check(count('pass') === '2' && !finding() && !mount.querySelector('footer'), 'Ready storage counts as passed and repair permission gates the footer');
  } finally { app.unmount(); mount.remove(); store.dispose(); }
}

type Script = AutomationBundle['scripts'][number];
const expectedFields = [
  ['脚本根目录', 'D:\\Fixtures\\Scripts'],
  ['脚本主程序路径', 'D:\\Fixtures\\Scripts\\runner.exe'],
  ['脚本启动参数', '--profile "Daily Run"'],
  ['配置文件路径/文件夹', 'D:\\Fixtures\\Scripts\\settings.json'],
  ['日志路径', 'D:\\Fixtures\\Scripts\\logs\\*.log']
] as const;

export async function scriptDrafts() {
  const client = new ControlClient(location.origin, async (input, init) => {
    check(String(input).endsWith('/scripts/root'), 'Unexpected script request');
    const { rootPath } = JSON.parse(String(init?.body));
    return Response.json({ rootPath, isDirectory: true });
  });
  const store = createStore(client);
  store.state.capabilities = { instanceId, hostVersion: '0.18.0',
    capabilities: ['automation.read', 'automation.write'] };
  store.state.automation = { catalogRevision: 1, roots: [], revisions: [], bundle: {
    format: 'nexus.automation.bundle', version: 1, exportKind: 'definitions', bundleId: crypto.randomUUID(),
    createdAt: new Date().toISOString(), roots: [], scripts: [], users: [], bindings: [], queues: [], schedules: [], emulatorGroups: [], emulatorInstances: [], attachments: []
  } };
  let submitted: ControlAutomationChange | undefined;
  store.writeCatalog = async body => {
    check(body.format === 'nexus.control.automation-change', 'Expected a script save');
    submitted = body;
  };
  store.refreshCatalog = async accepted => {
    check(submitted, 'Missing submitted script');
    const catalog = store.state.automation!;
    store.state.automation = {
      ...catalog, catalogRevision: accepted,
      roots: submitted.roots.map(({ id, path }) => ({ id, path, revision: 1 })),
      bundle: { ...catalog.bundle, scripts: submitted.scripts.map(item => item.value) }
    };
  };
  const session = automationSession(store, 'scripts');
  const editor = new AutomationEditor(store, () => 'scripts', session);
  const commands = new AutomationCommands(store, session, () => { editor.editing.value = false; });
  const save = new AutomationSave(store, editor, session, commands);
  editor.createScript();
  const model = shallowRef(editor.draft.value as Script);
  const key = scriptPathKey(model.value.id);
  const mount = document.body.appendChild(document.createElement('div'));
  const app = createApp(() => h(ScriptFields, { store, modelValue: model.value }));
  app.mount(mount);
  const field = (name: string) => {
    const item = mount.querySelector<HTMLElement & { value: string; disabled: boolean }>(`[aria-label="${name}"]`);
    check(item, 'Missing script field: ' + name);
    return item;
  };
  const enter = (name: string, value: string) => field(name).dispatchEvent(new CustomEvent('nexus-change', { detail: { value } }));
  const assertFields = () => {
    for (const [name, value] of expectedFields) check(field(name).value === value, 'Incorrect reopened field: ' + name);
  };
  const open = async () => {
    editor.edit(store.state.automation!.bundle.scripts[0]);
    model.value = editor.draft.value as Script;
    await nextTick();
    assertFields();
    await until(() => !field('脚本主程序路径').disabled);
  };
  try {
    enter(...expectedFields[0]);
    await until(() => !field('脚本主程序路径').disabled);
    for (const [name, value] of expectedFields.slice(1)) enter(name, value);
    await save.save();
    check(submitted && !editor.editing.value && mount.querySelector('.script-fields'), 'Saved while the old form remains mounted');
    check(!store.drafts.has(key), 'The leaving form must not recreate the saved path draft');
    await open();
    enter('脚本启动参数', '--cancelled');
    editor.discard();
    check(!store.drafts.has(key), 'Discard removes the path draft while the form is mounted');
    await open();
    editor.editing.value = false;
    editor.releasePristine();
    check(!store.drafts.has(key), 'Closing a pristine form releases the path draft');
    await open();
  } finally { app.unmount(); mount.remove(); store.dispose(); }
}
