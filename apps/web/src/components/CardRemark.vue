<script setup lang="ts">
import { computed, ref, watch } from 'vue';

const props = defineProps<{ text?: string }>();
const remark = computed(() => props.text?.trim() ?? '');
const viewport = ref<HTMLElement>();
const track = ref<HTMLElement>();
const overflowing = ref(false);

watch([viewport, track], ([view, item], _, cleanup) => {
  if (!view || !item) {
    overflowing.value = false;
    return;
  }
  const measure = () => { overflowing.value = item.scrollWidth > view.clientWidth; };
  const observer = new ResizeObserver(measure);
  observer.observe(view);
  observer.observe(item);
  measure();
  cleanup(() => observer.disconnect());
}, { flush: 'post' });
</script>

<template>
  <div class="card-remark">
    <template v-if="remark">
      <svg aria-hidden="true" width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-linejoin="round">
        <path d="M3 1.5h6.5L13 5v9.5H3zM9.5 1.5V5H13M5 8h6M5 11h6" />
      </svg>
      <div ref="viewport" class="remark-viewport" :class="{ scrolling: overflowing }" :title="remark"
        :tabindex="overflowing ? 0 : undefined">
        <span class="remark-track"><span ref="track" class="remark-text">{{ remark }}</span><span v-if="overflowing"
          class="remark-duplicate" aria-hidden="true">{{ remark }}</span></span>
      </div>
    </template>
  </div>
</template>

<style scoped>
.card-remark { display: flex; align-items: center; gap: 6px; flex: 1; min-width: 0; color: var(--muted); font-size: 12px; }
.card-remark svg { flex: none; opacity: .7; }
.remark-viewport { flex: 1; min-width: 0; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.remark-text { display: inline-block; }
.remark-track { display: contents; }
.remark-duplicate { display: none; }
.remark-viewport:focus-visible { outline: 1px solid var(--accent); outline-offset: 2px; }
@media (prefers-reduced-motion: no-preference) {
  .remark-viewport.scrolling {
    mask-image: linear-gradient(90deg, transparent, #000 10px, #000 calc(100% - 14px), transparent);
  }
  .scrolling .remark-track { display: inline-flex; gap: 36px; animation: remark-marquee 14s linear infinite; }
  .scrolling .remark-duplicate { display: inline; }
  .scrolling:hover .remark-track, .scrolling:focus-within .remark-track { animation-play-state: paused; }
}
@media (prefers-reduced-motion: reduce) {
  .remark-text { max-width: 100%; overflow: hidden; text-overflow: ellipsis; vertical-align: bottom; }
}
@keyframes remark-marquee {
  0%, 15% { transform: translateX(0); }
  100% { transform: translateX(calc(-50% - 18px)); }
}
</style>
