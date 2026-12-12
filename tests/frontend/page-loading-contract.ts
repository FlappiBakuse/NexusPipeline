import { createApp, h, nextTick, ref } from 'vue';
import QueueFields from '../../apps/web/src/pages/QueueFields.vue';
import PluginsPage from '../../apps/web/src/pages/PluginsPage.vue';
import { createLocalPlugins, localPluginsKey } from '../../apps/web/src/pages/local-plugins';
import { createStore } from '../../apps/web/src/app/store';
import { ControlClient } from '../../apps/web/src/control/client';
import type { AutomationBundle } from '../../apps/web/src/control/wire.generated';
import { t } from '../../apps/web/src/app/locale';

export async function pageLoadingContract(fixture: HTMLElement, check: (value: unknown, name: string) => void): Promise<void> {
  let respond!: (value: Response) => void;
  const paths: string[] = [];
  const client = new ControlClient(location.origin, input => new Promise(resolve => {
    paths.push(new URL(String(input)).pathname); respond = resolve;
  }));
  const store = createStore(client);
  store.state.capabilities = { instanceId: 'page-fixture', hostVersion: '0.18.0', capabilities: [] };
  store.state.events = {};
  const mount = document.createElement('section'); fixture.append(mount);
  const plugins = createApp({ render: () => h(PluginsPage, { store, visible: true }) });
  plugins.provide(localPluginsKey, createLocalPlugins(store));
  plugins.mount(mount);
  try {
    await nextTick();
    check(mount.querySelector('nexus-loading-state')?.shadowRoot?.querySelector('[role=progressbar]'),
      'plugin center shows the shared progress animation while its first catalog is pending');
    check(!mount.querySelector('nexus-empty-state.page-empty'), 'pending plugins are not reported as an empty search');
    for (let i = 0; i < 50 && !paths.length; i++) await new Promise(resolve => setTimeout(resolve, 10));
    respond(Response.json({ hasReleaseTrust: false, items: [] }));
    for (let i = 0; i < 50 && mount.querySelector('nexus-loading-state'); i++)
      await new Promise(resolve => setTimeout(resolve, 10));
    const empty = mount.querySelector('nexus-empty-state.page-empty');
    check(!mount.querySelector('nexus-loading-state') && empty,
      'a completed empty plugin list replaces the progress animation');
    if (empty) {
      const frame = getComputedStyle(empty);
      check(frame.borderTopWidth === '0px' && frame.boxShadow === 'none', 'the inline empty state stays flat');
    }
    store.state.preparationRevision++;
    await nextTick();
    check(mount.querySelector('nexus-loading-state'),
      'preparation retry refreshes an already visible page without navigation');
    respond(Response.json({ hasReleaseTrust: false, items: [] }));
    for (let i = 0; i < 50 && mount.querySelector('nexus-loading-state'); i++)
      await new Promise(resolve => setTimeout(resolve, 10));
    check(!mount.querySelector('nexus-loading-state'), 'the visible page consumes the recovered readonly snapshot');
    store.state.capabilities.capabilities = ['extensions.read', 'extensions.write'];
    store.state.preparationRevision++;
    await nextTick();
    respond(Response.json({ hasReleaseTrust: false, items: [{
      extensionId: 'damaged-plugin', installedRevision: 1, isInstalled: true, desiredEnabled: false,
      activationId: null, unavailableReason: 'extension_files_changed', packageVersion: '0.5.0',
      kind: 'managed-code', artifactName: 'DamagedPlugin', capabilities: [], metadata: null
    }] }));
    for (let i = 0; i < 50 && !mount.querySelector('.plugin-details'); i++)
      await new Promise(resolve => setTimeout(resolve, 10));
    respond(Response.json({ code: 'extension_manifest_missing' }, { status: 503 }));
    check(mount.querySelectorAll('.plugin-list-items > button.plugin-row').length === 1 &&
      mount.querySelectorAll('.plugin-list button').length === 1, 'the plugin list only contains the selection button');
    const remove = () => [...mount.querySelectorAll<HTMLButtonElement>('.plugin-details .detail-actions button')]
      .find(button => button.textContent?.trim() === t('卸载插件'));
    const detailError = () => mount.querySelector('.plugin-details nexus-toast[role=alert]:popover-open');
    for (let i = 0; i < 50 && (!detailError() || remove()?.disabled); i++)
      await new Promise(resolve => setTimeout(resolve, 10));
    check(detailError() && remove() && !remove()!.disabled,
      'a damaged local plugin remains removable when its installed documents are unavailable');
    const badges = (selector: string) => [...mount.querySelectorAll(selector + ' .badges nexus-badge')]
      .map(badge => badge.shadowRoot?.querySelector('span')?.textContent);
    check(JSON.stringify(badges('.plugin-row')) === JSON.stringify([t('通用插件'), t('已损坏')]) &&
      [...mount.querySelectorAll('.plugin-facts dd')].some(value => value.textContent === t('通用插件')) &&
      mount.querySelector('.plugin-details .detail-status')?.shadowRoot?.querySelector('span')?.textContent === t('已损坏'),
    'the list and detail show the same type and damage status');
    check(![...mount.querySelectorAll('.plugin-facts dt')].some(term => term.textContent === t('来源')),
      'plugin details omit the internal source');
    remove()!.click();
    await nextTick();
    const confirmation = document.querySelector('nexus-confirm-dialog');
    check(confirmation, 'removing a damaged local plugin retains the business confirmation');
    confirmation?.dispatchEvent(new CustomEvent('nexus-cancel'));
    for (let i = 0; i < 50 && document.querySelector('nexus-confirm-dialog'); i++)
      await new Promise(resolve => setTimeout(resolve, 10));
    check(!paths.some(path => path.includes('/catalog') || path.endsWith('/apply')),
      'a cancelled local removal requires no catalog access and sends no uninstall command');
  } finally { plugins.unmount(); }
  const schedule = { id: 'schedule', queueId: 'queue', weekdays: [], localMinute: 330, enabled: true, order: 0 };
  const bundle = { scripts: [], schedules: [schedule], users: [], bindings: [], queues: [], attachments: [], roots: [] } as unknown as AutomationBundle;
  const changed = ref<readonly AutomationBundle['schedules'][number][]>([schedule as AutomationBundle['schedules'][number]]);
  const fields = ref<InstanceType<typeof QueueFields>>();
  const queue = createApp({ render: () => h(QueueFields, { store, bundle,
    modelValue: { id: 'queue', name: '', scriptIds: [], notificationTaskIds: [], runOnStartup: false, scheduleEnabled: true } as never,
    ref: fields, schedules: changed.value, 'onUpdate:schedules': value => { changed.value = value; }
  }) });
  queue.mount(mount);
  try {
    await nextTick();
    check(!mount.querySelector('.weekdays'), 'saved schedule cards start collapsed');
    check(await fields.value?.validate() === false, 'a missing weekday blocks validation');
    const days = [...mount.querySelectorAll<HTMLButtonElement>('.weekdays button')];
    check(days.length === 7 && days.every(day => !day.labels?.length),
      'weekday controls have a group label without associating every hover with Sunday');
    check(document.activeElement === days[0] && days[0]?.closest('.schedule-days')?.getAttribute('aria-invalid') === 'true',
      'validation opens the first empty schedule and focuses its first weekday');
    days[2]!.click();
    check(changed.value[0]?.weekdays.join(',') === '2' &&
      !days[0]?.closest('.schedule-days')?.hasAttribute('aria-invalid'), 'choosing Tuesday clears the weekday error');
  } finally { queue.unmount(); mount.remove(); store.dispose(); }
}
