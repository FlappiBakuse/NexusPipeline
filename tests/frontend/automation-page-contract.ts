import { createApp, h, ref } from 'vue';
import type { UiElement } from '@nexuspipeline/extension-sdk';
import { createStore } from '../../apps/web/src/app/store';
import PageActions from '../../apps/web/src/components/PageActions.vue';
import FormSelect from '../../apps/web/src/components/FormSelect';
import { ControlClient, ControlFailure } from '../../apps/web/src/control/client';
import type { AutomationBundle, ControlAutomationChange } from '../../apps/web/src/control/wire.generated';
import AutomationPage from '../../apps/web/src/pages/AutomationPage.vue';
import BindingEditorDialog from '../../apps/web/src/pages/BindingEditorDialog.vue';
import EmulatorFields from '../../apps/web/src/pages/EmulatorFields.vue';
import { FrontendRegistry, registryKey } from '../../apps/web/src/extensions/frontend-registry';
import { clearExtensionIcons, extensionIcon, prepareExtensionIcons } from '../../apps/web/src/control/extension-icons';
import workspace from '../../apps/web/src/styles/workspace.css?inline';
import { draftFixture, settle } from './configuration-draft-fixture';

type Check = (value: unknown, name: string) => void;
type Store = ReturnType<typeof createStore>;
type Script = AutomationBundle['scripts'][number];
const emptyBundle: AutomationBundle = { format: 'nexus.automation.bundle', version: 1, exportKind: 'definitions',
  bundleId: crypto.randomUUID(), createdAt: new Date().toISOString(), roots: [], scripts: [], users: [], bindings: [],
  queues: [], schedules: [], emulatorGroups: [], emulatorInstances: [], attachments: [] };

function mountPage(parent: HTMLElement, store: Store, kind: 'users' | 'scripts' | 'queues') {
  const holder = document.createElement('section');
  const actions = document.createElement('div');
  actions.id = 'page-actions';
  parent.append(actions, holder);
  const app = createApp({ render: () => h(AutomationPage, { store, kind, visible: true }) });
  app.component('PageActions', PageActions).component('FormSelect', FormSelect);
  app.provide(registryKey, new FrontendRegistry({ locale: 'zh-CN', appearance: 'dark', translate: (_id, key) => key }, undefined));
  app.mount(holder);
  return { holder, dispose: () => { app.unmount(); store.dispose(); holder.remove(); actions.remove(); } };
}

async function pendingOrder(parent: HTMLElement, check: Check) {
  const store = createStore(new ControlClient(location.origin, globalThis.fetch.bind(globalThis)));
  store.state.capabilities = { instanceId: 'pending-order', hostVersion: 'fixture', capabilities: ['automation.read', 'automation.write'] };
  const queues: AutomationBundle['queues'] = ['First', 'Second'].map((name, order) => ({
    id: crypto.randomUUID(), name, order, scriptIds: [], completionAction: 'none', notifyEnabled: false, notificationTaskIds: []
  }));
  store.state.automation = { catalogRevision: 5, roots: [], bundle: { ...emptyBundle, queues },
    revisions: queues.map(({ id }) => ({ id, kind: 'queue', revision: 3 })) };
  const baseline = store.state.automation, reply = Promise.withResolvers<never>();
  let writes = 0;
  store.client.write = async () => { writes++; return reply.promise; };
  const { holder, dispose } = mountPage(parent, store, 'queues');
  try {
    const list = holder.querySelector<HTMLElement>('.automation-rows')!;
    const send = () => list.dispatchEvent(new CustomEvent('nexus-reorder', {
      detail: { ids: queues.map(q => q.id).reverse(), itemId: queues[0]!.id, source: 'keyboard' }
    }));
    send(); await settle();
    check(list.inert && list.firstElementChild?.getAttribute('data-item-id') === queues[1]!.id &&
      store.state.automation === baseline && baseline.bundle.queues[0] === queues[0] &&
      list.lastElementChild?.textContent?.includes('正在保存顺序') && !list.firstElementChild?.textContent?.includes('正在保存顺序'),
      'pending reorder shows the locked drop position and retains the confirmed catalog');
    send();
    reply.reject(new ControlFailure(409, 'automation_conflict', undefined, undefined, false)); await settle();
    check(!list.inert && writes === 1 && list.firstElementChild?.getAttribute('data-item-id') === queues[0]!.id &&
      store.state.automation === baseline, 'a refused reorder restores confirmed positions before unlocking');
  } finally { dispose(); }
}

async function accountSave(parent: HTMLElement, check: Check) {
  let command: ControlAutomationChange | undefined, writeCount = 0;
  const refreshed = Promise.withResolvers<void>(), finish = Promise.withResolvers<void>();
  const store = createStore(new ControlClient(location.origin, async (url, init) => {
    if (new URL(String(url)).pathname !== '/control/v1/automation/change')
      throw Error('Unexpected account request');
    command = JSON.parse(String(init?.body));
    writeCount++;
    return Response.json({ operationId: command!.operationId, catalogRevision: 2, isNew: true });
  }));
  store.state.capabilities = { instanceId: 'account-save-fixture', hostVersion: '0.18.0', capabilities: ['automation.write'] };
  store.state.automation = { catalogRevision: 1, bundle: emptyBundle, roots: [], revisions: [] };
  store.refreshCatalog = async () => {
    const user = command!.users[0]!.value;
    store.state.automation = { catalogRevision: 2, roots: [], revisions: [{ kind: 'user', id: user.id, revision: 1 }],
      bundle: { ...emptyBundle, users: [user] } };
    refreshed.resolve();
    await finish.promise;
  };
  const { holder, dispose } = mountPage(parent, store, 'users');
  const dialogTitle = (modal?: Element | null) => modal?.shadowRoot?.querySelector('h2')?.textContent;
  try {
    holder.querySelector<HTMLButtonElement>('nexus-empty-state button[slot="actions"]')!.click();
    await settle();
    const modal = holder.querySelector('nexus-modal')!;
    const nameOnly = () => modal.querySelectorAll('.editor-fields nexus-text-input').length === 1 &&
      modal.querySelector('nexus-text-input')?.getAttribute('aria-label') === '用户名' &&
      !modal.querySelector('nexus-text-area, .bindings-section');
    check(nameOnly(), 'creating a user exposes exactly the username field');
    modal.querySelector('nexus-text-input')!.dispatchEvent(new CustomEvent('nexus-change', { detail: { value: 'New account' } }));
    await settle();
    modal.querySelector<HTMLButtonElement>('button[type=submit]')!.click();
    await Promise.race([refreshed.promise, new Promise((_, reject) => setTimeout(() => reject(Error('Account save did not refresh')), 1500))]);
    await settle();
    check(dialogTitle(modal) === '添加用户' && modal.shadowRoot?.querySelector('dialog')?.dataset.size === 'normal' &&
      nameOnly(), 'the creation modal stays username-only when the new user reaches the catalog');
    check(command?.users[0]?.value.name === 'New account' && command.users[0].value.notes === undefined &&
      command.bindings.length === 0, 'adding a user writes the username without notes or bindings');
    finish.resolve();
    await settle();
    await new Promise(resolve => setTimeout(resolve, 230));
    const name = holder.querySelector<HTMLElement>('.entity-card-name')!;
    check(writeCount === 1 && !holder.contains(modal) && name?.textContent === 'New account',
      'the successful save closes the modal and keeps the new user in the list');
    name.click();
    await settle();
    check(name.localName === 'h2' && !holder.querySelector('nexus-modal'), 'the account title is display-only');
    holder.querySelector('.entity-card-actions nexus-icon-button')!.shadowRoot!.querySelector('button')!.click();
    await settle();
    const editor = holder.querySelector('nexus-modal');
    check(dialogTitle(editor) === '用户管理' && editor?.querySelector('nexus-text-area')?.getClientRects().length &&
      editor.querySelector('.bindings-section')?.getClientRects().length,
      'user management exposes both notes and the binding list when editing an existing account');
  } finally { finish.resolve(); dispose(); }
}

async function accountFailure(parent: HTMLElement, check: Check) {
  let response = Promise.withResolvers<Response>();
  const store = createStore(new ControlClient(location.origin, () => response.promise));
  store.state.capabilities = { instanceId: 'account-feedback-fixture', hostVersion: '0.18.0', capabilities: ['automation.write'] };
  store.state.automation = { catalogRevision: 1, bundle: emptyBundle, roots: [], revisions: [] };
  const { holder, dispose } = mountPage(parent, store, 'users');
  const feedback = () => [...holder.querySelectorAll<HTMLElement>('nexus-toast:popover-open')];
  try {
    holder.querySelector<HTMLButtonElement>('nexus-empty-state button[slot="actions"]')!.click();
    await settle();
    const modal = holder.querySelector('nexus-modal')!;
    modal.querySelector('nexus-text-input')!.dispatchEvent(new CustomEvent('nexus-change', { detail: { value: 'Retained account' } }));
    await settle();
    const save = modal.querySelector<HTMLButtonElement>('button[type=submit]')!;
    save.click();
    await settle();
    check(!feedback().length && save.getAttribute('aria-busy') === 'true',
      'saving an account shows activity on the submit button during the write');
    response.resolve(Response.json({ code: 'fixture_rejected' }, { status: 409 }));
    await settle();
    check(feedback().length === 1 && feedback()[0]?.dataset.tone === 'danger' && !store.state.error,
      'a known account rejection is reported only by its editor');
    response = Promise.withResolvers<Response>();
    save.click();
    await settle();
    response.reject(new TypeError('transport_lost'));
    await settle();
    check(!feedback().length && !store.state.uncertainOperation && save.disabled &&
      save.textContent?.includes('等待读取权限') && !modal.textContent?.includes('查询操作状态'),
      'a lost account response keeps its original operation locked and pauses confirmation for read access');
  } finally { dispose(); }
}

async function accountDelete(parent: HTMLElement, check: Check) {
  let command: ControlAutomationChange | undefined;
  const store = createStore(new ControlClient(location.origin, async (_url, init) => {
    command = JSON.parse(String(init?.body));
    return Response.json({ operationId: command!.operationId, catalogRevision: 2, isNew: true });
  }));
  const account = { id: 'test-account', name: '测试 Account', order: 0 };
  store.state.capabilities = { instanceId: 'account-delete-fixture', hostVersion: '0.18.0', capabilities: ['automation.delete'] };
  store.state.automation = { catalogRevision: 1, bundle: { ...emptyBundle, users: [account] }, roots: [],
    revisions: [{ kind: 'user', id: account.id, revision: 4 }] };
  store.refreshCatalog = async () => {
    store.state.automation = { ...store.state.automation!, catalogRevision: 2, bundle: emptyBundle, revisions: [] };
  };
  const { holder, dispose } = mountPage(parent, store, 'users');
  try {
    holder.querySelector('.danger-action')!.shadowRoot!.querySelector('button')!.click();
    await settle();
    const modal = holder.querySelector('nexus-modal')!;
    const input = modal.querySelector('input')!;
    const button = modal.querySelector<HTMLButtonElement>('button.danger')!;
    const enter = async (value: string) => {
      input.value = value; input.dispatchEvent(new Event('input', { bubbles: true })); await settle();
    };
    check(modal.shadowRoot?.querySelector('h2')?.textContent === '删除用户' &&
      modal.querySelector('p')?.textContent?.includes('全部脚本绑定'), 'account deletion describes the exact target and related data');
    for (const value of ['', '测试', '测试 account', account.name + ' ']) {
      await enter(value);
      button.click();
      check(button.disabled && !command, 'a blank, partial, or inexact username cannot submit account deletion');
    }
    await enter(account.name);
    check(!button.disabled, 'the exact saved username enables the explicit delete action');
    button.click();
    await settle();
    check(command?.removed.length === 1 && command.removed[0]?.id === account.id &&
      command.removed[0]?.expectedRevision === 4 && !holder.querySelector('.automation-row'),
      'the matching username submits deletion for the original account revision');
  } finally { dispose(); }
}

async function bindingEditorFailure(parent: HTMLElement, check: Check) {
  const requests: { path: string; body: string; method: string }[] = [];
  const bindingId = crypto.randomUUID(), userId = crypto.randomUUID(), scriptId = crypto.randomUUID();
  const candidateId = crypto.randomUUID();
  const revision = ref(1), candidate = ref(candidateId);
  let sessionId = '', launches = 0;
  const store = createStore(new ControlClient(location.origin, async (url, init) => {
    const path = new URL(String(url)).pathname, body = String(init?.body);
    requests.push({ path, body, method: init?.method || 'GET' });
    if (path.endsWith('/cancel')) return Response.json({ sessionId, revision: 8, phase: 'cancelled',
      completionOperationId: JSON.parse(body).operationId });
    if (requests.length === 1) {
      sessionId = JSON.parse(body).sessionId;
      launches++;
      throw new TypeError('transport_lost');
    }
    if (!path.endsWith('/results/' + sessionId) || init?.method !== 'POST' || JSON.parse(body).action !== 'open')
      return Response.json({ code: 'operation_conflict' }, { status: 409 });
    return Response.json({ operationId: sessionId, action: 'open', result: {
      session: { sessionId, revision: 7, phase: 'editing' }, options: [], canResume: false } });
  }));
  store.state.capabilities = { instanceId: 'binding-editor-fixture', hostVersion: '0.18.0',
    capabilities: ['configuration.native.open', 'operations.read'] };
  const holder = document.createElement('section');
  parent.append(holder);
  const app = createApp({ render: () => h(BindingEditorDialog, {
    store, bindingId, bindingRevision: 0, scriptRevision: revision.value, extensionId: undefined, visible: true,
    draftBinding: { userId, scriptId, scriptRevision: revision.value, candidateId: candidate.value }
  }) });
  app.provide(registryKey, new FrontendRegistry({ locale: 'zh-CN', appearance: 'dark', translate: (_id, key) => key }, undefined));
  app.mount(holder);
  try {
    await settle();
    revision.value = 2;
    candidate.value = crypto.randomUUID();
    await settle();
    check(requests.length === 2 && requests[1]?.path.endsWith('/results/' + sessionId) && launches === 1 &&
      JSON.parse(requests[1]!.body).request.draftCandidateId === candidateId &&
      !holder.textContent?.includes('查询操作状态'),
      'an uncertain editor open observes the frozen request without launching the editor again');
    const cancel = [...holder.querySelectorAll('button')].find(button => button.textContent?.trim() === '取消');
    cancel?.click();
    await settle();
    check(requests[2]?.path.endsWith('/' + sessionId + '/cancel') && JSON.parse(requests[2]!.body).expectedSessionRevision === 7,
      'the read-only result attaches the original session and revision to the editor');
  } finally { app.unmount(); store.dispose(); holder.remove(); }
}

async function activeBindingRemoval(parent: HTMLElement, check: Check) {
  let sessionId = '', stagedId = '';
  const { store, writes } = draftFixture((route, options) => {
    if (route.endsWith('/editor/open-binding')) {
      sessionId = JSON.parse(String(options?.body)).sessionId;
      return Response.json({ session: { sessionId, revision: 1, phase: 'editing' }, options: [], canResume: false });
    }
    if (route.endsWith('/' + sessionId + '/cancel') || route.endsWith('/' + sessionId + '/save-binding')) {
      const { operationId, expectedSessionRevision } = JSON.parse(String(options?.body));
      const cancelled = { sessionId, revision: expectedSessionRevision + 1, phase: 'cancelled', completionOperationId: operationId };
      if (route.endsWith('/cancel')) return Response.json(cancelled);
      stagedId = operationId;
      return Response.json({ session: cancelled, draftCandidate: stagedId, canResume: false });
    }
    if (stagedId && route.endsWith('/' + stagedId + '/discard')) return Response.json({ discarded: true });
  });
  store.state.capabilities!.capabilities.push('automation.write');
  const script = { id: 'script', name: 'Native fixture', kind: 'specialized', extensionId: 'fixture' } as Script;
  const user = { id: crypto.randomUUID(), name: 'Existing account', order: 0 };
  store.state.automation = {
    ...store.state.automation!,
    revisions: [{ kind: 'script', id: script.id, revision: 1 }, { kind: 'user', id: user.id, revision: 1 }],
    bundle: { ...emptyBundle, scripts: [script], users: [user] }
  };
  const { holder, dispose } = mountPage(parent, store, 'users');
  const press = (root: Element, text: string) => {
    const button = [...root.querySelectorAll('button')].find(item => item.textContent?.trim() === text);
    if (!button) throw new Error('Binding fixture action is unavailable: ' + text);
    button.click();
  };
  try {
    holder.querySelector('.entity-card-actions nexus-icon-button')!.shadowRoot!.querySelector('button')!.click();
    await settle();
    const account = holder.querySelector('nexus-modal')!;
    account.querySelector<HTMLButtonElement>('.add-binding')!.click();
    await settle();
    press(account, 'Native fixture');
    await settle();
    press(account, '确定');
    await settle();
    const row = account.querySelector<HTMLElement>('.binding')!;
    const bindingId = row.dataset.itemId!;
    const openBinding = () => row.querySelector<HTMLButtonElement>('.binding-entry')!.click();
    const removeBinding = () => row.querySelector('nexus-icon-button')!.shadowRoot!
      .querySelector<HTMLButtonElement>('button[aria-label="移除绑定"]')!.click();
    openBinding();
    await settle();
    check(account.querySelector('[slot="title"] h2')?.textContent === '用户管理 · Native fixture' &&
      !account.querySelector('nav[slot="title"]') && !!account.querySelector('button.modal-step-back'),
      'binding details use the existing account dialog with a back button and combined title');
    const field = (key: string) => account.querySelector<HTMLElement>('[data-binding-input="' + key + '"]')!;
    const enter = (key: string, value: string) => {
      const input = field(key).shadowRoot!.querySelector('input')!;
      input.focus();
      input.value = value;
      input.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
      input.dispatchEvent(new Event('change', { bubbles: true }));
    };
    const finishStep = async () => {
      press(account, '← 返回');
      for (let attempt = 0; attempt < 50 && !account.querySelector('button[type=submit]'); attempt++) await settle();
    };
    const submit = async () => {
      account.querySelector<HTMLButtonElement>('button[type=submit]')!.click();
      await settle();
    };
    enter('limit', '0');
    await settle();
    enter('pre', 'relative.cmd');
    await finishStep();
    await submit();
    check(field('limit').getAttribute('aria-invalid') === 'true' && document.activeElement === field('limit') &&
      field('pre').getAttribute('aria-invalid') === 'true' && !writes.length,
      'submitting the account reopens the hidden binding and focuses its first invalid field without writing');
    enter('limit', '-1');
    await finishStep();
    await submit();
    check(document.activeElement === field('pre') && field('pre').getAttribute('aria-invalid') === 'true' && !writes.length,
      'fixing the daily limit leaves the invalid hook focused on the next save');
    enter('pre', '');
    account.querySelector<HTMLButtonElement>('.edit-configuration')!.click();
    await settle();
    const editor = [...holder.querySelectorAll('nexus-modal')].find(modal => modal !== account)!;
    editor.shadowRoot!.querySelector<HTMLButtonElement>('button.close')!.click();
    await settle();
    press(account, '← 返回');
    await settle();
    press(account, '编辑绑定');
    await settle();
    removeBinding();
    await settle();
    const retained = account.contains(row);
    check(retained, 'removing an unsaved binding keeps its active native configuration session reachable');
    if (!retained) return;
    press(account, '完成编辑');
    await settle();
    openBinding();
    await settle();
    account.querySelector<HTMLButtonElement>('.edit-configuration')!.click();
    await settle();
    const resumed = [...holder.querySelectorAll('nexus-modal')].find(modal => modal !== account)!;
    press(resumed, '取消');
    await settle();
    check(writes.filter(route => route.endsWith('/editor/open-binding')).length === 1 &&
      writes.some(route => route.endsWith('/' + sessionId + '/cancel')), 'reopening the retained binding can cancel the original session');
    account.querySelector<HTMLButtonElement>('.edit-configuration')!.click();
    await settle();
    const staged = [...holder.querySelectorAll('nexus-modal')].find(modal => modal !== account)!;
    press(staged, '保留到草稿');
    await settle();
    const managed = store.editors.target(store.state.capabilities!.instanceId, 'bindings', bindingId)
      .child('extension/maa-framework').child('automation.binding.editor');
    const release = managed.guardCancel(() => false);
    press(account, '放弃配置草稿');
    await settle();
    check(!!stagedId && !managed.signal.aborted && !writes.some(route => route.endsWith('/' + stagedId + '/discard')),
      'discarding a staged draft waits for the managed editor to settle');
    release();
    press(account, '放弃配置草稿');
    await settle();
    check(account.contains(row) && managed.signal.aborted &&
      writes.some(route => route.endsWith('/' + stagedId + '/discard')) && !writes.some(route => route.includes('/results/')),
      'discarding a staged configuration keeps the binding and releases its candidate and managed editor state');
    press(account, '← 返回');
    await settle();
    press(account, '编辑绑定');
    await settle();
    removeBinding();
    await settle();
    check(!account.contains(row), 'removing the binding succeeds after the configuration session is cancelled');
  } finally { dispose(); }
}

async function scriptCreation(parent: HTMLElement, check: Check): Promise<void> {
  const png = await new Promise<Blob>(resolve => document.createElement('canvas').toBlob(blob => resolve(blob!)));
  for (const kind of ['none', 'data-specialized', 'managed-code'] as const) {
    const plugin = (extensionId: string, pluginKind: string, capabilities: string[]) => ({
      extensionId, isInstalled: true, installedRevision: 1, desiredEnabled: true, activationId: 'fixture-active',
      unavailableReason: null, kind: pluginKind, artifactName: extensionId, capabilities
    });
    const other = plugin('fixture-ordinary-plugin', 'managed-code', []);
    const types = kind === 'none' ? [other] : [other, kind === 'managed-code'
      ? plugin('maa-framework', kind, ['task.adapt', 'source.compile', 'execution.drive'])
      : plugin('fixture-adapter', kind, ['task.adapt'])];
    const pendingTypes = Promise.withResolvers<void>();
    const pendingIcons = Promise.withResolvers<void>();
    const unrelatedIcon = Promise.withResolvers<void>();
    let requestedUnrelated = false;
    const store = createStore(new ControlClient(location.origin, async input => {
      const path = new URL(String(input)).pathname;
      if (path.endsWith('/icon')) {
        if (path.endsWith('/fixture-ordinary-plugin/icon')) {
          requestedUnrelated = true;
          if (kind === 'managed-code') await unrelatedIcon.promise;
        }
        if (kind === 'data-specialized') await pendingIcons.promise;
        return new Response(png, { headers: { 'Content-Type': 'image/png' } });
      }
      if (kind === 'none') await pendingTypes.promise;
      return Response.json({ hasReleaseTrust: false, items: types });
    }));
    store.state.capabilities = { instanceId: 'script-creation-' + kind, hostVersion: '0.18.0',
      capabilities: ['automation.write', 'automation.declare', 'extensions.read'] };
    store.state.automation = { catalogRevision: 1, roots: [], revisions: [], bundle: emptyBundle };
    const { holder, dispose } = mountPage(parent, store, 'scripts');
    try {
      await settle();
      holder.querySelector<HTMLButtonElement>('nexus-empty-state button[slot="actions"]')!.click();
      await settle();
      const grid = () => holder.querySelector<HTMLElement>('.script-types');
      const chooser = () => grid()?.closest('nexus-modal');
      const editor = () => holder.querySelector('#automation-editor-scripts');
      if (kind === 'none') {
        check(!chooser()?.shadowRoot?.querySelector('dialog')?.open && !editor(),
          'the type chooser stays closed while the installed plugin list is pending');
        pendingTypes.resolve();
        await settle();
        check(!!editor() && !chooser()?.shadowRoot?.querySelector('dialog')?.open,
          'unrelated installed plugins leave the generic editor as the direct create entry');
        continue;
      }
      if (kind === 'data-specialized') {
        check(!chooser()?.shadowRoot?.querySelector('dialog')?.open, 'the picker waits for its installed plugin icons');
        pendingIcons.resolve();
      }
      await new Promise<void>((resolve, reject) => {
        const limit = Date.now() + 3000;
        const timer = setInterval(() => {
          if (!chooser()?.shadowRoot?.querySelector('dialog')?.open && Date.now() < limit) return;
          clearInterval(timer);
          if (chooser()?.shadowRoot?.querySelector('dialog')?.open) resolve();
          else reject(new Error('The script type picker stayed closed while an unrelated plugin icon was pending'));
        }, 20);
      });
      const cards = grid()!.querySelectorAll<HTMLButtonElement>('.type-choice');
      check(cards[1]?.querySelector('img')?.src.startsWith('blob:'), 'the picker first shows the plugin icon: ' + kind);
      check(!requestedUnrelated, 'the picker requests only its selectable plugin icons: ' + kind);
      const width = grid()!.getBoundingClientRect().width;
      const genericWidth = cards[0]?.getBoundingClientRect().width ?? 0;
      check(cards.length === 2 && chooser()?.shadowRoot?.querySelector('dialog')?.open && !editor(),
        'installed script-capable plugins keep the type chooser: ' + kind);
      check(width > 0 && (kind === 'managed-code' ? genericWidth < width * 0.6 : Math.abs(genericWidth - width) < 1),
        'generic script card width follows the visible driver choice: ' + kind);
      const shell = chooser();
      const dialog = shell?.shadowRoot?.querySelector('dialog');
      cards[0]?.click();
      await settle();
      check(!!editor() && editor()?.closest('nexus-modal') === shell && dialog?.open &&
        document.activeElement === shell?.querySelector('[slot="title"] h2'),
        'choosing the generic card keeps the shell open and focuses its form title: ' + kind);
      shell?.querySelector<HTMLButtonElement>('button.modal-step-back')?.click();
      await settle();
      check(chooser() === shell && dialog?.open && document.activeElement === cards[0],
        'returning to script types preserves the shell and restores the selected card focus: ' + kind);
    } finally { pendingTypes.resolve(); pendingIcons.resolve(); unrelatedIcon.resolve(); dispose(); clearExtensionIcons(); }
  }
}

export async function automationPageContract(parent: HTMLElement, check: Check): Promise<void> {
  const failures: string[] = [];
  const record: Check = (value, name) => { if (value) check(value, name); else failures.push(name); };
  await pendingOrder(parent, record);
  await accountSave(parent, record);
  const styles = document.createElement('style');
  styles.textContent = workspace;
  document.head.append(styles);
  try { await scriptCreation(parent, record); } finally { styles.remove(); }
  await accountFailure(parent, record);
  await accountDelete(parent, record);
  await bindingEditorFailure(parent, record);
  await activeBindingRemoval(parent, record);
  if (failures.length) throw new Error(failures.join('\n'));
}
