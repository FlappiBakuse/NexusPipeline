<script setup lang="ts">
import { ref } from 'vue';
import { t, registerMessages } from '../app/locale';

registerMessages({ '返回': 'Back' });
defineProps<{ title: string; back?: boolean; locked?: boolean }>();
defineEmits<{ back: [] }>();
const heading = ref<HTMLElement>();
defineExpose({ focus: () => heading.value?.focus({ preventScroll: true }) });
</script>

<template>
  <div class="modal-step-heading">
    <button v-if="back" class="modal-step-back" type="button" :disabled="locked" @click="$emit('back')">
      <span aria-hidden="true">←</span> {{ t('返回') }}
    </button>
    <h2 ref="heading" tabindex="-1">{{ title }}</h2>
  </div>
</template>

<style scoped>
.modal-step-heading { display: flex; align-items: center; gap: 12px; }
.modal-step-back { display: inline-flex; align-items: center; gap: 12px; flex: none; }
h2 {
  min-width: 0;
  margin: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: var(--nx-modal-title-size, 19px);
  line-height: var(--nx-modal-title-line-height, 1.35);
  letter-spacing: -.025em;
}
</style>
