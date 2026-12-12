<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { SurfaceContribution } from '@nexuspipeline/extension-sdk';
import type { AppStore } from '../app/store';
import { t } from '../app/locale';
import type { DashboardCard } from '../control/interface';
import ModalTransition from '../components/ModalTransition.vue';
import ExtensionOutlet from '../extensions/ExtensionOutlet.vue';
import CompletionNotice from './CompletionNotice.vue';
import DashboardLayout from './DashboardLayout.vue';
import DashboardMemo from './DashboardMemo.vue';
import DashboardMetricCard from './DashboardMetricCard.vue';
import DashboardRhythm from './DashboardRhythm.vue';
import { dashboardColumns, dashboardGridFit, dashboardPlacements, useDashboardLayout } from './dashboard-layout';
import { dashboardBeats, useDashboardData } from './dashboard-data';
import './dashboard-messages';
import './dashboard-cards.css';

const props = defineProps<{ store: AppStore; visible: boolean; overviewCards?: readonly { extensionId: string; id: string; dashboard?: SurfaceContribution['dashboard'] }[] }>();
const extensions = computed(() => new Map((props.overviewCards ?? []).flatMap(item =>
  item.dashboard ? [[item.dashboard.key, item] as const] : [])));
const catalog = computed<{ id: DashboardCard; title: string; description?: string }[]>(() => [
  ...[...extensions.value].map(([id, item]) => ({ id, title: item.dashboard!.title, description: item.dashboard!.description })),
  { id: 'orbit-rings', title: '今日脉冲' },
  { id: 'rhythm-dial', title: '24h 节拍' },
  { id: 'heatmap-90d', title: '运行热力' },
  { id: 'quick-memo', title: '备忘录' },
  { id: 'time-saved', title: '累计自动化时长' },
  { id: 'weekly-wave', title: '执行波谱' }
]);
const {
  layout, layoutCards, layoutAvailableCards, layoutOpen, layoutBusy, layoutSaving, layoutError,
  cards, sizes, resize, readLayout, beginLayout, cancelLayout, saveLayout, changeLayout, changeAvailableLayout, resetLayout
} = useDashboardLayout(props.store, () => [...extensions.value.values()].map(item => item.dashboard!)
  .filter(item => item.defaultVisible).sort((a, b) => a.order - b.order).map(item => item.key),
  () => catalog.value.map(item => item.id));
const visibleCards = computed(() => cards.value.filter(id => catalog.value.some(card => card.id === id)));
const { now, range, summary, finished, error, timelineError } = useDashboardData(props.store, () => props.visible, visibleCards);
const beats = computed(() => visibleCards.value.includes('rhythm-dial')
  ? dashboardBeats(props.store.state.automation?.bundle, finished.value ?? [], now.value)
  : []);
const grid = ref<HTMLElement>();
const columns = ref(3);
const cells = computed(() => dashboardPlacements(visibleCards.value, columns.value, new Set(extensions.value.keys()), sizes.value));
watch(grid, (element, _, cleanup) => {
  if (!element) return;
  const observer = new ResizeObserver(([entry]) => {
    if (!entry?.contentRect.width) return;
    columns.value = dashboardGridFit(entry.contentRect.width, parseFloat(getComputedStyle(element).columnGap));
  });
  observer.observe(element);
  cleanup(() => observer.disconnect());
});

let layoutTimer: ReturnType<typeof setTimeout> | undefined;
const needsLayoutRetry = computed(() =>
  props.visible && !layoutCards.value && (!layout.value || props.store.state.feedError || !props.store.state.events)
);
function armLayoutRetry(): void {
  clearTimeout(layoutTimer);
  if (!needsLayoutRetry.value || document.hidden) return;
  layoutTimer = setTimeout(() => {
    if (!needsLayoutRetry.value || document.hidden) return;
    void readLayout();
    armLayoutRetry();
  }, 60000);
}
watch([() => props.visible, () => props.store.state.preparationRevision], ([visible]) => {
  if (visible && !layout.value) void readLayout();
}, { immediate: true });
watch(needsLayoutRetry, armLayoutRetry);
onMounted(() => { document.addEventListener('visibilitychange', armLayoutRetry); armLayoutRetry(); });
onBeforeUnmount(() => { document.removeEventListener('visibilitychange', armLayoutRetry); clearTimeout(layoutTimer); });
</script>

<template>
  <div class="dashboard">
    <PageActions :visible="visible">
      <button v-if="!layout || visibleCards.length" class="dashboard-edit" :aria-label="t('编辑页面布局')" type="button" :disabled="layoutBusy || !layout || !store.can('settings.write')" @click="beginLayout">
        <nexus-icon aria-hidden="true" name="settings" /> {{ t('编辑页面布局') }}
      </button>
      <button v-if="layoutError && !layoutCards" type="button" @click="readLayout">{{ t('重新读取') }}</button>
    </PageActions>
    <nexus-toast v-if="visible && layoutError" tone="danger" :message.prop="t(layoutError)" />
    <CompletionNotice :store="store" :visible="visible" />
    <nexus-spinner v-if="!layout && layoutBusy" :label="t('正在读取卡片布局…')" />
    <div v-if="layout" ref="grid" class="dashboard-grid" :data-columns="columns">
      <template v-for="card in visibleCards" :key="card">
        <ExtensionOutlet v-if="extensions.has(card)" class="dashboard-extension" :data-card="card"
          :data-size="cells.get(card)!.size" :style="{ gridColumn: 'span ' + cells.get(card)!.span }"
          target="overview.cards" :entry="extensions.get(card)!" :store="store" :visible="visible" />
        <article v-else class="dashboard-card" :data-card="card" :data-size="cells.get(card)!.size" :style="{ gridColumn: 'span ' + cells.get(card)!.span }">
          <DashboardMemo :size="cells.get(card)!.size" v-if="card === 'quick-memo'" :instance-id="store.state.capabilities!.instanceId" />
          <DashboardRhythm v-else-if="card === 'rhythm-dial'" :size="cells.get(card)!.size" :now="now" :beats="beats" :loading="finished === undefined" :unavailable="timelineError || !store.can('records.read')" />
          <DashboardMetricCard v-else-if="card === 'orbit-rings' || card === 'heatmap-90d' || card === 'time-saved' || card === 'weekly-wave'"
            :size="cells.get(card)!.size" :card="card" :summary="summary" :dates="range.dates" :unavailable="error || !store.can('records.read')" />
        </article>
      </template>
      <ExtensionOutlet class="dashboard-extension" target="overview.after-running" :store="store" :visible="visible" />
      <nexus-empty-state v-if="!visibleCards.length" class="dashboard-extension page-empty"
        :title="t('当前没有卡片')" :description="t('在卡片目录中添加所需内容。')">
        <nexus-icon slot="icon" name="dashboard" />
        <button slot="actions" type="button" class="primary" :disabled="layoutBusy || !store.can('settings.write')" @click="beginLayout">
          <nexus-icon name="plus" />{{ t('编辑页面布局') }}
        </button>
      </nexus-empty-state>
    </div>
    <ModalTransition>
      <nexus-modal v-if="layoutOpen" :open.prop="visible" :title="t('编辑页面布局')" size="wide" surface="secondary" @nexus-close="cancelLayout">
        <DashboardLayout v-if="layoutCards" :cards="layoutCards" :available="layoutAvailableCards" :catalog="catalog"
          :cells="cells" :columns="columns" @resize="resize" :locked="layoutBusy" @change="changeLayout" @reorder-available="changeAvailableLayout" />
        <div slot="footer" class="layout-footer">
          <button type="button" :disabled="layoutBusy" @click="resetLayout">{{ t('恢复默认') }}</button>
          <button type="button" :disabled="layoutBusy" @click="cancelLayout">{{ t('取消') }}</button>
          <button class="primary" type="button" :disabled="layoutBusy || !store.can('settings.write')"
            :aria-busy="layoutSaving" @click="saveLayout">
            {{ t(layoutSaving ? '保存中…' : layoutBusy ? '结果待确认' : '保存') }}
          </button>
        </div>
      </nexus-modal>
    </ModalTransition>
  </div>
</template>

<style scoped>
.dashboard-edit { display: inline-flex; align-items: center; gap: 7px; }
.dashboard, .dashboard-grid { display: grid; gap: var(--workspace-card-gap, 16px); }
.dashboard-grid { grid-template-columns: repeat(v-bind(dashboardColumns), minmax(0, 1fr)); }
.dashboard-extension { grid-column: 1 / -1; min-width: 0; }
.dashboard-extension[data-size="medium"] { --nx-dashboard-height: 256px; }
.dashboard-extension[data-size="large"] { --nx-dashboard-aspect: 2.7; }
.dashboard-extension[data-size="extra"] { --nx-dashboard-aspect: 16 / 9; }
.dashboard-extension:is([data-size="large"], [data-size="extra"]) { --nx-dashboard-min-height: 300px; }
.dashboard-grid[data-columns="1"] .dashboard-extension[data-size="large"] { --nx-dashboard-height: 204px; --nx-dashboard-min-height: 0px; }
.dashboard-grid[data-columns="1"] .dashboard-extension[data-size="extra"] { --nx-dashboard-height: 310px; --nx-dashboard-min-height: 0px; }
.layout-footer { display: flex; justify-content: end; gap: 12px; flex-wrap: wrap; }
.layout-footer > button { min-width: 80px; }
</style>
