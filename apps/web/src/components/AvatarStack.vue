<script setup lang="ts">
import { computed } from 'vue';
import { registerMessages, t } from '../app/locale';

registerMessages({
  '第 {n} 顺位': 'Position {n}',
  '{n} 个有序脚本': '{n} ordered scripts',
  '{enabled} / {total} 已启用': '{enabled} / {total} enabled',
  按队列顺序执行: 'Runs in queue order',
  按绑定优先级执行: 'Runs in binding order',
  就绪: 'Ready'
});

const props = defineProps<{
  kind: 'users' | 'queues';
  items: readonly { id: string; name: string; image?: string; fallback: string; dimmed?: boolean }[];
}>();
const visible = computed(() => props.items.slice(0, 5));
const enabled = computed(() => props.items.filter(item => !item.dimmed).length);
const names = computed(() => props.items.map(item => item.dimmed ? `${item.name} (${t('停用')})` : item.name).join(' · '));
</script>

<template>
  <div v-if="items.length <= 2" class="sparse-pills" :class="{ single: items.length === 1 }">
    <div v-for="(item, index) in items" :key="item.id" class="named-pill" :class="{ dimmed: item.dimmed }" :title="item.name">
      <span class="pill-avatar script-stack-avatar" aria-hidden="true">
        <img v-if="item.image" :src="item.image" alt="" />
        <template v-else>{{ item.fallback }}</template>
      </span>
      <span class="pill-copy">
        <strong>{{ item.name }}</strong>
        <small>{{ kind === 'queues' ? t('第 {n} 顺位').replace('{n}', String(index + 1)) : `#${index + 1}` }}</small>
      </span>
      <span class="pill-tag" :class="{ ready: kind === 'users' && !item.dimmed }">
        {{ t(kind === 'queues' ? '就绪' : item.dimmed ? '停用' : '启用') }}
      </span>
    </div>
  </div>
  <div v-else class="stack-band">
    <div class="avatar-stack" role="img" :aria-label="names" :title="names">
      <span v-for="item in visible" :key="item.id" class="stack-avatar script-stack-avatar" :class="{ dimmed: item.dimmed }"
        :title="item.dimmed ? item.name + ' · ' + t('停用') : item.name" aria-hidden="true">
        <img v-if="item.image" :src="item.image" alt="" />
        <template v-else>{{ item.fallback }}</template>
      </span>
      <span v-if="items.length > visible.length" class="overflow-count" aria-hidden="true">+{{ items.length - visible.length }}</span>
    </div>
    <div class="stack-summary">
      <strong>{{ kind === 'queues' ? t('{n} 个有序脚本').replace('{n}', String(items.length)) :
        t('{enabled} / {total} 已启用').replace('{enabled}', String(enabled)).replace('{total}', String(items.length)) }}</strong>
      <span>{{ t(kind === 'queues' ? '按队列顺序执行' : '按绑定优先级执行') }}</span>
    </div>
  </div>
</template>

<style scoped>
.sparse-pills { display: grid; grid-template-rows: repeat(2, 34px); gap: 8px; }
.sparse-pills.single { grid-template-rows: 1fr; }
.named-pill {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  padding: 2px 10px;
  border-radius: var(--nx-radius-sm);
  background: var(--content-control);
  border: 1px solid var(--border);
}
.named-pill.dimmed { color: var(--muted); background: var(--hover-bg); border-style: dashed; }
.script-stack-avatar, .overflow-count { display: grid; place-items: center; flex: none; font-size: 10px; font-weight: 750; }
.script-stack-avatar { overflow: hidden; background: var(--accent-soft); color: var(--accent); }
.script-stack-avatar img { width: 100%; height: 100%; object-fit: contain; }
.pill-avatar { width: 26px; height: 26px; border-radius: 7px; }
.pill-copy { min-width: 0; flex: 1; }
.pill-copy strong { display: block; font-size: 13px; line-height: 17px; font-weight: 650; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.pill-copy small { display: block; font-size: 11px; line-height: 13px; color: var(--muted); white-space: nowrap; }
.pill-tag { flex: none; padding: 2px 6px; border-radius: 6px; background: var(--hover-bg); color: var(--muted); font-size: 12px; font-weight: 600; }
.pill-tag.ready { background: var(--ok-soft); color: var(--ok); }
.stack-band {
  display: flex;
  align-content: center;
  align-items: center;
  justify-content: space-between;
  gap: 2px 10px;
  flex-wrap: wrap;
  padding-inline: 10px;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  background: var(--content-control);
}
.avatar-stack { display: flex; align-items: center; }
.stack-avatar, .overflow-count { width: 32px; height: 32px; border-radius: 999px; }
.stack-avatar { border: 2px solid var(--content-control); }
.avatar-stack > span + span { margin-inline-start: -7px; }
.stack-avatar.dimmed { opacity: .4; filter: grayscale(.85); }
.overflow-count { border: 1px solid var(--border); background: var(--panel); color: var(--muted); }
.stack-summary { flex: none; margin-inline-start: auto; text-align: end; }
.stack-summary strong { display: block; font-size: 13px; font-weight: 700; }
.stack-summary span { display: block; font-size: 11px; color: var(--muted); }
</style>
