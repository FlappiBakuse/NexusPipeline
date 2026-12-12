<script setup lang="ts">
defineProps<{ visible: boolean; backLabel?: string }>();
defineEmits<{ back: [] }>();
</script>
<template>
  <Teleport defer to="#page-actions">
    <div v-if="visible" class="page-actions">
      <nexus-button v-if="backLabel" class="page-back" type="button" @click="$emit('back')">
        <nexus-icon slot="icon" name="chevronRight" aria-hidden="true" /><span>{{ backLabel }}</span>
      </nexus-button>
      <slot />
    </div>
  </Teleport>
</template>
<style scoped>
.page-back {
  --nx-action-height: 44px;
  --nx-button-fill: var(--accent-soft);
  --nx-button-padding: 0 13px 0 10px;
  --nx-button-radius: var(--nx-radius-md);
  --nx-color-border: transparent;
  --nx-surface-shadow: none;
  color: var(--accent);
  max-width: 100%;
}
.page-back span { font-size: 14px; line-height: 20px; font-weight: 600; vertical-align: middle; }
.page-back nexus-icon { width: 18px; height: 18px; transform: rotate(180deg); margin-inline-end: 6px; vertical-align: middle; }
@media (min-width: 768px) { .page-back { display: none; } }
</style>
