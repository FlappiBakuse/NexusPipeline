<script setup lang="ts">
import { fieldHelp as vHelp } from '../components/form-validation';
import type { DashboardCells } from './dashboard-layout';
import type { DashboardCard, DashboardSize } from '../control/interface';
import { t } from '../app/locale';
const props = defineProps<{
  cards: DashboardCard[];
  available: DashboardCard[];
  catalog: { id: DashboardCard; title: string; description?: string }[];
  locked: boolean;
  cells: DashboardCells;
  columns: number;
}>();
const emit = defineEmits<{ resize: [id: string, size: DashboardSize]; change: [cards: DashboardCard[]]; reorderAvailable: [cards: DashboardCard[]] }>();
</script>

<template>
  <div class="layout-fields">
    <div class="grid-info">
      <div><strong>{{ t('当前内容区可排') }} {{ columns }} {{ t('列') }}</strong>
        <small>{{ t('每张卡的可选尺寸见下方。空间不足时会临时缩小，窗口变宽后恢复。') }}</small>
      </div>
      <div class="mini" aria-hidden="true">
        <span v-for="([id, cell], index) in [...cells]" :key="id" :style="{ gridColumn: 'span ' + cell.span }">{{ index + 1 }}</span>
      </div>
    </div>
    <h3 tabindex="0" v-help="t('拖动把手或使用把手上的键盘方向键排序。修改立即生效，取消可恢复本次打开前的布局。')">{{ t('当前显示') }}</h3>
    <nexus-sortable-list
      class="layout-list"
      data-surface="raised"
      :ids.prop="cards"
      :disabled.prop="locked"
      @nexus-reorder="emit('change', $event.detail.ids)"
    >
      <article v-for="id in cards" :key="id" :data-item-id="id">
        <nexus-drag-handle :item-id="id" :label="t('调整卡片顺序')" :disabled.prop="locked" />
        <span>
          <strong>{{ t(catalog.find((item) => item.id === id)?.title || id) }}</strong>
          <small v-if="cells.has(id) && cells.get(id)!.preferred !== 'auto' && cells.get(id)!.preferred !== cells.get(id)!.size">
            {{ t('暂显') }} {{ t(cells.get(id)!.options.find(option => option.id === cells.get(id)!.size)!.label) }}
          </small>
        </span>
        <nexus-tabs v-if="cells.has(id)" class="segmented" :aria-label="t(catalog.find(item => item.id === id)!.title)"
          :items.prop="cells.get(id)!.options.map(option => ({ ...option, label: t(option.label), disabled: locked || option.disabled }))"
          :selectedId.prop="cells.get(id)!.preferred" @nexus-change="emit('resize', id, $event.detail.value)" />
        <button
          :disabled="locked"
          @click="
            emit(
              'change',
              cards.filter((item) => item !== id)
            )
          "
        >
          {{ t('移除') }}
        </button>
      </article>
    </nexus-sortable-list>
    <h3>{{ t('可添加') }}</h3>
    <nexus-sortable-list class="layout-list" data-surface="raised" :ids.prop="available" :disabled.prop="locked"
      @nexus-reorder="emit('reorderAvailable', $event.detail.ids)">
      <nexus-empty-state v-if="!available.some(id => catalog.some(item => item.id === id))" :title="t('所有可用卡片均已加入')" />
      <article v-for="id in available.filter(id => catalog.some(item => item.id === id))" :key="id" :data-item-id="id">
        <nexus-drag-handle :item-id="id" :label="t('调整卡片顺序')" :disabled.prop="locked" />
        <span>
          <strong>{{ t(catalog.find(item => item.id === id)!.title) }}</strong>
          <small v-if="catalog.find(item => item.id === id)?.description">{{ t(catalog.find(item => item.id === id)?.description || '') }}</small>
        </span>
        <button :disabled="locked" @click="emit('change', [...cards, id])">{{ t('添加') }}</button>
      </article>
    </nexus-sortable-list>
  </div>
</template>

<style scoped>
.layout-fields {
  display: grid;
}
.grid-info { display: flex; align-items: center; gap: 16px; padding: 12px 14px; background: var(--hover-bg); border-radius: var(--nx-radius-md); margin-bottom: 16px; }
.grid-info strong { color: var(--accent); display: block; margin-bottom: 4px; }
.mini { display: grid; grid-template-columns: repeat(12,minmax(0,1fr)); gap: 4px; flex: 0 0 30%; margin-inline-start: auto; }
.mini span { background: var(--accent-soft); color: var(--accent); text-align: center; font-size: 11px; border-radius: 3px; }
.layout-fields { container-type: inline-size; }
@container (max-width: 530px) {
  .mini { display: none; }
  article:has(nexus-tabs) { display: grid; grid-template-columns: auto minmax(0,1fr) auto; padding-inline: 10px; }
  article:has(nexus-tabs) > span { min-width: 0; overflow-wrap: anywhere; }
  nexus-tabs { grid-column: 1 / -1; grid-row: 2; justify-self: end; max-width: 100%; }
  article:has(nexus-tabs) > button { grid-row: 1; grid-column: 3; }
}
h3 {
  font-size: 15px;
  line-height: 1.35;
  margin: 0 0 12px;
}
.layout-list + h3 {
  margin-top: 16px;
}
.layout-list {
  display: block;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  overflow: hidden;
  box-shadow: var(--nx-surface-shadow);
}
article {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 10px 14px;
}
article + article {
  border-top: 1px solid var(--border);
}
article > span {
  display: grid;
  gap: 4px;
  flex: 1;
}
small {
  color: var(--muted);
  font-size: 12px;
  line-height: 1.6;
}
.layout-list > nexus-empty-state {
  border: 0;
  background: transparent;
  box-shadow: none;
}
</style>
