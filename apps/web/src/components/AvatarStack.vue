<script setup lang="ts">
import { computed } from 'vue';

const props = defineProps<{
  items: readonly { id: string; name: string; image?: string; fallback: string; dimmed?: boolean;
    status?: { label: string; tone: 'success' | 'neutral' } }[];
}>();
const visible = computed(() => props.items.slice(0, 5));
const names = computed(() => props.items.map(item =>
  item.status ? item.name + ' (' + item.status.label + ')' : item.name).join(' · '));
</script>

<template>
  <div v-if="items.length" class="avatar-stack" :class="{ overlapping: items.length >= 4 }"
    role="img" :aria-label="names" :title="names">
    <span v-for="item in visible" :key="item.id" class="stack-avatar" :class="{ dimmed: item.dimmed }"
      :title="item.status ? item.name + ' · ' + item.status.label : item.name" aria-hidden="true">
      <img v-if="item.image" :src="item.image" alt="" />
      <template v-else>{{ item.fallback }}</template>
      <span v-if="item.status" class="status-dot" :class="item.status.tone" />
    </span>
    <span v-if="items.length > visible.length" class="overflow-count" aria-hidden="true">
      +{{ items.length - visible.length }}
    </span>
  </div>
</template>

<style scoped>
.avatar-stack { display: flex; align-items: center; min-width: 0; gap: 6px; }
.stack-avatar, .overflow-count {
  position: relative;
  flex: none;
  display: grid;
  place-items: center;
  height: 28px;
  min-width: 28px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: var(--content-control);
  color: var(--accent);
  font-size: 12px;
  font-weight: 650;
}
.stack-avatar { width: 28px; }
.stack-avatar img { width: 100%; height: 100%; object-fit: contain; border-radius: inherit; }
.stack-avatar.dimmed { color: var(--muted); opacity: .55; }
.overlapping { gap: 0; }
.overlapping > span + span { margin-inline-start: -6px; box-shadow: 0 0 0 2px var(--panel); }
.overflow-count { padding-inline: 6px; color: var(--muted); }
.status-dot {
  position: absolute;
  bottom: -1px;
  inset-inline-end: 0;
  width: 9px;
  height: 9px;
  border: 1px solid var(--panel);
  border-radius: 50%;
  background: var(--muted);
}
.status-dot.success { background: var(--ok); }
</style>
