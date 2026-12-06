import { createApp, h, ref } from 'vue';
import NotificationEditor from '../../apps/web/src/pages/NotificationEditor.vue';
import { notificationEditorPort } from '../../apps/web/src/pages/notification-commands';
import { newNotification, secretFields } from '../../apps/web/src/pages/notification-types';
import { useSettingsSecrets } from '../../apps/web/src/pages/settings-secret-state';
import { hostSecretSession } from '../../apps/web/src/pages/host-secret-session';
import { useDashboardLayout } from '../../apps/web/src/pages/dashboard-layout';
import { draftFixture, settle } from './configuration-draft-fixture';

type Check = (value: unknown, name: string) => void;
export async function privateDraftContract(parent: HTMLElement, check: Check): Promise<void> {
  await notification(parent, check);
  await settings(parent, check);
  await layout(check);
  await initialLayout(check);
}

async function initialLayout(check: Check) {
  const { store } = draftFixture();
  store.state.interface = { revision: 0, operationId: '', values: { theme: 'dark', locale: 'zh-CN',
    dashboardCards: ['status', 'running', 'history-duration'], pinnedSettings: [], collapsedSettings: [] } };
  const model = useDashboardLayout(store, () => ['game-activities'], undefined);
  let release!: () => void;
  const held = new Promise<void>(resolve => { release = resolve; });
  store.state.capabilities!.capabilities.push('settings.write', 'settings.read');
  store.inspectInterface = async () => store.state.interface!;
  store.saveInterface = async (values, expected, operationId = crypto.randomUUID()) => {
    await held;
    const snapshot = { revision: expected + 1, operationId, values };
    store.state.interface = snapshot; return snapshot;
  };
  try {
    store.state.interface = { ...store.state.interface!, revision: 1,
      values: { ...store.state.interface!.values, theme: 'light' } };
    await settle();
    check(model.cards.value[0] === 'game-activities', 'saving a theme before editing the layout keeps default overview contributions visible');
    await model.beginLayout();
    model.changeLayout(['status', 'running', 'history-duration']);
    check(!model.cards.value.includes('game-activities'), 'first layout removal previews immediately before Save');
    model.changeLayout(['running', 'history-duration']);
    check(!model.cards.value.includes('game-activities') && !model.cards.value.includes('status'),
      'the next first-run edit preserves the removed default plugin card');
    const saving = model.saveLayout();
    check(!model.cards.value.includes('game-activities'), 'first layout preview remains active while Save is held');
    release(); await saving;
    check(JSON.stringify(store.state.interface.values.dashboardCards) === '["running","history-duration"]',
      'first-run Save persists the complete preview');
    check(!model.cards.value.includes('game-activities'),
      'a card explicitly moved to available stays hidden after the layout is saved');
  } finally { release(); store.dispose(); }
}
async function notification(parent: HTMLElement, check: Check) {
  const { store, writes } = draftFixture();
  const task = { ...newNotification('smtp'), id: 'notice', name: 'Saved notification', revision: 4 };
  const holder = document.createElement('section'); parent.append(holder);
  const visible = ref(true), base = notificationEditorPort(store, 'exit-fixture', task.id);
  let reads = 0;
  const port = { ...base, get drafts() { return base.drafts; }, async readCredentials() {
    reads++; return secretFields.map(field => ({ field, revision: reads === 1 ? 7 : 99, isConfigured: false, isReadable: false }));
  } };
  const app = createApp({ render: () => visible.value ? h(NotificationEditor,
    { port, task, channel: 'smtp', catalogRevision: 5, visible: true, onClose: () => { visible.value = false; } }) : null });
  app.mount(holder); await settle();
  const password = () => holder.querySelector<HTMLInputElement>('[data-secret-field="smtp-password"] input')!;
  const edit = (input: HTMLInputElement, value: string) => { input.value = value; input.dispatchEvent(new Event('input', { bubbles: true })); };
  const secret = crypto.randomUUID();
  try {
    edit(holder.querySelector<HTMLInputElement>('input[aria-label="任务名称"]')!, 'Retained notification');
    edit(password(), secret); await settle();
    holder.querySelector('nexus-modal')!.shadowRoot!.querySelector<HTMLButtonElement>('button[aria-label="关闭"],button[aria-label="Close"]')!.click();
    await settle(); visible.value = true; await settle();
    const draft = base.readDraft()!;
    check(password().value === secret && password().type === 'password' &&
      holder.querySelector<HTMLInputElement>('input[aria-label="任务名称"]')!.value === 'Retained notification',
      'notification close and remount restore ordinary fields and masked sensitive input');
    check(reads === 1 && draft.catalogRevision === 5 && draft.taskRevision === 4 &&
      !JSON.stringify([...store.drafts]).includes(secret),
      'notification remount preserves original revisions and excludes secrets from ordinary drafts');
    [...holder.querySelectorAll('button')].find(button => button.textContent?.trim() === '取消')!.click();
    await settle(); visible.value = true; await settle();
    check(password().value === '' && holder.querySelector<HTMLInputElement>('input[aria-label="任务名称"]')!.value === task.name && writes.length === 0,
      'notification cancellation clears retained input without a business write');
  } finally { app.unmount(); holder.remove(); store.dispose(); }
}
async function settings(parent: HTMLElement, check: Check) {
  const { store, writes } = draftFixture();
  const visible = ref(true), notice = ref('');
  let editor!: ReturnType<typeof useSettingsSecrets>;
  const holder = document.createElement('section'); parent.append(holder);
  const app = createApp({ setup() {
    const owner = { store, get visible() { return visible.value; } };
    editor = useSettingsSecrets(owner, notice);
    return () => h('input', { type: editor.secretVisible.value ? 'text' : 'password', value: editor.secret.value });
  } });
  app.mount(holder); await settle();
  const session = hostSecretSession(store, 'exit-fixture', 'proxy-password');
  const tokenSession = hostSecretSession(store, 'exit-fixture', 'control-bearer');
  const originalFetch = globalThis.fetch;
  session.status = { revision: 3, isConfigured: false, isReadable: true };
  const secret = crypto.randomUUID();
  try {
    editor.editSecret(secret); await settle(); visible.value = false; await settle();
    session.status = { revision: 9, isConfigured: false, isReadable: true };
    visible.value = true; await settle();
    check(holder.querySelector('input')!.value === '' && holder.querySelector('input')!.type === 'password' && editor.secretRevision.value === 9,
      'settings hide and reopen discard unfinished input and use the current secret revision');
    check(!JSON.stringify([...store.drafts]).includes(secret), 'settings secrets remain outside ordinary draft serialization');
    editor.cancelSecret(); await settle();
    check(editor.secret.value === '' && editor.secretMode.value === 'keep' && editor.secretRevision.value === 9 && writes.length === 0,
      'settings explicit cancellation clears only the selected sensitive draft');
    store.state.capabilities!.capabilities.push('secrets.read', 'secrets.write');
    session.status = { revision: 9, isConfigured: true, isReadable: true };
    const proxyRead = Promise.withResolvers<Response>();
    let proxySignal: AbortSignal | null | undefined;
    globalThis.fetch = async (_input, options) => { proxySignal = options?.signal; return proxyRead.promise; };
    const revealingProxy = editor.revealSecret();
    editor.cancelSecret();
    proxyRead.resolve(new Response('Fixture-proxy-password'));
    await revealingProxy;
    check(proxySignal?.aborted && editor.secret.value === '' && !editor.secretVisible.value && session.status.isConfigured,
      'disabling the proxy cancels a delayed password reveal and preserves the saved credential status');
    tokenSession.status = { revision: 3, isConfigured: true, isReadable: true };
    const reading = Promise.withResolvers<Response>();
    let changed = false, postedToken = '';
    globalThis.fetch = async (input, options) => {
      if (String(input).endsWith('/read')) return reading.promise.then(response => response.clone());
      const headers = new Headers(options?.headers);
      changed = true; postedToken = String(options?.body);
      return Response.json({ operationId: headers.get('Nexus-Operation-Id'), revision: 4, isConfigured: true, isReadable: true });
    };
    const revealed = editor.revealToken();
    await editor.blurToken();
    reading.resolve(new Response('Fixture-token'));
    await revealed;
    check(editor.token.value === '' && !editor.tokenVisible.value && !changed,
      'a delayed reveal cannot show a saved token after blur');
    await editor.revealToken();
    check(editor.tokenVisible.value && editor.token.value === 'Fixture-token', 'focusing again can reveal the current token');
    await editor.blurToken();
    check(editor.token.value === '' && !editor.tokenVisible.value && !changed,
      'blurring an already revealed token conceals it without changing it');
    editor.editToken('New_1');
    await editor.blurToken();
    check(changed && postedToken === 'New_1' && editor.tokenRevision.value === 4 && !editor.tokenVisible.value,
      'blurring a custom token immediately saves the new value and then conceals the input');
    editor.editToken(crypto.randomUUID()); await settle();
    store.editors.dispose();
    check(editor.token.value === '', 'ending the renderer session clears remaining protected inputs');
  } finally { globalThis.fetch = originalFetch; app.unmount(); holder.remove(); store.dispose(); }
}
async function layout(check: Check) {
  const { store, writes } = draftFixture();
  store.state.interface = { revision: 2, operationId: '', values: { theme: 'dark', locale: 'zh-CN',
    dashboardCards: ['status', 'running'], pinnedSettings: [], collapsedSettings: [] } };
  const model = useDashboardLayout(store, () => ['game-activities'], undefined);
  try {
    store.state.capabilities!.capabilities.push('settings.write', 'settings.read');
    store.saveInterface = async (values, expected, operationId = crypto.randomUUID()) => {
      check(expected === store.state.interface!.revision, 'layout writes use the current committed revision');
      const snapshot = { revision: expected + 1, operationId, values };
      store.state.interface = snapshot; writes.push(snapshot); return snapshot;
    };
    store.inspectInterface = async () => store.state.interface!;
    await model.beginLayout(); model.changeLayout(['running']); await settle();
    check(JSON.stringify(model.cards.value) === '["running"]' && writes.length === 0,
      'layout changes apply to the live page before Save without changing the saved baseline');
    await model.cancelLayout(); await model.beginLayout();
    check(JSON.stringify(model.layoutCards.value) === '["status","running"]',
      'closing or cancelling layout restores the previously saved selection');
    model.changeLayout(['status']); await model.cancelLayout();
    check(JSON.stringify(store.state.interface!.values.dashboardCards) === '["status","running"]',
      'layout Cancel persists the selection from before this opening');
    await model.beginLayout();
    model.changeAvailableLayout(['history-duration', 'game-activities']);
    check(JSON.stringify(model.layoutAvailableCards.value) === '["history-duration","game-activities"]',
      'available card order applies before Save');
    await model.saveLayout(); await model.beginLayout();
    check(JSON.stringify(model.layoutAvailableCards.value) === '["history-duration","game-activities"]',
      'saving retains the available card order on reopening');
    model.changeAvailableLayout(['game-activities', 'history-duration']); await model.cancelLayout();
    check(JSON.stringify(store.state.interface!.values.dashboardAvailableCards) === '["history-duration","game-activities"]',
      'Cancel restores available order together with the visible layout');
    await model.beginLayout(); const count = writes.length; await model.saveLayout();
    check(writes.length === count && !model.layoutOpen.value, 'unchanged layout Save closes without another settings write');
  } finally { store.dispose(); }
}
