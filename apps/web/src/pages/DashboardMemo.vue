<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { t } from '../app/locale';
import { createIdentity } from '../control/identity';

const props = defineProps<{ instanceId: string }>();
const tones = ['accent', 'warn', 'bad', 'ok'] as const;
const colors = ['蓝色', '黄色', '红色', '绿色'];
type Memo = { id: string; text: string; color: number; done: boolean };
const memos = ref<Memo[]>([]);
const list = ref<HTMLUListElement>();
const failed = ref(false);
const key = computed(() => 'nexus.dashboard.memo.' + props.instanceId);
const read = () => {
  memos.value = [];
  failed.value = false;
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(key.value) ?? '[]');
    if (!Array.isArray(stored)) return;
    memos.value = stored.filter((memo): memo is Memo => memo && typeof memo.id === 'string' &&
      typeof memo.text === 'string' && Number.isInteger(memo.color) && memo.color >= 0 && memo.color < tones.length &&
      typeof memo.done === 'boolean');
  } catch { failed.value = true; }
};
const replace = (next: Memo[]) => {
  try {
    localStorage.setItem(key.value, JSON.stringify(next));
    memos.value = next;
    failed.value = false;
    return true;
  } catch { failed.value = true; return false; }
};
function add(): void {
  if (!replace([{ id: createIdentity(), text: '', color: 0, done: false }, ...memos.value])) return;
  void nextTick(() => {
    if (!list.value) return;
    list.value.scrollTop = 0;
    list.value.querySelector<HTMLInputElement>('.memo-text')?.focus({ preventScroll: true });
  });
}
function finish(event: KeyboardEvent) {
  if (!event.isComposing) (event.currentTarget as HTMLInputElement).blur();
}
function change(id: string, changes: Partial<Pick<Memo, 'color' | 'done' | 'text'>>) {
  return replace(memos.value.map(item => item.id === id ? { ...item, ...changes } : item));
}
function toggle(event: Event, memo: Memo): void {
  const checkbox = event.currentTarget as HTMLInputElement;
  if (!change(memo.id, { done: checkbox.checked })) checkbox.checked = memo.done;
}
const synchronize = (event: StorageEvent) => { if (event.key === key.value || event.key === null) read(); };
watch(key, read, { immediate: true });
onMounted(() => window.addEventListener('storage', synchronize));
onBeforeUnmount(() => window.removeEventListener('storage', synchronize));
</script>

<template>
  <header class="dashboard-card-head">
    <h2><span class="dashboard-card-icon"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="m9 11 3 3L22 4M21 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11" /></svg></span>{{ t('备忘录') }}</h2>
    <span class="dashboard-badge">{{ memos.filter(item => item.done).length }}/{{ memos.length }}</span>
    <button class="dashboard-add" type="button" :aria-label="t('新建备忘')" @click="add"><nexus-icon name="plus" /></button>
  </header>
  <div v-if="failed" class="dashboard-memo-error" role="alert">{{ t('备忘录存储不可用') }}</div>
  <ul v-if="memos.length" ref="list" class="dashboard-memos" :aria-label="t('备忘录')">
    <li v-for="memo in memos" :key="memo.id" :class="{ done: memo.done }" :data-tone="tones[memo.color]">
      <input type="checkbox" :aria-label="memo.text || t('新建备忘')" :checked="memo.done"
        @change="toggle($event, memo)">
      <button type="button" class="dashboard-memo-color" :title="t('切换色标') + ' · ' + t(colors[memo.color]!)"
        :aria-label="t('切换色标') + ' · ' + t(colors[memo.color]!)" @click="change(memo.id, { color: (memo.color + 1) % tones.length })"><i></i></button>
      <input class="memo-text" type="text" :aria-label="t('备忘录')" :value="memo.text" :title="memo.text"
        :placeholder="t('记录待调脚本或活动提醒…')" maxlength="60" autocomplete="off"
        @input="change(memo.id, { text: ($event.target as HTMLInputElement).value })" @keydown.enter="finish">
      <button type="button" class="dashboard-memo-delete" :aria-label="t('删除') + ' · ' + memo.text"
        @click="replace(memos.filter(item => item.id !== memo.id))">×</button>
    </li>
  </ul>
  <div v-else-if="!failed" class="dashboard-memo-empty">
    <span class="dashboard-card-icon"><svg viewBox="0 0 24 24" aria-hidden="true"><rect x="5" y="4" width="14" height="16" rx="2" /><path d="M9 9h6m-6 4h6" /></svg></span>
    <span>{{ t('暂无备忘') }}</span>
  </div>
</template>
