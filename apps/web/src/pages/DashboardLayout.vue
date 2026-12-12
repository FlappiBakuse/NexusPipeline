<script setup lang="ts">
import { fieldHelp as vHelp } from '../components/form-validation';
import type { DashboardCard } from '../control/interface';
import { t } from '../app/locale';
const props = defineProps<{
  cards: DashboardCard[];
  available: DashboardCard[];
  catalog: { id: DashboardCard; title: string; description?: string }[];
  locked: boolean;
}>();
const emit = defineEmits<{ change: [cards: DashboardCard[]]; reorderAvailable: [cards: DashboardCard[]] }>();
</script>

<template>
  <div class="layout-fields">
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
          <small v-if="catalog.find(item => item.id === id)?.description">{{ t(catalog.find(item => item.id === id)?.description || '') }}</small>
        </span>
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
.layout-fields > p {
  color: var(--muted);
  font-size: 12px;
  line-height: 1.6;
  margin: 12px 0 28px;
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
  padding: 12px 8px;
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
