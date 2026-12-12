import { afterEach, beforeAll, expect, test } from 'vitest';
import { createApp, h, nextTick, ref, type VNode } from 'vue';
import type { UiElement } from '@nexuspipeline/extension-sdk';
import { createStore } from '../../apps/web/src/app/store';
import { errorMessage, locale } from '../../apps/web/src/app/locale';
import { ControlClient, objectValue } from '../../apps/web/src/control/client';
import { ControlReads } from '../../apps/web/src/control/control-reads';
import { extensionList, type ExtensionState } from '../../apps/web/src/control/extensions';
import type { AutomationBundle } from '../../apps/web/src/control/wire.generated';
import FormSelect from '../../apps/web/src/components/FormSelect';
import { validateForm } from '../../apps/web/src/components/form-validation';
import { registerElements } from '../../apps/web/src/ui/register-elements';
import DispatchPage from '../../apps/web/src/pages/DispatchPage.vue';
import GameFields from '../../apps/web/src/pages/GameFields.vue';
import QueueFields from '../../apps/web/src/pages/QueueFields.vue';
import AutomationExchange from '../../apps/web/src/pages/AutomationExchange.vue';
import ScriptFields from '../../apps/web/src/pages/ScriptFields.vue';
import SettingsUpdates from '../../apps/web/src/pages/SettingsUpdates.vue';
import ScriptTypes from '../../apps/web/src/pages/ScriptTypes.vue';
import { useScriptTypes } from '../../apps/web/src/pages/script-types';
import { scriptPaths } from '../../apps/web/src/pages/script-paths';
import { AutomationCommands, AutomationEditor, AutomationSave, automationSession } from '../../apps/web/src/pages/automation-editor';
import { clearExtensionIcons } from '../../apps/web/src/control/extension-icons';
import { FrontendRegistry, registryKey } from '../../apps/web/src/extensions/frontend-registry';
import '../../apps/web/src/pages/automation-messages';

const cleanup: (() => void)[] = [];
const extension: ExtensionState = {
  extensionId: 'maa-framework', kind: 'managed-code', installedRevision: 1,
  isInstalled: true, desiredEnabled: true, activationId: 'active', unavailableReason: null,
  capabilities: ['task.adapt', 'source.compile', 'execution.drive']
};
const catalog = { hasReleaseTrust: true, items: [extension] };
const rootId = '50000000-0000-0000-0000-000000000001';
const script: AutomationBundle['scripts'][number] = {
  id: '10000000-0000-0000-0000-000000000001', order: 0, name: 'Fixture script', kind: 'generic', rootId,
  executable: { rootId, relative: 'runner.exe' }, arguments: [], configurationPaths: [], logPaths: [], adapterResources: [],
  limits: { maximumAttempts: 1, stallTimeoutSeconds: 30, totalTimeoutSeconds: 120 },
  judgement: { language: 'keywords', successKeywords: [], failureKeywords: [] }, updateConfigurationAtFinish: true
};

beforeAll(() => registerElements(customElements));
afterEach(() => {
  for (const dispose of cleanup.splice(0).reverse()) dispose();
  clearExtensionIcons();
  document.querySelector('nexus-toast')?.dispatchEvent(new CustomEvent('nexus-close'));
  locale.value = 'zh-CN';
  document.documentElement.lang = 'zh-CN';
});

function storeFor(send: typeof fetch) {
  const store = createStore(new ControlClient(location.origin, send));
  cleanup.push(() => store.dispose());
  store.state.capabilities = { instanceId: crypto.randomUUID(), hostVersion: 'fixture', capabilities: [
    'extensions.read', 'automation.read', 'automation.declare', 'automation.write',
    'configuration.read', 'execution.preview', 'execution.start'
  ] };
  store.state.automation = {
    catalogRevision: 1, revisions: [], roots: [{ id: rootId, revision: 1, path: 'D:/script-project-editor/fixture' }],
    bundle: { format: 'nexus.automation.bundle', version: 1, exportKind: 'definitions',
      bundleId: crypto.randomUUID(), createdAt: new Date().toISOString(),
      roots: [{ id: rootId, name: 'Root', kind: 'script' }], scripts: [script],
      users: [], bindings: [], queues: [], schedules: [], emulatorGroups: [], emulatorInstances: [], attachments: [] }
  };
  return store;
}

function mount(render: () => VNode): HTMLElement {
  const holder = document.createElement('section');
  document.body.append(holder);
  const app = createApp({ render }).component('FormSelect', FormSelect);
  app.provide(registryKey, new FrontendRegistry({ locale: locale.value, appearance: 'light', translate: (_id, key) => key }, undefined));
  app.mount(holder);
  cleanup.push(() => { app.unmount(); holder.remove(); });
  return holder;
}

test('adopted directory survives preparation invalidation', async () => {
  const response = Promise.withResolvers<unknown>();
  const requests: string[] = [];
  const reads = new ControlReads(path => { requests.push(path); return response.promise; });
  const signal = new AbortController().signal;
  const prepared = reads.prepare('/control/v1/extensions', signal, objectValue, 'scope');
  const adopted = reads.readDirectory('extensions', 'scope', true, objectValue, signal);
  reads.invalidatePrepared();
  response.resolve({ ready: true });
  await expect(adopted).resolves.toEqual({ ready: true });
  await expect(prepared).resolves.toEqual({ ready: true });
  await expect(reads.readDirectory('extensions', 'scope', true, objectValue, signal)).resolves.toEqual({ ready: true });
  expect(requests).toEqual(['/control/v1/extensions']);
});

test('ScriptTypes opens while a prepared directory read is in flight', async () => {
  const directory = Promise.withResolvers<Response>();
  const store = storeFor(async input => new URL(String(input)).pathname.endsWith('/extensions')
    ? directory.promise : new Response(null, { status: 204 }));
  const prepared = store.prepareEditorDirectory('extensions', extensionList, new AbortController().signal);
  const holder = mount(() => h({
    setup() {
      const { choices, loading, error } = useScriptTypes(store, () => true);
      return () => h(ScriptTypes, { choices: choices.value, loading: loading.value, error: error.value, canDeclare: true });
    }
  }));
  store.client.invalidatePrepared();
  directory.resolve(Response.json(catalog));
  await prepared;
  await expect.poll(() => holder.querySelectorAll('.type-choice').length).toBe(2);
  expect(holder.querySelector('nexus-toast')).toBeNull();
});

test('maa-framework creation and editing use the project driver flow', async () => {
  const calls: string[] = [];
  const store = storeFor(async (input, init) => {
    const path = new URL(String(input)).pathname;
    calls.push(path);
    if (path.endsWith('/root')) return Response.json({ ...JSON.parse(String(init?.body)), isDirectory: true });
    if (path.endsWith('/extensions')) return Response.json(catalog);
    return Response.json({ code: 'request_invalid' }, { status: 400 });
  });
  const editor = new AutomationEditor(store, () => 'scripts', automationSession(store, 'scripts'));
  editor.createScript(extension.extensionId);
  const holder = mount(() => h(ScriptFields, { store, scriptType: extension, modelValue: editor.draft.value as typeof script }));
  holder.querySelector('nexus-path-picker')!.dispatchEvent(new CustomEvent('nexus-change', {
    detail: { value: 'D:/script-project-editor/fixture' }
  }));
  await expect.poll(() => calls.includes('/control/v1/automation/scripts/root')).toBe(true);
  expect(holder.querySelectorAll('nexus-path-picker').length).toBeGreaterThanOrEqual(3);
  editor.edit({ ...script, kind: 'specialized', extensionId: extension.extensionId });
  await nextTick();
  expect(calls).not.toContain('/control/v1/automation/scripts/discover');
});

test.each([
  ['zh-CN', '游戏启动参数', '游戏路径', '请先修正无效字段「游戏路径」后再保存。'],
  ['en-US', 'Game launch arguments', 'Game path', 'Correct the invalid field "Game path" before saving.']
] as const)('labels and form validation in %s', (language, argumentsLabel, pathLabel, feedback) => {
  locale.value = language;
  document.documentElement.lang = language;
  const store = storeFor(async () => new Response(null, { status: 204 }));
  const modelValue = { ...script, target: { kind: 'pc' as const, launchByHost: true, forceCloseAtEnd: true, waitSeconds: 60,
    pc: { launchExecutable: { rootId, relative: '' }, readyExecutable: { rootId, relative: '' },
      arguments: [], readinessMode: 'process' as const } } };
  const holder = mount(() => h(GameFields, { store, modelValue }));
  const label = holder.querySelector(`[aria-label="${argumentsLabel}"]`)!.closest('label')!;
  expect(label.querySelector('.field-help-caption')!.textContent?.trim()).toBe(argumentsLabel);
  const path = holder.querySelector<HTMLElement>(`nexus-path-picker[aria-label="${pathLabel}"]`)!;
  path.shadowRoot!.querySelector('input')!.setCustomValidity('fixture invalid');
  const wait = holder.querySelector('nexus-number-input')!;
  const seconds = wait.shadowRoot!.querySelector('input')!;
  seconds.value = '';
  expect(validateForm(holder)).toBe(false);
  expect(wait.getAttribute('aria-invalid')).toBe('true');
  expect(document.querySelector('nexus-toast')?.shadowRoot?.textContent).toContain(feedback);
});

test('marks invalid launch arguments before sending a script write', async () => {
  const writes: string[] = [];
  const store = storeFor(async (input, init) => {
    const path = new URL(String(input)).pathname;
    if (path.endsWith('/root')) return Response.json({ ...JSON.parse(String(init?.body)), isDirectory: true });
    if (init?.method === 'POST') writes.push(path);
    return Response.json({ code: 'unexpected_request' }, { status: 400 });
  });
  const session = automationSession(store, 'scripts');
  const editor = new AutomationEditor(store, () => 'scripts', session);
  const executable = { rootId, relative: 'game.exe' };
  const model = { ...script, configurationPaths: [{ rootId, relative: 'settings.ini' }],
    logPaths: [{ rootId, relative: 'runner.log' }], limits: { ...script.limits, stallTimeoutSeconds: 60 },
    target: { kind: 'pc' as const, launchByHost: true, forceCloseAtEnd: false, waitSeconds: 5,
      pc: { launchExecutable: executable, readyExecutable: executable, arguments: [], readinessMode: 'process' as const } } };
  editor.edit(model);
  const paths = scriptPaths(store, model);
  paths.arguments = '"unterminated script argument';
  paths.gameArguments = '"unterminated game argument';
  const holder = mount(() => h(ScriptFields, { store, modelValue: editor.draft.value as typeof script }));
  const args = holder.querySelector<UiElement<'nexus-text-input'>>('[data-script-input="script-arguments"]')!;
  const gameArgs = holder.querySelector<UiElement<'nexus-text-input'>>('[data-script-input="game-arguments"]')!;
  await expect.poll(() => args.disabled).toBe(false);
  const commands = new AutomationCommands(store, session, () => {});
  await new AutomationSave(store, editor, session, commands).save(holder);
  expect([args, gameArgs].map(field => field.getAttribute('aria-invalid'))).toEqual(['true', 'true']);
  expect(document.activeElement).toBe(args);
  expect(args.value).toBe(paths.arguments);
  expect(gameArgs.value).toBe(paths.gameArguments);
  expect(writes).toEqual([]);
});

test('allows import preview validation with missing mappings and blocks apply', async () => {
  const writes: string[] = [];
  const store = storeFor(async input => {
    writes.push(new URL(String(input)).pathname);
    return Response.json({ code: 'unexpected_request' }, { status: 400 });
  });
  store.state.capabilities!.capabilities.push('automation.exchange');
  const bundle = { ...store.state.automation!.bundle, exportKind: 'scriptTemplate',
    roots: [{ id: 'import-root', name: 'Imported scripts' }], attachments: [{ id: 'attachment', path: 'input.ini' }] };
  const file = new File([JSON.stringify(bundle)], 'template.json', { type: 'application/json' });
  const holder = mount(() => h(AutomationExchange, { store, visible: true, observing: false, file }));
  await expect.poll(() => holder.querySelectorAll('nexus-path-picker').length).toBe(2);
  const inputs = [...holder.querySelectorAll<HTMLElement>('nexus-path-picker')];
  const [preview, apply] = holder.querySelectorAll<HTMLButtonElement>('.row button');
  expect(preview!.disabled).toBe(false);
  expect(apply!.disabled).toBe(true);
  preview!.click();
  expect(inputs.map(input => input.getAttribute('aria-invalid'))).toEqual(['true', 'true']);
  expect(document.activeElement).toBe(inputs[0]);
  expect(writes).toEqual([]);
});

test.each([[0, 30, false], [30, 0, false], [30, 30, true], [0, 0, true]] as const)(
  'queue save with stall timeouts %i and %i', async (first, second, accepted) => {
    let writes = 0;
    const store = storeFor(async (input, init) => {
      if (new URL(String(input)).pathname.endsWith('/automation/change')) {
        writes++;
        const command = JSON.parse(String(init?.body));
        return Response.json({ operationId: command.operationId, catalogRevision: 2, isNew: true });
      }
      return Response.json({ ...store.state.automation, catalogRevision: 2 });
    });
    const available = store.state.automation!;
    const other = { ...script, id: crypto.randomUUID(), limits: { ...script.limits, stallTimeoutSeconds: second } };
    const queue = { id: crypto.randomUUID(), name: 'Run modes', order: 0, scriptIds: [script.id, other.id],
      completionAction: 'none' as const, runOnStartup: false, scheduleEnabled: false, notifyEnabled: false,
      notificationTaskIds: [], successDependencies: [] };
    store.state.automation = { ...available, bundle: { ...available.bundle,
      scripts: [{ ...script, limits: { ...script.limits, stallTimeoutSeconds: first } }, other], queues: [queue] } };
    const session = automationSession(store, 'queues');
    const editor = new AutomationEditor(store, () => 'queues', session);
    editor.edit(queue);
    if (!accepted) {
      const fields = ref<InstanceType<typeof QueueFields>>();
      const holder = mount(() => h(QueueFields, { store, modelValue: queue, schedules: [],
        bundle: store.state.automation!.bundle, ref: fields }));
      expect(await fields.value!.validate()).toBe(false);
      const inputs = [...holder.querySelectorAll('[data-queue-script]')];
      expect(inputs[1]?.getAttribute('aria-invalid')).toBe('true');
      expect(document.activeElement).toBe(inputs[1]);
    }
    const completed: string[] = [];
    const commands = new AutomationCommands(store, session, action => completed.push(action.target));
    await new AutomationSave(store, editor, session, commands).save();
    expect(writes).toBe(accepted ? 1 : 0);
    expect(completed).toEqual(accepted ? [queue.id] : []);
    expect(session.error).toBe(accepted ? '' : 'automation_queue_mixed_run_modes');
  }
);

test.each(['zh-CN', 'en-US'] as const)('dispatch and toast errors are localized in %s', async language => {
  locale.value = language;
  document.documentElement.lang = language;
  const calls: string[] = [];
  const store = storeFor(async input => {
    calls.push(new URL(String(input)).pathname);
    return Response.json({ code: 'resource_unavailable' }, { status: 409 });
  });
  const holder = mount(() => h(DispatchPage, { store, visible: true }));
  const message = errorMessage('resource_unavailable');
  expect(message).toContain(language === 'en-US' ? 'Check that the relevant files exist' : '请检查相关文件是否存在');
  await expect.poll(() => holder.querySelector<UiElement<'nexus-toast'>>('nexus-toast')?.message).toBe(message);
  holder.querySelector<HTMLButtonElement>('.running-empty button')!.click();
  await nextTick();
  holder.querySelectorAll('nexus-select')[1]!.dispatchEvent(new CustomEvent('nexus-change', { detail: { value: '1' } }));
  await nextTick();
  const actions = holder.querySelectorAll('.launch-actions nexus-button');
  actions[0]!.shadowRoot!.querySelector('button')!.click();
  await expect.poll(() => calls).toContain('/control/v1/execution/preview');
  const feedback = () => holder.querySelector<UiElement<'nexus-toast'>>('nexus-toast.dispatch-hint');
  await expect.poll(() => feedback()?.message).toBe(message);
  expect(holder.querySelector('p.plan-feedback')).toBeNull();
  feedback()!.dispatchEvent(new CustomEvent('nexus-close'));
  await nextTick();
  expect(feedback()).toBeNull();
  actions[1]!.shadowRoot!.querySelector('button')!.click();
  await expect.poll(() => feedback()?.message).toBe(message);
  expect(holder.querySelector('.dispatch-targets [role=alert]')).toBeNull();
  const toast = document.createElement('nexus-toast') as UiElement<'nexus-toast'>;
  document.body.append(toast);
  cleanup.push(() => toast.remove());
  toast.message = 'unexpected_fixture_code';
  expect(toast.shadowRoot!.querySelector('span')!.textContent).toContain(language === 'en-US' ? 'system diagnostics' : '系统诊断');
  expect(toast.shadowRoot!.querySelector('span')!.textContent).not.toContain('unexpected_fixture_code');
});

test.each(['access_denied', 'connection_lost', 'update_feed_unavailable', 'resource_unavailable',
  'host_unavailable', 'request_failed', 'control_failed'])('update check reports %s', async code => {
  const store = storeFor(async input => new URL(String(input)).pathname.endsWith('/refresh')
    ? Response.json({ code }, { status: code === 'access_denied' ? 403 : 409 })
    : Response.json(null));
  store.state.capabilities = { ...store.state.capabilities!,
    capabilities: [...store.state.capabilities!.capabilities, 'maintenance.write'] };
  const holder = mount(() => h(SettingsUpdates, { store, visible: true, channel: 'stable' }));
  holder.querySelector('button')!.click();
  const expected = ['access_denied', 'connection_lost'].includes(code) ? errorMessage(code)
    : '未能连接更新源或读取更新清单，请检查网络、代理设置或切换更新通道后重试。';
  await expect.poll(() => holder.querySelector<UiElement<'nexus-toast'>>('nexus-toast')?.message).toBe(expected);
});
