<script setup lang="ts">
import { ref, watch } from 'vue';
import { t } from './locale';
import { debugText } from './debug-messages';
import type { ServiceRestart } from '../pages/service-restart';
import SystemNoticeCard from './SystemNoticeCard.vue';
import '../pages/settings-messages';

const props = defineProps<{ restart: ServiceRestart; changes: string[][]; collapsible?: boolean; danger?: boolean }>();
defineEmits<{ collapse: [] }>();
const { warning, enabled, restarting, restartNotice, checking } = props.restart;
const confirming = ref(false);
watch([enabled, () => props.changes.flat().join(' ')], () => { confirming.value = false; });
function confirm(): void {
  confirming.value = false;
  void props.restart.restart();
}
</script>

<template>
  <SystemNoticeCard class="restart-notice" restart :danger="danger" data-warning="restart"
    :title="checking ? t('重启结果待确认') : changes.length ? debugText('{count} 项更改待重启', { count: changes.length }) : t('需要重启')"
    :preview="warning === 'preview'" :collapsible="collapsible" @collapse="$emit('collapse')">
    <slot />
    <div v-if="changes.length && !checking" class="changes">
      <div v-for="[name, detail] in changes" :key="name"><span>{{ name }}</span><b>{{ detail }}</b></div>
    </div>
    <span v-if="restartNotice">{{ t(restartNotice) }}</span>
    <span v-else-if="warning === 'preview'">{{ t('仅用于预览，无法执行重启。') }}</span>
    <span v-else-if="!enabled">{{ t('当前会话无法重启，请在宿主本机核对。') }}</span>
    <span v-else-if="checking">{{ t('请先检查上次重启的结果。') }}</span>
    <template #actions>
      <button v-if="warning === 'preview'" type="button" disabled>{{ t('重启服务') }}</button>
      <template v-else-if="enabled">
        <button v-if="checking && !restarting" type="button" @click="restart.recheck">{{ t('重新检查连接') }}</button>
        <template v-else>
          <small>{{ t('重启会短暂断开连接') }}</small>
          <button type="button" class="primary" :disabled="restarting"
            :aria-busy="restarting || undefined" @click="confirming = true">
            {{ t(restarting ? '正在重启…' : '立即重启') }}
          </button>
        </template>
      </template>
    </template>
  </SystemNoticeCard>
  <nexus-confirm-dialog v-if="confirming" :open.prop="true" :title="t('确认重启服务？')"
    :message="t('重启将应用所有待生效的设置，现有连接会短暂中断。')" :confirm-label="t('确认')"
    @nexus-confirm="confirm" @nexus-cancel="confirming = false" @nexus-close="confirming = false" />
</template>

<style scoped>
.restart-notice { border-inline-start-width: 1px; border-color: color-mix(in srgb, var(--warning-color) 35%, var(--border)); }
.changes { display: grid; gap: 6px; max-height: 130px; overflow: auto; overscroll-behavior: contain; padding-block: 9px 0; border-top: 1px solid var(--border); }
.changes > div { display: flex; justify-content: space-between; flex-wrap: wrap; gap: 6px; }
.changes:has(+ span) { margin-bottom: 8px; }
.changes b { text-align: end; overflow-wrap: anywhere; color: var(--text); font-weight: 600; }
small { font-size: 12px; color: var(--muted); align-self: center; margin-inline-end: auto; }
@media (max-width: 820px) { button { min-height: 44px; } }
</style>
