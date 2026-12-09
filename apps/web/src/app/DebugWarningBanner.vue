<script setup lang="ts">
import { t } from './locale';
import SystemNoticeCard from './SystemNoticeCard.vue';
import { diagnosticWarningCopy, type DiagnosticWarning } from './debug-preview';

const { kind, preview } = defineProps<{ kind: DiagnosticWarning; preview: boolean }>();
const emit = defineEmits<{ collapse: []; diagnostics: [] }>();
const copy = diagnosticWarningCopy[kind];
</script>

<template>
  <SystemNoticeCard :data-warning="kind" :preview="preview" :danger="kind === 'configuration'"
    :title="t(copy.warning)" collapsible @collapse="emit('collapse')">
    {{ t(copy.message) }}
    <template #actions>
      <button v-if="preview && kind === 'configuration'" type="button" disabled>{{ t('打开配置目录') }}</button>
      <slot v-if="!preview" />
      <button type="button" :disabled="preview" @click="emit('diagnostics')">{{ t('查看系统诊断') }}</button>
    </template>
  </SystemNoticeCard>
</template>
