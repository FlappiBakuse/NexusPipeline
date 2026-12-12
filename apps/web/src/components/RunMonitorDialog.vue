<script setup lang="ts">
import { t } from '../app/locale';

defineProps<{ open: boolean; title: string; wide?: boolean }>();
const emit = defineEmits<{ close: [] }>();
</script>

<template>
  <nexus-modal class="monitor-dialog" :open.prop="open" :title="title" :size="wide ? 'wide' : 'normal'"
    @nexus-close.stop="emit('close')">
    <div class="monitor-body"><slot /></div>
    <div slot="footer" class="monitor-footer">
      <slot name="footer" />
      <button v-if="!$slots.footer" type="button" class="monitor-close" @click="emit('close')">{{ t('关闭') }}</button>
    </div>
  </nexus-modal>
</template>

<style scoped>
.monitor-dialog { --nx-modal-fixed-height: 452px; --nx-modal-content-height: 100%; }
.monitor-body { display: grid; height: 100%; min-width: 0; min-height: 0; }
.monitor-footer { display: flex; align-items: center; justify-content: space-between; gap: 8px; width: 100%; min-height: 40px; }
.monitor-close { margin-inline-start: auto; min-width: 80px; }
</style>
