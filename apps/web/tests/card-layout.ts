import { createApp, h, nextTick } from 'vue';
import { contractFingerprint, sdkVersion } from '@nexuspipeline/extension-sdk';
import { locale } from '../src/app/locale';
import { createStore } from '../src/app/store';
import { ControlClient } from '../src/control/client';
import type { AccountSummary } from '../src/control/automation';
import type { AutomationBundle } from '../src/control/wire.generated';
import AutomationRows from '../src/pages/AutomationRows.vue';
import CardRemark from '../src/components/CardRemark.vue';
import EmulatorsPage from '../src/pages/EmulatorsPage.vue';
import NotificationsPage from '../src/pages/NotificationsPage.vue';
import { newNotification, type NotificationChannel } from '../src/pages/notification-types';
import { emulatorScope, publishEmulatorInventory } from '../src/pages/emulator-presentation';
import { FrontendRegistry, registryKey } from '../src/extensions/frontend-registry';
import PageActions from '../src/components/PageActions.vue';
import { registerElements } from '../src/ui/register-elements';
import '../src/styles/theme.css';
import '../src/styles/workspace.css';

const now = Date.parse('2026-12-07T00:00:00Z');
const note = `Automation\n  résumé ${'😀'.repeat(250)}`;
const scripts: AutomationBundle['scripts'] = [0, 1, 2].map(index => ({
  id: `script-${index}`, name: `Script ${index}`, kind: 'generic', rootId: 'root',
  executable: { rootId: 'root', relative: 'run.exe' }, arguments: [], configurationPaths: [], logPaths: [],
  limits: { maximumAttempts: 1, stallTimeoutSeconds: index === 0 ? 0 : 30, totalTimeoutSeconds: 0 },
  judgement: { language: 'keywords', successKeywords: index === 2 ? [] : ['done'], failureKeywords: [] },
  target: { kind: 'android', launchByHost: index !== 2, forceCloseAtEnd: false },
  updateConfigurationAtFinish: false, adapterResources: []
}));
const queues: AutomationBundle['queues'] = [0, 1, 2, 3].map(order => ({
  id: `queue-${order}`, name: `Queue ${order}`, order, runOnStartup: order === 2, notifyEnabled: order > 0,
  completionAction: order === 1 ? 'hibernate' : 'none', notificationTaskIds: [], scheduleEnabled: true,
  scriptIds: scripts.slice(0, order).map(script => script.id)
}));
const users = [0, 1, 2, 3].map(order => ({ id: `user-${order}`, name: `Account ${order}`, order, notes: order === 0 ? note : '' }));
const bundle: AutomationBundle = {
  format: 'nexus.automation.bundle', version: 1, bundleId: 'fixture', createdAt: new Date(now).toISOString(), exportKind: 'definitions',
  roots: [], scripts, queues, users, attachments: [], emulatorGroups: [], emulatorInstances: [],
  schedules: [0, 1, 3].map(order => ({ id: `schedule-${order}`, queueId: `queue-${order}`, enabled: order !== 3,
    timeZoneId: 'UTC', weekdays: [1], localMinute: 252, missedPolicy: 'skip' })),
  bindings: users.flatMap(user => scripts.slice(0, user.order).map((script, priority) => ({
    id: `${user.id}-${script.id}`, userId: user.id, scriptId: script.id, enabled: true, priority,
    notifyEnabled: false, notificationTaskIds: []
  })))
};
const summaries = new Map<string, AccountSummary>([
  ['user-0', { userId: 'user-0', summaryReason: 'no_bindings', summaryTone: 'muted', activeCount: 0, runId: null, nextRunAt: null, queueId: null }],
  ['user-1', { userId: 'user-1', summaryReason: 'latest', summaryTone: 'ok', activeCount: 1, runId: 'run-1',
    nextRunAt: '2026-12-07T04:12:00Z', queueId: 'queue-1' }],
  ['user-2', { userId: 'user-2', summaryReason: 'latest', summaryTone: 'bad', activeCount: 0, runId: 'run-2',
    nextRunAt: '2026-12-08T04:00:00Z', queueId: 'queue-1' }]
]);
const emulatorGroups = (['mumu', 'ldplayer', 'bluestacks', 'adb'] as const).map((vendor, order) => ({
  id: vendor, vendor, displayName: vendor, remark: '', order
}));
const emulatorInstances = emulatorGroups.flatMap(({ id: groupId, order: count }) =>
  Array.from({ length: count === 3 ? 5 : count }, (_, order) => ({
    id: `${groupId}-${order}`, groupId, displayName: `Emulator ${order}`, remark: '', order,
    identification: { endpoint: `127.0.0.1:${5555 + count * 10 + order}` }
  })));
const channels: NotificationChannel[] = ['feishu', 'wecom', 'discord', 'slack', 'generic', 'smtp'];
const notificationTasks = channels.map((channel, index) => ({ ...newNotification(channel),
  id: channel, name: channel, revision: 1, isEnabled: index % 2 === 0
}));

function equal(actual: unknown, expected: unknown, label: string) {
  if (JSON.stringify(actual) !== JSON.stringify(expected)) throw new Error(`${label}: ${JSON.stringify(actual)}`);
}

async function inspectMarquee(view: HTMLElement) {
  const track = view.querySelector<HTMLElement>('.remark-track')!;
  const animation = track.getAnimations()[0]!;
  const duration = Number(animation.effect!.getTiming().duration);
  animation.pause();
  await animation.ready;
  const position = (fraction: number) => {
    animation.currentTime = duration * fraction;
    return track.getBoundingClientRect().left;
  };
  equal(position(0), position(.05), 'Pause at the start of the remark');
  equal(position(.95), position(.99), 'Pause at the end of the remark');
  const speed = (position(.25) - position(.75)) / (duration * .5 / 1000);
  equal(Math.round(speed * 100) / 100, 32, 'Remark travel speed');
  view.focus();
  equal(getComputedStyle(track).animationPlayState, 'paused', 'Focused marquee');
}

async function inspectExtensionBadge(registry: FrontendRegistry, mount: HTMLElement) {
  const extensionId = 'badge-fixture';
  const owner = await registry.activate({ format: 'nexus.extension.manifest', version: 1, extensionId,
    artifactName: 'Fixture', displayName: 'Fixture', packageVersion: '0.1.0', kind: 'managed-code', minHostVersion: '0.18.0',
    sdkVersion, contractFingerprint, capabilities: ['ui.contribute'], permissions: {},
    managed: { entryAssembly: 'Fixture.dll', entryType: 'Fixture.Extension' }, frontend: { entry: 'web/main.js', styles: [], sdkVersion } },
  { extensionId, sdkVersion, contractFingerprint, activate(context) {
    context.registerSurface({ id: 'wide-badge', target: 'automation.users.badges', mount(surface) {
      const badge = document.createElement('nexus-badge');
      badge.setAttribute('label', 'Wide badge from extension');
      badge.style.minWidth = '640px';
      surface.element.append(badge);
    } });
  } });
  try {
    await nextTick();
    await registry.settled(new AbortController().signal);
    const card = mount.querySelector<HTMLElement>('.users article')!;
    card.scrollIntoView();
    const meta = card.querySelector<HTMLElement>('.entity-card-meta')!;
    const badge = meta.querySelector<HTMLElement>('.surface-outlet nexus-badge')!;
    const bounds = meta.getBoundingClientRect(), wide = badge.getBoundingClientRect();
    equal([getComputedStyle(meta).overflowX, bounds.height, bounds.right <= card.getBoundingClientRect().right], ['hidden', 21, true], 'Extension badge clipping');
    equal(wide.right > bounds.right && !document.elementsFromPoint(bounds.right + 2, wide.top + 2).includes(badge), true, 'Wide badge stays inside the card');
  } finally { await owner.dispose(); }
}

function inspectCards(list: Element, labels: string[][]) {
  const cards = [...list.querySelectorAll<HTMLElement>('article')];
  equal(new Set(cards.map(card => card.getBoundingClientRect().height)).size, 1, 'Card heights');
  const middles = cards.map(card => card.querySelector('.entity-card-middle')!);
  equal(middles.map(middle => middle.getBoundingClientRect().height), cards.map(() => 76), 'Middle heights');
  equal(cards.map(card => getComputedStyle(card.querySelector('.entity-card-actions')!).borderTopWidth),
    cards.map(() => '0px'), 'Card footers have no separator');
  equal(list.querySelectorAll('.trend-guide, hr').length, 0, 'Cards have no internal guide lines');
  equal(middles.filter(middle => !middle.classList.contains('empty-well')).map(middle => getComputedStyle(middle).borderTopWidth),
    middles.filter(middle => !middle.classList.contains('empty-well')).map(() => '0px'), 'Populated outer borders');
  for (const [index, expected] of labels.entries()) {
    const meta = cards[index]!.querySelector('.entity-card-meta')!;
    const badges = [...meta.querySelectorAll('nexus-badge')];
    equal(badges.map(badge => badge.shadowRoot?.querySelector('span')?.textContent), expected, 'Badge labels');
    equal(new Set(badges.map(badge => badge.getBoundingClientRect().top)).size, 1, 'Badge baseline');
  }
}

export async function cardLayout() {
  registerElements(customElements);
  const client = new ControlClient(location.origin, async input => {
    switch (new URL(String(input)).pathname) {
      case '/control/v1/notifications': return Response.json({ revision: 1, maximumTasks: 12, tasks: notificationTasks });
      case '/control/v1/notifications/summary/days': return Response.json({ items: [] });
      default: return Response.json({ code: 'fixture_unavailable' }, { status: 503 });
    }
  });
  const store = createStore(client);
  store.state.capabilities = { instanceId: 'fixture', hostVersion: 'fixture', capabilities: ['notifications.read'] };
  store.state.automation = { bundle: { ...bundle, emulatorGroups, emulatorInstances }, catalogRevision: 1, roots: [], revisions: [] };
  publishEmulatorInventory(store, emulatorScope(store), emulatorGroups.slice(1, 3).map(group => ({
    vendor: group.vendor, diagnostics: [], instances: emulatorInstances.filter(item => item.groupId === group.id).map(item => ({
      ...item, status: group.vendor === 'bluestacks' && item.order === 0 ? 'online' : 'stopped', port: undefined
    }))
  })));
  const registry = new FrontendRegistry({ locale: 'zh-CN', appearance: 'light', translate: (_id, text) => text }, undefined);
  const mount = document.body.appendChild(document.createElement('section'));
  mount.style.width = '360px';
  const app = createApp(() => h('div', [
    h('div', { id: 'page-actions' }),
    ...(['queues', 'users', 'scripts'] as const).map(kind => h(AutomationRows, {
      kind, rows: [...bundle[kind]], bundle, store, visible: true, locked: false, summaries, summaryNow: now
    })),
    h('section', { class: 'test-emulators' }, [h(EmulatorsPage, { store, visible: true })]),
    h('section', { class: 'test-notifications' }, [h(NotificationsPage, { store, visible: true })]),
    h('div', { class: 'short-remark', style: { width: '110px' } }, [h(CardRemark, { text: 'A short note that overflows' })])
  ]));
  app.component('PageActions', PageActions);
  app.provide(registryKey, registry);
  app.mount(mount);
  const list = (kind: string) => mount.querySelector(`.${kind}`)!;
  try {
    await nextTick();
    inspectCards(list('queues'), [['手动', '无操作', '通知关'], ['定时', '休眠', '通知开'], ['自启', '无操作', '通知开'], ['手动', '无操作', '通知开']]);
    inspectCards(list('users'), [['未配置', '无定时'], ['最近正常', '04:12 后', '运行中'], ['有异常', '1天4时后']]);
    inspectCards(list('scripts'), [['通用', '安卓', '长时'], ['通用', '安卓', '关键字'], ['通用', '无判定']]);
    inspectCards(list('test-emulators'), [['MuMu', '未登记'], ['雷电', '空闲'], ['BlueStacks', '1 运行中'], ['ADB', '未检测']]);
    const chip = mount.querySelector<HTMLElement>('.emu-single .emu-chip')!;
    const grid = mount.querySelector<HTMLElement>('.emu-grid')!;
    equal([chip.offsetHeight, grid.offsetHeight, getComputedStyle(grid).gridTemplateRows], [76, 76, '34px 34px'], 'Emulator slot');
    const pair = mount.querySelector<HTMLElement>('.emu-pair')!;
    const pairChips = [...pair.querySelectorAll<HTMLElement>('.emu-chip')];
    equal([pair.offsetHeight, getComputedStyle(pair).rowGap, pairChips.map(item => item.offsetHeight),
      pairChips.map(item => item.offsetWidth)], [76, '8px', [34, 34], [pair.offsetWidth, pair.offsetWidth]], 'Two full-width instances');
    equal(pairChips.map(item => item.querySelector('.emu-chip-port')?.textContent), ['127.0.0.1:5575', '127.0.0.1:5576'], 'Pair endpoints');
    equal([...list('test-emulators').querySelectorAll<HTMLElement>('article')].map(card => card.offsetHeight), [221, 221, 221, 221], 'Emulator card heights');
    await new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
    inspectCards(list('test-notifications'), [['飞书', '启用'], ['企微', '停用'], ['Discord', '启用'], ['Slack', '停用'], ['Webhook', '启用'], ['SMTP', '停用']]);
    locale.value = 'en-US';
    await nextTick();
    inspectCards(list('queues'), [['Manual', 'No action', 'Notify off'], ['Schedule', 'Hibernate', 'Notify on']]);
    inspectCards(list('users'), [['Not configured', 'No schedule'], ['Healthy', 'In 04:12', 'Running']]);
    inspectCards(list('test-emulators'), [['MuMu', 'Unregistered'], ['LDPlayer', 'Idle']]);
    inspectCards(list('test-notifications'), [['Feishu', 'Enabled'], ['WeCom', 'Disabled']]);
    const view = mount.querySelector<HTMLElement>('.remark-viewport')!;
    const original = view.querySelector<HTMLElement>('.remark-text')!;
    await new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
    equal(view.title, note, 'Full remark title');
    const text = original.textContent!;
    equal([text.startsWith('Automation résumé '), text.endsWith('…'), Array.from(text).length], [true, true, 240], 'Remark normalization');
    await inspectMarquee(view);
    await inspectMarquee(mount.querySelector('.short-remark .remark-viewport')!);
    await inspectExtensionBadge(registry, mount);
  } finally {
    locale.value = 'zh-CN';
    app.unmount();
    store.dispose();
    mount.remove();
  }
}
