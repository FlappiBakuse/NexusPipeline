<script setup lang="ts">
import { t } from './locale';
import type { ServiceRestart } from '../pages/service-restart';
import SystemNoticeCard from './SystemNoticeCard.vue';
import '../pages/settings-messages';

const { restart } = defineProps<{ restart: ServiceRestart; collapsible?: boolean }>();
defineEmits<{ collapse: [] }>();
const { warning, enabled, restarting, restartNotice } = restart;
</script>

<template>
  <SystemNoticeCard class="restart-notice" data-warning="restart" :title="t('服务配置已变更')"
    :badge="t('需要重启')" :preview="warning === 'preview'" :collapsible="collapsible" @collapse="$emit('collapse')">
    {{ t(restartNotice || '有改动需要重启服务后生效。') }}
    <template #actions>
      <button type="button" class="primary" :disabled="!enabled || restarting"
        :aria-busy="restarting || undefined" @click="restart.restart">
        {{ t(restarting ? '正在重启…' : '立即重启服务') }}
      </button>
    </template>
  </SystemNoticeCard>
</template>
