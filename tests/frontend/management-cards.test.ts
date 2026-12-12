import { beforeAll, expect, test } from 'vitest';
import { page } from 'vitest/browser';
import type { UiElement } from '@nexuspipeline/extension-sdk';
import { createApp, h, nextTick, ref } from 'vue';
import AvatarStack from '../../apps/web/src/components/AvatarStack.vue';
import CardRemark from '../../apps/web/src/components/CardRemark.vue';
import OutcomeTrend from '../../apps/web/src/components/OutcomeTrend.vue';
import { DraftPresentation } from '../../apps/web/src/app/draft-presentation';
import { locale } from '../../apps/web/src/app/locale';
import { createStore } from '../../apps/web/src/app/store';
import { ControlClient } from '../../apps/web/src/control/client';
import type { AutomationSnapshot } from '../../apps/web/src/control/models';
import type { ControlAutomationChange, ControlAutomationReorder, EmulatorCatalogIdentification } from '../../apps/web/src/control/wire.generated';
import PageActions from '../../apps/web/src/components/PageActions.vue';
import FormSelect from '../../apps/web/src/components/FormSelect';
import EmulatorsPage from '../../apps/web/src/pages/EmulatorsPage.vue';
import EmulatorFields from '../../apps/web/src/pages/EmulatorFields.vue';
import AutomationRows from '../../apps/web/src/pages/AutomationRows.vue';
import GameFields from '../../apps/web/src/pages/GameFields.vue';
import { prepareScript, scriptPaths } from '../../apps/web/src/pages/script-paths';
import { useOutcomeTrends } from '../../apps/web/src/pages/outcome-trends';
import { registerElements } from '../../apps/web/src/ui/register-elements';
import '../../apps/web/src/styles/workspace.css';

beforeAll(() => registerElements(customElements));

function catalog(): AutomationSnapshot {
  return { catalogRevision: 1, revisions: [], roots: [], bundle: {
    format: 'nexus.automation.bundle', exportKind: 'definitions', version: 1, bundleId: crypto.randomUUID(),
    createdAt: new Date().toISOString(), roots: [], scripts: [], users: [], bindings: [],
    queues: [], schedules: [], emulatorGroups: [], emulatorInstances: [], attachments: []
  } };
}
function vendorInstance(selector: string, name: string, port: number) {
  const identification: EmulatorCatalogIdentification = {
    extensionId: 'emulator', providerId: 'local', installPath: 'D:\\Fixtures\\MuMu', nativeSelector: selector,
    targetId: selector.repeat(64), generation: 'a'.repeat(64), endpoint: '127.0.0.1:' + port
  };
  return { vendor: 'mumu', displayName: name, identification, port, status: port === 5555 ? 'online' : 'stopped' };
}
function emulatorFixture() {
  const initial = vendorInstance('1', 'MuMu One', 5555);
  const second = vendorInstance('2', 'MuMu Two', 5557);
  let current = catalog();
  let result = [initial];
  const writes: (ControlAutomationChange | ControlAutomationReorder)[] = [];
  const discovery = Promise.withResolvers<Response>();
  let scans = 0;
  let discoverSignal: AbortSignal | null | undefined;
  let conflict = false;
  const reply = () => Response.json({
    state: 'partial', catalogRevision: current.catalogRevision,
    vendors: [{ vendor: 'mumu', instances: result, diagnostics: [] },
      { vendor: 'ldplayer', instances: [], diagnostics: [{ vendor: 'ldplayer', code: 'emulator_vendor_not_installed' }] }]
  });
  const store = createStore(new ControlClient(location.origin, async (url, init) => {
    const path = new URL(String(url)).pathname;
    if (path.endsWith('/discover')) {
      expect(JSON.parse(String(init?.body))).toMatchObject({ version: 1, expectedCatalogRevision: current.catalogRevision });
      discoverSignal = init?.signal;
      return ++scans === 1 ? discovery.promise : reply();
    }
    if (path === '/control/v1/automation') return Response.json(current);
    const body = JSON.parse(String(init?.body)) as ControlAutomationChange | ControlAutomationReorder;
    writes.push(body);
    expect(body.expectedCatalogRevision).toBe(current.catalogRevision);
    let groups = [...current.bundle.emulatorGroups], instances = [...current.bundle.emulatorInstances];
    if (body.format === 'nexus.control.automation-reorder') {
      if (body.kind === 'emulatorGroup') groups = groups.map(group => ({ ...group, order: body.ids.indexOf(group.id) }));
      else instances = instances.map(item => item.groupId === body.groupId ? { ...item, order: body.ids.indexOf(item.id) } : item);
    } else {
      if (conflict && body.removed.some(item => item.kind === 'emulatorGroup')) return Response.json({
        code: 'emulator_in_use', totalCount: 10, referencingScripts: [{ id: 'reference', name: 'Nightly script' }]
      }, { status: 409 });
      for (const removal of body.removed) {
        groups = groups.filter(group => group.id !== removal.id);
        instances = instances.filter(item => item.id !== removal.id && item.groupId !== removal.id);
      }
      for (const group of body.emulatorGroups ?? []) groups = [...groups.filter(item => item.id !== group.value.id), group.value];
      for (const instance of body.emulatorInstances ?? []) instances.push(instance.value);
      for (const item of body.mergeEmulators ?? []) {
        if (instances.some(instance => instance.identification.targetId === item.identification.targetId)) continue;
        const group = groups.find(group => group.vendor === item.vendor) ?? {
          id: crypto.randomUUID(), vendor: item.vendor, displayName: 'MuMu', remark: '', order: groups.length
        };
        if (!groups.includes(group)) groups.push(group);
        instances.push({ ...item, id: crypto.randomUUID(), groupId: group.id, remark: '', order: instances.length });
      }
    }
    current = { ...current, catalogRevision: current.catalogRevision + 1,
      bundle: { ...current.bundle, emulatorGroups: groups, emulatorInstances: instances },
      revisions: [...groups.map(group => ({ id: group.id, kind: 'emulatorGroup', revision: 1 })),
        ...instances.map(item => ({ id: item.id, kind: 'emulatorInstance', revision: 1 }))] };
    return Response.json({ operationId: body.operationId, catalogRevision: current.catalogRevision, isNew: true });
  }));
  store.state.capabilities = {
    instanceId: 'emulators-fixture', hostVersion: 'fixture',
    capabilities: ['automation.read', 'automation.write', 'automation.declare', 'automation.delete']
  };
  store.state.automation = current;
  return { store, writes, initial, second, discovery, reply, scans: () => scans, signal: () => discoverSignal,
    inventory: (items: typeof result) => { result = items; }, refuseDeletes: () => { conflict = true; } };
}

function mountEmulators(fixture: ReturnType<typeof emulatorFixture>) {
  const root = document.createElement('section');
  const actions = document.createElement('div');
  actions.id = 'page-actions';
  document.body.append(actions, root);
  const app = createApp(() => h(EmulatorsPage, { store: fixture.store, visible: true }));
  app.component('PageActions', PageActions);
  app.mount(root);
  return {
    root, actions, dispose() { app.unmount(); fixture.store.dispose(); root.remove(); actions.remove(); },
    button: (label: string) => [...root.querySelectorAll('button')].find(button => button.textContent?.trim() === label)!,
    cards: () => [...root.querySelectorAll<HTMLElement>('article.entity-card')],
    add: async () => {
      const empty = root.querySelector<HTMLButtonElement>('.page-empty button[slot=actions]');
      const header = actions.querySelector('button');
      expect([empty, header].filter(Boolean)).toHaveLength(1);
      (empty ?? header)!.click();
      await nextTick();
    }
  };
}
function setField(input: HTMLInputElement, value: string): void {
  input.value = value;
  input.dispatchEvent(new Event('input', { bubbles: true }));
}
function selectOption(control: UiElement<'nexus-select'>, label: string): void {
  const value = control.options.find(option => option.label.includes(label))!.id;
  control.dispatchEvent(new CustomEvent('nexus-change', { detail: { value } }));
}
function androidScript(rootId: string, emulatorInstanceId: string): AutomationSnapshot['bundle']['scripts'][number] {
  return {
    id: crypto.randomUUID(), name: 'Game', kind: 'generic', rootId, executable: { rootId, relative: 'game.exe' },
    arguments: [], configurationPaths: [], logPaths: [], adapterResources: [], updateConfigurationAtFinish: false,
    judgement: { language: 'keywords', successKeywords: [], failureKeywords: [] },
    limits: { maximumAttempts: 1, stallTimeoutSeconds: 1, totalTimeoutSeconds: 1 },
    target: { kind: 'android', launchByHost: true, forceCloseAtEnd: false, android: { emulatorInstanceId, waitSeconds: 60, package: '' } }
  };
}
function confirm(root: HTMLElement): void {
  root.querySelector('nexus-confirm-dialog')!.shadowRoot!.querySelector<HTMLButtonElement>('[data-action="confirm"]')!.click();
}
function icon(root: ParentNode, name: string): void {
  [...root.querySelectorAll<UiElement<'nexus-icon-button'>>('nexus-icon-button')].find(button => button.icon === name)!
    .shadowRoot!.querySelector('button')!.click();
}

test('dims an account pill using effective binding enablement and keeps remarks in the footer', async () => {
  const snapshot = catalog(), rootId = crypto.randomUUID(), scriptId = crypto.randomUUID(), userId = crypto.randomUUID();
  const user = { id: userId, name: 'Account', notes: 'Account note', order: 0, bindingOverrides: {
    general: { syncEnabled: true, enabled: false, runDays: -1, maximumSuccessfulRunsPerDay: -1 },
    notification: { syncEnabled: false, notifyEnabled: false, notificationTaskIds: [] },
    advanced: { syncEnabled: false, preOnceAfterSuccess: false, postFinalOnly: false }
  } };
  const bundle = ref({ ...snapshot.bundle, users: [user], scripts: [{
    id: scriptId, name: 'Script', kind: 'generic' as const, rootId, executable: { rootId, relative: 'run.exe' },
    arguments: [], order: 0, configurationPaths: [], logPaths: [], adapterResources: [],
    limits: { maximumAttempts: 1, stallTimeoutSeconds: 0, totalTimeoutSeconds: 0 },
    judgement: { language: 'keywords' as const, successKeywords: [], failureKeywords: [] }
  }], bindings: [{
    id: crypto.randomUUID(), userId, scriptId, enabled: true, priority: 0, runDays: -1, maximumSuccessfulRunsPerDay: -1,
    preOnceAfterSuccess: false, postFinalOnly: false, notifyEnabled: false, notificationTaskIds: []
  }] });
  const store = createStore(new ControlClient(location.origin, fetch));
  const root = document.createElement('section');
  document.body.append(root);
  const app = createApp(() => h(AutomationRows, { kind: 'users', rows: bundle.value.users, bundle: bundle.value,
    store, visible: true, locked: false, summaries: new Map(), summaryNow: Date.now() }));
  app.mount(root);
  try {
    expect(root.querySelector('.named-pill.dimmed')).not.toBeNull();
    expect(root.querySelector('.entity-card-top')?.textContent).not.toContain(user.notes);
    expect(root.querySelector('.entity-card-actions .remark-viewport')?.getAttribute('title')).toBe(user.notes);
    bundle.value.users[0]!.bindingOverrides.general.syncEnabled = false;
    bundle.value.users[0]!.notes = 'Updated account note';
    await nextTick();
    expect(root.querySelector('.named-pill')).not.toBeNull();
    expect(root.querySelector('.named-pill.dimmed')).toBeNull();
    expect(root.querySelector('.entity-card-actions .remark-viewport')?.getAttribute('title')).toBe('Updated account note');
  } finally { app.unmount(); root.remove(); store.dispose(); }
});

test('merges discovery once with independent option loading and vendor diagnostics', async () => {
  const fixture = emulatorFixture(), view = mountEmulators(fixture);
  try {
    expect(view.root.querySelector('nexus-empty-state')?.shadowRoot?.querySelector('h3')?.textContent).toBe('暂未添加模拟器');
    await view.add();
    const discover = view.root.querySelector<HTMLButtonElement>('.channel-choices > button')!;
    discover.click();
    await nextTick();
    expect(discover.disabled).toBe(true);
    expect(discover.querySelector('nexus-spinner')).toBeTruthy();
    expect(view.root.querySelector<HTMLButtonElement>('.channel-choices > button:nth-child(2)')!.disabled).toBe(false);
    discover.click();
    expect(fixture.scans()).toBe(1);
    fixture.discovery.resolve(fixture.reply());
    await expect.poll(() => view.cards()[0]?.querySelector('h2')?.textContent).toBe('MuMu');
    expect(fixture.writes).toHaveLength(1);
    expect(fixture.writes[0]).toMatchObject({ mergeEmulators: [{ identification: fixture.initial.identification }] });
    expect(view.cards()[0]?.querySelector('.status-dot.success')).toBeTruthy();
    expect(view.root.querySelector('.discovery-diagnostics')?.textContent).toContain('雷电');
    await view.add();
    view.root.querySelector<HTMLButtonElement>('.channel-choices > button')!.click();
    await expect.poll(() => fixture.store.state.automation?.catalogRevision).toBe(3);
    expect(fixture.store.state.automation?.bundle.emulatorInstances).toHaveLength(1);
  } finally { view.dispose(); }
});

test('a cancelled discovery leaves the catalog intact and zero results keep manual guidance open', async () => {
  const fixture = emulatorFixture(), view = mountEmulators(fixture);
  try {
    await view.add();
    view.root.querySelector<HTMLButtonElement>('.channel-choices > button')!.click();
    view.root.querySelector('nexus-modal')!.dispatchEvent(new CustomEvent('nexus-close'));
    expect(fixture.signal()?.aborted).toBe(true);
    fixture.discovery.resolve(fixture.reply());
    await nextTick();
    expect(fixture.writes).toHaveLength(0);
    fixture.inventory([]);
    await view.add();
    [...view.root.querySelectorAll<HTMLButtonElement>('.channel-choices > button')].at(-2)!.click();
    await expect.poll(() => view.root.textContent).toContain('你可以手动添加 ADB 连接');
    expect(fixture.writes).toHaveLength(0);
  } finally { view.dispose(); }
});

test('registers a remote ADB address and converts a portable directory to its executable', async () => {
  const fixture = emulatorFixture(), view = mountEmulators(fixture);
  try {
    await view.add();
    view.root.querySelector<HTMLButtonElement>('.channel-choices > button:nth-child(2)')!.click();
    await nextTick();
    expect(view.root.querySelector<UiElement<'nexus-modal'>>('nexus-modal')?.size).toBe('wide');
    expect(view.root.querySelector('#emulator-register nexus-select[aria-required="true"]')).toBeTruthy();
    expect(view.root.querySelector('#emulator-register select, #emulator-register fieldset')).toBeNull();
    const inputs = view.root.querySelectorAll<HTMLInputElement>('#emulator-register input');
    setField(inputs[0]!, '   ');
    setField(inputs[1]!, '192.168.20.11:65536');
    setField(inputs[2]!, 'relative-adb');
    await nextTick();
    view.button('保存').click();
    expect(fixture.writes).toHaveLength(0);
    expect(document.activeElement).toBe(inputs[0]);
    expect(inputs[0]!.value).toBe('   ');
    expect([...inputs].map(input => input.getAttribute('aria-invalid'))).toEqual(['true', 'true', 'true']);
    expect(document.querySelector('body > nexus-toast[role=alert]')?.shadowRoot?.textContent)
      .toContain('请先修正无效字段「模拟器名称」后再保存。');
    setField(inputs[0]!, 'Remote Android');
    setField(inputs[1]!, '192.168.20.11:5555');
    setField(inputs[2]!, 'D:\\PortableADB\\');
    await nextTick();
    view.button('保存').click();
    await expect.poll(() => view.cards()[0]?.querySelector('h2')?.textContent).toBe('Remote Android');
    expect(fixture.writes[0]).toMatchObject({ emulatorInstances: [{ value: {
      identification: { endpoint: '192.168.20.11:5555', adbPath: 'D:\\PortableADB\\adb.exe' }
    } }] });
    icon(view.cards()[0]!, 'edit');
    await nextTick();
    const name = view.root.querySelector<HTMLInputElement>('#emulator-edit input')!;
    setField(name, '');
    view.button('保存').click();
    expect(name.getAttribute('aria-invalid')).toBe('true');
    expect(document.activeElement).toBe(name);
    view.button('添加实例').click();
    await nextTick();
    const duplicate = view.root.querySelectorAll<HTMLInputElement>('#emulator-register input');
    setField(duplicate[0]!, 'Duplicate');
    setField(duplicate[1]!, '192.168.20.11:05555');
    view.button('保存').click();
    expect(duplicate[1]!.getAttribute('aria-invalid')).toBe('true');
    expect(document.activeElement).toBe(duplicate[1]);
    expect(fixture.writes).toHaveLength(1);
  } finally { view.dispose(); }
});

test('switching emulator vendors clears the manual scan timestamp and retains discovered choices', async () => {
  const fixture = emulatorFixture(), view = mountEmulators(fixture);
  try {
    await view.add();
    view.root.querySelector<HTMLButtonElement>('.channel-choices > button:nth-child(2)')!.click();
    await nextTick();
    const vendor = view.root.querySelector<UiElement<'nexus-select'>>('#emulator-register nexus-select')!;
    selectOption(vendor, 'MuMu');
    await nextTick();
    view.button('扫描厂商实例').click();
    fixture.discovery.resolve(fixture.reply());
    await expect.poll(() => view.root.querySelector<HTMLTimeElement>('.scan-feedback time')?.dateTime).toBeTruthy();

    selectOption(vendor, '雷电');
    await nextTick();
    expect(view.root.querySelector('.scan-feedback time')).toBeNull();
    selectOption(vendor, 'MuMu');
    await nextTick();
    expect(view.root.querySelector('.scan-feedback time')).toBeNull();
    expect(view.root.querySelector('.scan-feedback')?.textContent).toContain('其中 1 个可登记');
    expect(view.root.querySelector<UiElement<'nexus-select'>>('.scan-row nexus-select')?.options[0]?.label).toContain('MuMu One');
    expect(fixture.scans()).toBe(1);
  } finally { view.dispose(); }
});

test('adds, reorders and unregisters vendor instances, and names scripts protecting group deletion', async () => {
  const fixture = emulatorFixture(), view = mountEmulators(fixture);
  try {
    await view.add();
    view.root.querySelector<HTMLButtonElement>('.channel-choices > button')!.click();
    fixture.discovery.resolve(fixture.reply());
    await expect.poll(() => view.cards().length).toBe(1);
    icon(view.cards()[0]!, 'edit');
    await nextTick();
    expect(view.root.querySelector<UiElement<'nexus-modal'>>('nexus-modal')?.size).toBe('wide');
    expect(view.root.querySelector<HTMLInputElement>('#emulator-edit input[readonly]')?.value).toBe('MuMu');
    view.button('添加实例').click();
    await nextTick();
    expect(view.root.querySelector('.scan-feedback')?.textContent).toContain('均已登记');
    view.button('扫描厂商实例').click();
    await expect.poll(() => view.root.querySelector('.scan-feedback')?.textContent).toContain('暂无新增可登记实例');
    fixture.inventory([fixture.initial, fixture.second]);
    view.button('扫描厂商实例').click();
    await expect.poll(() => view.root.querySelector('.scan-feedback')?.textContent).toContain('发现 1 个可登记新实例');
    expect(view.root.querySelector('.scan-feedback time')?.textContent).toMatch(/\d{2}:\d{2}:\d{2}/);
    const dropdown = view.root.querySelector('#emulator-register nexus-select')!;
    dropdown.dispatchEvent(new CustomEvent('nexus-change', { detail: { value: '0' } }));
    await nextTick();
    view.button('保存').click();
    await expect.poll(() => view.root.querySelectorAll('.registered-instance').length).toBe(2);
    const handles = view.root.querySelectorAll<HTMLElement>('.registered-instance nexus-drag-handle');
    handles[0]!.focus();
    handles[0]!.shadowRoot!.querySelector('button')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }));
    await expect.poll(() => view.root.querySelector('.registered-instance')?.textContent).toContain('MuMu Two');
    expect(fixture.writes.at(-1)).toMatchObject({ kind: 'emulatorInstance' });
    icon(view.root.querySelector('.registered-instance')!, 'trash');
    await nextTick();
    confirm(view.root);
    await expect.poll(() => view.root.querySelectorAll('.registered-instance').length).toBe(1);
    expect(fixture.writes.at(-1)).toMatchObject({ removed: [{ kind: 'emulatorInstance' }] });
    view.root.querySelector('nexus-modal')!.dispatchEvent(new CustomEvent('nexus-close'));
    await expect.poll(() => view.root.querySelector('nexus-modal')).toBeNull();
    fixture.refuseDeletes();
    icon(view.cards()[0]!, 'trash');
    await nextTick();
    confirm(view.root);
    await expect.poll(() => view.root.querySelector('nexus-confirm-dialog')?.shadowRoot?.querySelector('p')?.textContent)
      .toContain('Nightly script');
    expect(view.cards()).toHaveLength(1);
  } finally { view.dispose(); }
});

test('reorders emulator cards across the two columns and collapses to one column at 960px', async () => {
  await page.viewport(1100, 760);
  const fixture = emulatorFixture();
  const current = fixture.store.state.automation!;
  const groups = ['First', 'Second', 'Third'].map((displayName, order) =>
    ({ id: crypto.randomUUID(), displayName, order, vendor: 'adb' as const, remark: '' }));
  Object.assign(current.bundle, { emulatorGroups: groups });
  const view = mountEmulators(fixture);
  try {
    const [first, second, third] = view.cards();
    const list = view.root.querySelector<HTMLElement>('nexus-sortable-list')!;
    const start = first!.getBoundingClientRect(), target = second!.getBoundingClientRect();
    expect(start.top).toBe(target.top);
    expect(target.left).toBeGreaterThan(start.left);
    expect(third!.getBoundingClientRect().top).toBeGreaterThan(start.top);
    // Synthetic pointer events exercise the real grid hit test with browser layout.
    list.setPointerCapture = () => {};
    const handle = first!.querySelector('nexus-drag-handle')!;
    const point = handle.getBoundingClientRect();
    const move = (type: string, x: number, y: number) => new PointerEvent(type, {
      pointerId: 1, clientX: x, clientY: y, bubbles: true, composed: true
    });
    handle.dispatchEvent(move('pointerdown', point.left + 8, point.top + 8));
    list.dispatchEvent(move('pointermove', target.left + 30, target.top + 20));
    list.dispatchEvent(move('pointerup', target.left + 30, target.top + 20));
    await expect.poll(() => view.cards()[0]?.querySelector('h2')?.textContent).toBe('Second');
    expect(fixture.writes.at(-1)).toMatchObject({ kind: 'emulatorGroup', ids: [groups[1]!.id, groups[0]!.id, groups[2]!.id] });
    await page.viewport(960, 760);
    expect(getComputedStyle(list).gridTemplateColumns.split(' ')).toHaveLength(1);
  } finally { view.dispose(); }
});

test('Android and PC share launch and wait positions, with a required custom instance select', async () => {
  const store = createStore(new ControlClient(location.origin, fetch));
  const state = catalog(), id = crypto.randomUUID(), rootId = crypto.randomUUID(), groupId = crypto.randomUUID();
  const instance = { ...vendorInstance('1', 'MuMu One', 5555), id, groupId, remark: '', order: 0 };
  store.state.automation = { ...state, roots: [{ id: rootId, revision: 1, path: 'D:\\Scripts' }], bundle: { ...state.bundle,
    roots: [{ id: rootId, name: 'Scripts', kind: 'script' }],
    emulatorGroups: [{ id: groupId, displayName: 'MuMu', vendor: 'mumu', remark: '', order: 0 }], emulatorInstances: [instance] } };
  const script = androidScript(rootId, id);
  const root = document.createElement('div');
  const current = ref(script);
  const app = createApp(() => h(GameFields, { modelValue: current.value, store }));
  app.component('FormSelect', FormSelect);
  document.body.append(root);
  app.mount(root);
  try {
    const fields = root.querySelector('.game-grid')!;
    expect(fields.children).toHaveLength(4);
    expect(fields.querySelector('select')).toBeNull();
    const instance = fields.children[0]?.querySelector('nexus-select');
    expect(instance?.getAttribute('aria-required')).toBe('true');
    expect(instance?.options[0]?.label).toContain('MuMu · MuMu One · ADB 5555');
    expect(fields.querySelector('nexus-text-input')?.hasAttribute('required')).toBe(false);
    expect(fields.children[2]?.querySelector('nexus-select')).toBeTruthy();
    expect(fields.children[3]?.querySelector('nexus-number-input')).toBeTruthy();
    const launchTop = fields.children[2]!.getBoundingClientRect().top;
    expect(prepareScript(store, script).value.target?.android).toEqual({ emulatorInstanceId: id, waitSeconds: 60 });
    scriptPaths(store, script);
    expect(prepareScript(store, script).value.target?.android).toEqual({ emulatorInstanceId: id, waitSeconds: 60 });
    current.value = { ...script, target: undefined };
    await nextTick();
    expect(fields.children[0]?.querySelector('nexus-path-picker')).toBeTruthy();
    expect(fields.children[2]!.getBoundingClientRect().top).toBe(launchTop);
  } finally { app.unmount(); store.dispose(); root.remove(); }
});

test('reordering registered emulator options keeps an unchanged script draft clean', async () => {
  const store = createStore(new ControlClient(location.origin, fetch));
  const state = catalog(), groupId = crypto.randomUUID();
  const instances = [vendorInstance('1', 'MuMu One', 5555), vendorInstance('2', 'MuMu Two', 5557)].map((item, order) =>
    ({ ...item, id: crypto.randomUUID(), groupId, remark: '', order }));
  const [first, second] = instances;
  store.state.automation = { ...state, bundle: { ...state.bundle,
    emulatorGroups: [{ id: groupId, displayName: 'MuMu', vendor: 'mumu', remark: '', order: 0 }], emulatorInstances: instances } };
  const script = androidScript(crypto.randomUUID(), first!.id);
  const current = ref(script);
  const root = document.createElement('div');
  document.body.append(root);
  const app = createApp(() => h(EmulatorFields, { modelValue: current.value, store,
    'onUpdate:modelValue': value => { current.value = value; } }));
  const presentation = new DraftPresentation(true);
  app.mount(root);
  presentation.attach(root);
  try {
    const control = root.querySelector<UiElement<'nexus-select'>>('nexus-select')!;
    expect(control.options[0]?.label).toContain('MuMu One');
    expect(presentation.state.changed).toBe(false);

    const automation = store.state.automation!;
    store.state.automation = { ...automation, bundle: { ...automation.bundle,
      emulatorInstances: [{ ...first!, order: 1 }, { ...second!, order: 0 }] } };
    await nextTick();
    expect(control.options[0]?.label).toContain('MuMu Two');
    expect(current.value.target?.android?.emulatorInstanceId).toBe(first!.id);
    expect(presentation.state.changed).toBe(false);

    selectOption(control, 'MuMu Two');
    await nextTick();
    expect(current.value.target?.android?.emulatorInstanceId).toBe(second!.id);
    expect(presentation.state.changed).toBe(true);
    current.value = script;
    await nextTick();
    expect(presentation.state.changed).toBe(false);
  } finally { presentation.detach(); app.unmount(); store.dispose(); root.remove(); }
});

test('FormSelect tracks empty and duplicate options by their form value', async () => {
  const value = ref('');
  const root = document.createElement('div');
  const app = createApp(() => h(FormSelect, { modelValue: value.value, 'aria-label': 'Selection',
    'onUpdate:modelValue': next => { value.value = String(next); } }, { default: () => [
    h('option', { value: '' }, 'None'), h('option', { value: 'shared' }, 'First choice'),
    h('option', { value: 'shared' }, 'Second choice')
  ] }));
  const presentation = new DraftPresentation(true);
  document.body.append(root);
  app.mount(root);
  presentation.attach(root);
  try {
    const control = root.querySelector<UiElement<'nexus-select'>>('nexus-select')!;
    expect(new Set(control.options.map(option => option.id)).size).toBe(3);
    expect(presentation.state.changed).toBe(false);
    selectOption(control, 'Second choice');
    await nextTick();
    expect(value.value).toBe('shared');
    expect(presentation.state.changed).toBe(true);
    selectOption(control, 'None');
    await nextTick();
    expect(value.value).toBe('');
    expect(presentation.state.changed).toBe(false);
  } finally { presentation.detach(); app.unmount(); root.remove(); }
});

test('caps the avatar stack while preserving the accessible execution order', () => {
  const items = Array.from({ length: 7 }, (_, i) => ({
    id: String(i), name: 'Script ' + i, fallback: String(i)
  }));
  const root = document.createElement('div');
  const app = createApp(() => h(AvatarStack, { items, kind: 'queues' }));
  app.mount(root);
  try {
    expect(root.querySelector('.avatar-stack')?.getAttribute('aria-label')).toBe(items.map(item => item.name).join(' · '));
    expect(root.textContent).toContain('+2');
    expect(root.querySelectorAll('.stack-avatar')).toHaveLength(5);
  } finally {
    app.unmount();
  }
});

test('remarks only scroll on overflow and render a spacer for whitespace', async () => {
  const root = document.createElement('div');
  root.style.width = '140px';
  document.body.append(root);
  const text = ref('  ');
  const app = createApp(() => h(CardRemark, { text: text.value }));
  app.mount(root);
  try {
    expect(root.querySelector('.card-remark')?.childElementCount).toBe(0);
    text.value = 'Short remark';
    await nextTick();
    expect(root.querySelector('.remark-viewport')?.getAttribute('title')).toBe(text.value);
    expect(root.querySelector('.scrolling')).toBeNull();
    text.value = 'Long remark with enough text to scroll across the footer. '.repeat(3);
    await expect.poll(() => root.querySelector('.scrolling')?.getAttribute('tabindex')).toBe('0');
    text.value = 'Short again';
    await expect.poll(() => root.querySelector('.scrolling')).toBeNull();
  } finally { app.unmount(); root.remove(); }
});

test('charts both outcomes for 15 days and removes the chart on a read error', async () => {
  const dates = Array.from({ length: 15 }, (_, i) => '2026-11-' + String(i + 1).padStart(2, '0'));
  const series = { dates, succeeded: dates.map((_, i) => i), failed: dates.map((_, i) => i % 2) };
  const current = ref<typeof series | 'unavailable'>(series);
  const root = document.createElement('div');
  const app = createApp(() => h(OutcomeTrend, { series: current.value }));
  const previous = locale.value;
  locale.value = 'en-US';
  app.mount(root);
  try {
    expect(root.querySelectorAll('svg')).toHaveLength(1);
    expect(root.querySelector('svg')?.getAttribute('viewBox')).toBe('0 0 420 42');
    expect(root.querySelector('.trend-legend')?.textContent).toContain('Success 105');
    expect(root.querySelectorAll('svg circle')).toHaveLength(0);
    expect(root.querySelector('.trend-failure-line')?.getAttribute('stroke-dasharray')).toBe('4 3');
    root.querySelector('svg')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Home' }));
    await nextTick();
    expect(root.querySelector('svg')?.getAttribute('aria-label')).toBe('2026-11-01 · Success 0 · Failure 0');
    expect(root.querySelector('.trend-cursor')).toBeTruthy();
    current.value = 'unavailable';
    await nextTick();
    expect(root.querySelector('svg')).toBeNull();
    expect(root.textContent).toContain('Statistics unavailable');
  } finally {
    app.unmount();
    locale.value = previous;
  }
});

test.each([
  ['scripts', 'records.read', '/control/v1/records/summary/scripts/days', 'scriptId'],
  ['notifications', 'notifications.read', '/control/v1/notifications/summary/days', 'taskId']
] as const)('reads %s trends once per catalog and discards a stale response after hiding', async (kind, capability, path, idKey) => {
  const shown = ref(true), revision = ref(1);
  const pending = Promise.withResolvers<Response>();
  const requests: (AbortSignal | null | undefined)[] = [];
  const dates = Array.from({ length: 15 }, (_, i) => '2026-11-' + String(i + 1).padStart(2, '0'));
  const succeeded = dates.map(() => 0), failed = dates.map(() => 0);
  const store = createStore(new ControlClient(location.origin, async (url, init) => {
    expect(new URL(String(url)).pathname).toBe(path);
    requests.push(init?.signal);
    if (requests.length === 2) return pending.promise;
    if (requests.length === 3) return Response.json({ code: 'access_denied' }, { status: 403 });
    return Response.json({ dates, timeZone: 'Asia/Tokyo',
      items: ['a', 'b'].map(id => ({ [idKey]: id, succeeded, failed })) });
  }));
  store.state.capabilities = { instanceId: 'trends', hostVersion: 'fixture', capabilities: [capability] };
  const root = document.createElement('div');
  const app = createApp({
    setup() {
      const trend = useOutcomeTrends(store, kind, () => shown.value, () => revision.value);
      return () => h('div', ['a', 'b'].map(id => h(OutcomeTrend, { key: id, series: trend(id) })));
    }
  });
  app.mount(root);
  try {
    await expect.poll(() => root.querySelectorAll('svg').length).toBe(2);
    expect(requests).toHaveLength(1);
    store.state.events = { mutationSequence: 2 };
    await expect.poll(() => requests.length).toBe(2);
    shown.value = false;
    await nextTick();
    expect(requests[1]?.aborted).toBe(true);
    pending.resolve(Response.json({ dates, timeZone: 'Asia/Tokyo', items: [{ [idKey]: 'a', succeeded, failed }] }));
    revision.value = 2;
    shown.value = true;
    await expect.poll(() => requests.length).toBe(3);
    await expect.poll(() => root.textContent).toContain('统计不可用');
    expect(root.querySelector('svg')).toBeNull();
  } finally {
    app.unmount();
    store.dispose();
  }
});
