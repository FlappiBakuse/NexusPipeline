<script setup lang="ts">
import { computed, nextTick, onMounted, onBeforeUnmount, ref, watch, markRaw, provide } from 'vue';
import { ControlClient } from '../control/client';
import { createStore, navigation, routePage, type PageId, type AppRoute } from './store';
import { desktop } from './desktop';
import AmbientLayer from './AmbientLayer.vue';
import AppNavigation from './AppNavigation.vue';
import RemoteAuthGate from './RemoteAuthGate.vue';
import { useAppAppearance } from './app-appearance';
import DesktopTitlebar from './DesktopTitlebar.vue';
import DashboardPage from '../pages/DashboardPage.vue';
import DispatchPage from '../pages/DispatchPage.vue';
import AutomationPage from '../pages/AutomationPage.vue';
import EmulatorsPage from '../pages/EmulatorsPage.vue';
import HistoryPage from '../pages/HistoryPage.vue';
import PluginsPage from '../pages/PluginsPage.vue';
import NotificationsPage from '../pages/NotificationsPage.vue';
import SettingsPage from '../pages/SettingsPage.vue';
import { FrontendRegistry, registryKey } from '../extensions/frontend-registry';
import SurfaceOutlet from '../extensions/SurfaceOutlet.vue';
import ExtensionOutlet from '../extensions/ExtensionOutlet.vue';
import { FrontendLoader } from '../extensions/frontend-loader';
import { locale, t, registerMessages } from './locale';
import { pageMeta } from './navigation';
import { prepareAppExit } from './desktop-exit-state';
import { hasCredentialDraft, restoreTrayDraft, saveTrayDraft } from './editor-drafts';
import StartupPreparation from './StartupPreparation.vue';
import { interfacePreparation } from './interface-preparation';
import { clearExtensionIcons } from '../control/extension-icons';
import { useDesktopExit } from './desktop-exit-state';
import { createLocalPlugins, localPluginsKey } from '../pages/local-plugins';
import { ModalSurface } from '../ui/modal-surface';
import AppDebugNotices from './AppDebugNotices.vue';
import DebugPerfHud from './DebugPerfHud.vue';
registerMessages({
  '部分界面准备失败，可重新准备。': 'Some interface preparation failed. Retry preparation.',
  '与宿主的连接已中断，请重新连接。': 'Connection to the Host was lost. Reconnect to continue.',
  查询界面设置原操作: 'Check original interface change',
  '写入结果待确认，返回原页面后将自动确认。': 'Return to the original page to resume automatic confirmation.',
  '界面设置结果待确认，页面将自动更新。': 'Waiting for confirmation. The interface will update automatically.'
});
const client = new ControlClient(location.origin, globalThis.fetch.bind(globalThis));
const { exitMessage, exitFailed } = useDesktopExit(client);
const store = createStore(client);
const debugState = store.debug.enabled;
const restartStage = computed(() => {
  if (store.restart.restarting.value) return store.restart.restartNotice.value || '正在重启宿主服务';
  if (store.debug.state.action === 'submitting') return '正在切换调试模式';
  if (store.debug.state.action === 'reconnecting') return '等待宿主服务就绪';
  return '';
});
const diagnosticsRequest = ref(0);
async function openDiagnostics(): Promise<void> {
  if (store.state.page !== 'settings') await store.navigate('settings', false);
  if (store.state.page === 'settings') diagnosticsRequest.value++;
}
const localPlugins = createLocalPlugins(store);
provide(localPluginsKey, localPlugins);
const modalOpen = ref(false);
const stopTrackingModal = ModalSurface.watchLayer(dialog => { modalOpen.value = !!dialog; });
const localNotice = computed(() => modalOpen.value ? undefined : localPlugins.toast.value);
const localNoticeMessage = computed(() => {
  const notice = localNotice.value;
  if (!notice) return '';
  if (notice.kind === 'discovered') return t('检测到非官方插件，请进入插件中心手动启用');
  const titles = { removed: '检测到部分插件已移除', waiting: '检测到部分插件等待移除', installed: '已安装本地官方插件' };
  return t(titles[notice.kind]) + '\n' + notice.names.join(' · ');
});
const { theme, themeBusy, themeNotice, themeIcon, toggleTheme, previewTheme } = useAppAppearance(store);
const registry = markRaw(
  new FrontendRegistry({
    get locale() {
      return locale.value;
    },
    get appearance() {
      return theme.value;
    },
    translate: (_id, key) => t(key)
  }, store.editors)
);
provide(registryKey, registry);
const frontend = markRaw(new FrontendLoader(client, store.media, registry, error => preparation.report(error)));
watch(() => [store.state.capabilities?.instanceId, store.state.capabilities?.capabilities.join(','),
  store.state.events?.extensionGeneration, !!store.state.feedError, store.state.eventStreamId], (next, previous) => {
  if (!previous || previous[0] === undefined || previous[2] === undefined) return;
  if (next.every((value, index) => value === previous[index])) return;
  if (!store.state.capabilities) return;
  if (next[3] || restartStage.value || next[4] !== previous[4]) return;
  if (next[0] !== previous[0] || next[1] !== previous[1]) {
    preparation.cancel(); client.clearPrepared(); frontend.disconnect(); clearExtensionIcons();
  }
  void prepareInterface().catch(store.report);
});
watch(() => store.state.events, () => { frontend.notify(); });
const routes = ref(registry.listRoutes());
watch(locale, () => {
  registry.refreshLocale();
  routes.value = registry.listRoutes();
});
const overviewCards = ref(registry.listSurfaces('overview.cards'));
const stopRoutes = registry.subscribe(() => {
  overviewCards.value = registry.listSurfaces('overview.cards');
  routes.value = registry.listRoutes();
});
const visited = ref(new Set<AppRoute>());
const preparation = interfacePreparation(store, frontend, registry, async () => {
  await localPlugins.refresh();
  await nextTick();
});
const { preparing, surfacesReady, failed: preparationFailed, coreFailed, stage: preparationStage, count: preparationCount } = preparation;
const installingExtensions = computed(() => !!store.state.capabilities && surfacesReady.value &&
  !coreFailed.value && store.state.events?.initialExtensions === 'installing');
const operationMessage = computed(() => store.state.uncertainOperation
  ? '写入结果待确认，返回原页面后将自动确认。'
  : store.state.error === 'initial_extensions_pending' && installingExtensions.value ? ''
    : store.state.error === 'connection_lost' ? '与宿主的连接已中断，请重新连接。' : store.state.error);
const prepareInterface = preparation.prepare;
let debugRestartRevision: number | undefined;
watch([() => store.debug.state.action, () => store.debug.state.pending], ([action, pending]) => {
  if (action === 'submitting') {
    debugRestartRevision = store.state.preparationRevision;
    preparation.cancel();
    frontend.disconnect();
  } else if (!action && !pending && debugRestartRevision !== undefined) {
    const previousRevision = debugRestartRevision;
    debugRestartRevision = undefined;
    if (previousRevision === store.state.preparationRevision) void prepareInterface().catch(store.report);
  }
}, { flush: 'sync' });
watch(() => store.state.preparationRevision, () => {
  preparation.cancel();
  frontend.disconnect();
  clearExtensionIcons();
  void prepareInterface(true).catch(store.report);
}, { flush: 'sync' });
const desktopReady = ref(false);
const authenticating = ref(false);
const submittedToken = ref(false);
const authGate = computed(() => authenticating.value ||
  store.state.credentialRejected ||
  (!preparing.value && (!store.state.capabilities || coreFailed.value || store.state.sessionDisconnected)));
const authError = computed(() => store.state.credentialRejected ? 'access_denied' :
  store.state.sessionDisconnected ? 'connection_lost' :
    store.state.error === 'access_denied' && !submittedToken.value ? '' : store.state.error);
watch(() => store.state.credentialRejected, rejected => {
  if (!rejected) return;
  submittedToken.value = false;
  preparation.cancel();
  frontend.disconnect();
  clearExtensionIcons();
  localPlugins.dispose();
  preparing.value = false;
});
watch(authGate, previewTheme.reset);
const title = computed(() => navigation.find((item) => item[0] === store.state.page));
const routeFor = (page: AppRoute) => routes.value.find((route) => route.path === '/' + page);
const isHost = (page: AppRoute): page is PageId => navigation.some((item) => item[0] === page);
const pages = markRaw({
  dashboard: DashboardPage,
  dispatch: DispatchPage,
  scripts: AutomationPage,
  users: AutomationPage,
  emulators: EmulatorsPage,
  queues: AutomationPage,
  history: HistoryPage,
  plugins: PluginsPage,
  notifications: NotificationsPage,
  settings: SettingsPage
});
const context = (target: 'overview.cards' | 'settings.panels' | 'settings.extra') => ({
  surfaceId: target,
  instanceId: store.state.capabilities?.instanceId || ''
});
watch(
  () => [store.state.page, surfacesReady.value, store.state.capabilities?.instanceId] as const,
  ([page, ready, instance], previous) => {
    const pages = instance === previous?.[2] ? visited.value : [];
    visited.value = new Set(ready && instance ? [...pages, page] : pages);
  },
  { immediate: true }
);
async function authenticate(credential = ''): Promise<void> {
  if (authenticating.value) return;
  authenticating.value = true;
  submittedToken.value = !!credential;
  try {
    preparation.cancel();
    frontend.disconnect();
    clearExtensionIcons();
    if (credential) {
      localPlugins.dispose();
      client.authenticate(credential);
      store.state.credentialRejected = false;
      store.state.sessionDisconnected = false;
    }
    await prepareInterface();
  } catch (error) {
    store.report(error);
  } finally {
    submittedToken.value = false;
    authenticating.value = false;
  }
}
function locationChanged(): void {
  void store.navigate(routePage(), true);
}
let stopReclaim: (() => void) | undefined;
function releaseReclaimWatch() {
  stopReclaim?.();
  stopReclaim = undefined;
  client.onWritesSettled = undefined;
}
function captureTray() {
  releaseReclaimWatch();
  const changed = () => {
    releaseReclaimWatch();
    void desktop?.reclaimChanged().catch(store.report);
  };
  if (client.pendingWrites) {
    client.onWritesSettled = changed;
    return;
  }
  // Track only the draft dependencies read by this attempt. On change, let the main process
  // recheck visibility and ownership before asking for another snapshot.
  let draft: string | undefined;
  let initial = true;
  stopReclaim = watch(() => {
    if (!initial) return true;
    draft = saveTrayDraft(store);
    return false;
  }, changed, { once: true });
  initial = false;
  if (draft !== undefined) releaseReclaimWatch();
  return draft;
}
function visibleAgain() {
  if (!document.hidden) releaseReclaimWatch();
}
function leaving(event: BeforeUnloadEvent): void {
  if (client.pendingWrites) {
    event.preventDefault();
    event.returnValue = '';
  }
}
onMounted(async () => {
  window.addEventListener('hashchange', locationChanged);
  window.addEventListener('beforeunload', leaving);
  desktop?.prepareExit(prepareAppExit(client));
  if (desktop) document.addEventListener('visibilitychange', visibleAgain);
  desktop?.prepareReclaim(captureTray, () => client.setExitBlocked(false), () => hasCredentialDraft(store));
  try {
    if (desktop) {
      const session = await desktop.connect();
      desktopReady.value = true;
      if (session.route !== '/' && !location.hash) history.replaceState(null, '', '#' + session.route);
      const draft = await desktop.takeTrayDraft();
      if (draft) restoreTrayDraft(store, session.instanceId, draft);
    }
    await prepareInterface();
  } catch (error) {
    store.report(error);
    preparing.value = false;
    await nextTick();
    await desktop?.presented?.();
  }
});
onBeforeUnmount(() => {
  preparation.cancel();
  document.removeEventListener('visibilitychange', visibleAgain);
  releaseReclaimWatch();
  stopTrackingModal();
  localPlugins.dispose();
  clearExtensionIcons();
  client.clearPrepared();
  void frontend.dispose().catch(store.report);
  stopRoutes();
  store.dispose();
  window.removeEventListener('hashchange', locationChanged);
  window.removeEventListener('beforeunload', leaving);
});
</script>
<template>
  <DesktopTitlebar
    v-if="desktop"
    :ready="desktopReady"
    :disconnected="!!store.state.feedError"
    @error="store.report"
  />
  <Transition name="startup">
    <StartupPreparation v-if="(preparing && !authenticating) || restartStage" :stage="preparing ? preparationStage : restartStage"
      :completed="preparing ? preparationCount.done : 0" :total="preparing ? preparationCount.total : 0" />
  </Transition>
  <AmbientLayer :visible="store.state.visible" />
  <ExtensionOutlet
    v-if="!authGate && store.state.capabilities && surfacesReady"
    class="appearance-layer"
    :store="store"
    target="application.appearance"
    :visible="store.state.visible"
  />
  <RemoteAuthGate v-if="authGate" :busy="authenticating" :error="authError"
    :theme-icon="theme === 'light' ? 'sun' : 'moon'" @theme="previewTheme.toggle" @authenticate="authenticate" />
  <AppNavigation v-else
    :store="store"
    :routes="routes"
    :desktop-mode="!!desktop"
    :theme-busy="themeBusy"
    :theme-icon="themeIcon"
    @theme="toggleTheme"
  >
    <div v-if="store.state.busy" class="navigation-progress" role="progressbar" :aria-label="t('准备页面')">
      <span />
    </div>
    <nexus-scroll-area class="workspace-scroll" :data-page="store.state.page"
      :data-card-scroll="['history', 'plugins', 'dispatch'].includes(store.state.page)" :label="t('主内容')">
      <main class="workspace">
        <header v-show="!!title" class="workspace-header">
          <div class="page-heading">
            <h1>{{ title ? t(title[1]) : routeFor(store.state.page)?.label }}</h1>
            <p class="page-description">
              <span class="default-description">{{ t(pageMeta[store.state.page]?.description || '') }}</span>
              <span id="page-description-override"></span>
            </p>
          </div>
          <div class="header-actions"><div id="page-actions"></div>
            <nexus-button v-if="preparationFailed && !coreFailed" :disabled.prop="preparing" @click="prepareInterface().catch(store.report)">{{ t('重试') }}</nexus-button>
          </div>
        </header>
        <nexus-toast v-if="installingExtensions" :key="store.state.capabilities?.instanceId" class="startup-installation-toast" :persistent.prop="true"
          :message.prop="t('initial_extensions_pending')" />
        <nexus-toast v-if="localNotice" :key="localNotice.key" :tone="localNotice.kind === 'installed' ? 'success' : 'warning'"
          :message.prop="localNoticeMessage" @nexus-close="localPlugins.closeToast" />
        <nexus-toast v-if="operationMessage" class="operation-toast" tone="danger" :message.prop="t(operationMessage)">
        </nexus-toast>
        <nexus-toast v-if="store.state.feedError && store.state.error !== 'connection_lost' && !store.debug.state.pending" class="connection-toast" tone="warning" :message.prop="t('事件连接中断，正在重连')" />
        <nexus-toast v-if="exitMessage" :tone="exitFailed ? 'warning' : 'info'" :message.prop="t(exitMessage)" />
        <nexus-toast v-if="store.state.notice" :message.prop="t(store.state.notice)" @nexus-close="store.state.notice = ''" />
        <template v-if="store.state.capabilities && surfacesReady">
          <section
            v-for="page in visited"
            :key="(store.state.capabilities?.instanceId || '') + '/' + page"
            v-show="store.state.page === page"
            class="app-page"
            :aria-label="
              t(navigation.find((item) => item[0] === page)?.[1] || routeFor(page)?.label || '扩展页面不可用')
            "
          >
            <component
              v-if="isHost(page)"
              :is="pages[page]"
              :store="store"
              :kind="page"
              v-bind="page === 'settings' ? { diagnosticsRequest } : page === 'dashboard' ? { overviewCards } : {}"
              :visible="store.state.visible && store.state.page === page"
            >
              <template #settings-panels>
                <SurfaceOutlet
                  :registry="registry"
                  target="settings.panels"
                  :context="context('settings.panels')"
                  :visible="store.state.visible && page === store.state.page"
                />
              </template>
              <template #settings-extra>
                <SurfaceOutlet
                  :registry="registry"
                  target="settings.extra"
                  :context="context('settings.extra')"
                  :visible="store.state.visible && page === store.state.page"
                />
              </template>
            </component>
            <ExtensionOutlet
              v-else-if="routeFor(page)"
              :store="store"
              target="application.navigation"
              :entry="routeFor(page)!"
              :entity-id="routeFor(page)!.id"
              :visible="store.state.visible && store.state.page === page"
            />
            <nexus-empty-state v-else :title="t('扩展页面不可用')" />
          </section>
        </template>
      </main>
    </nexus-scroll-area>
    <AppDebugNotices :store="store" @diagnostics="openDiagnostics" />
  </AppNavigation>
  <DebugPerfHud v-if="!authGate && debugState && store.debug.performance.state.enabled" :metrics="store.debug.performance.state" :profile="debugState.activeProfile" />
  <nexus-toast
    v-if="themeNotice"
    class="theme-notice"
    :persistent.prop="true"
    :message.prop="themeNotice"
    tone="neutral"
  />
</template>
