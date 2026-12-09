<script setup lang="ts">
defineProps<{ forward: boolean; appear?: boolean }>();
const enable = (element: Element) => element.removeAttribute('inert');
const disable = (element: Element) => element.setAttribute('inert', '');
const clearOffset = (element: Element) => (element as HTMLElement).style.removeProperty('top');
</script>

<template>
  <Transition :name="forward ? 'step-forward' : 'step-back'" :appear="appear" @before-enter="enable" @before-leave="disable"
    @after-leave="clearOffset" @leave-cancelled="clearOffset">
    <slot />
  </Transition>
</template>

<style>
.modal-steps { position: relative; min-width: 0; }
.step-forward-enter-active, .step-forward-leave-active,
.step-back-enter-active, .step-back-leave-active {
  transition: opacity var(--nx-motion-duration-normal, 200ms) cubic-bezier(0.22, 0.68, 0, 1),
    transform var(--nx-motion-duration-normal, 200ms) cubic-bezier(0.22, 0.68, 0, 1);
}
.step-forward-leave-active, .step-back-leave-active {
  position: absolute;
  inset: 0 0 auto;
  pointer-events: none;
}
.step-forward-enter-from, .step-forward-leave-to,
.step-back-enter-from, .step-back-leave-to { opacity: 0; }
@media (prefers-reduced-motion: no-preference) {
  .step-forward-enter-from, .step-back-leave-to { transform: translateX(12px); }
  .step-back-enter-from, .step-forward-leave-to { transform: translateX(-12px); }
}
</style>
