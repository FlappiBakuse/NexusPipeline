<script setup lang="ts">
defineProps<{ title: string; tone?: 'ok' | 'quiet' | 'warn' | 'danger' }>();
</script>

<template>
  <div class="settings-message" :class="tone" role="status">
    <div><b>{{ title }}</b><small><slot /></small></div>
    <slot name="actions" />
  </div>
</template>

<style scoped>
.settings-message {
  display: flex;
  align-items: center;
  gap: var(--nx-action-gap);
  flex-wrap: wrap;
  font-size: 13px;
  line-height: 1.55;
  padding: 14px 16px;
  color: var(--muted);
  border: 1px solid color-mix(in srgb, currentColor 24%, transparent);
  background: color-mix(in srgb, currentColor 7%, transparent);
  border-radius: 9px;
  overflow-wrap: anywhere;
}
.settings-message > div { flex: 1 1 208px; }
small { display: block; margin-top: 4px; font-size: 12px; line-height: 1.65; color: var(--text); }
.ok { color: var(--ok); }
.warn { color: var(--warning); }
.danger { color: var(--nx-color-danger); }
@media (max-width: 600px) {
  .settings-message { padding: 12px 14px; }
  .settings-message :slotted(button) { width: 100%; min-height: 44px; justify-content: center; }
}
</style>
