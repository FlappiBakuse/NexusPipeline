<script setup lang="ts">
import { onBeforeUnmount, ref } from 'vue';
import { t, registerMessages } from './locale';
import { desktop } from './desktop';
import icon from '../../../desktop/nexuspipeline.ico';
import '../../../desktop/startup-content.css';
registerMessages({ '准备界面': 'Preparing interface', '加载插件界面': 'Loading extension interfaces',
  '准备页面数据': 'Preparing page data', '准备首次显示': 'Preparing first display', '已用时 {seconds} 秒': 'Elapsed: {seconds}s',
  '正在重启宿主服务': 'Restarting Host service', '正在切换调试模式': 'Switching debug mode',
  '等待宿主服务就绪': 'Waiting for the Host service', '宿主服务已重启，界面已重新连接。': 'Host service restarted and the interface reconnected.' });
defineProps<{ stage: string; completed: number; total: number }>();
const started = performance.now();
const seconds = ref(0);
let timer: ReturnType<typeof setTimeout> | undefined;
function updateElapsed(): void {
  clearTimeout(timer);
  if (document.hidden) return;
  const elapsed = performance.now() - started;
  seconds.value = Math.floor(elapsed / 1000);
  timer = setTimeout(updateElapsed, Math.ceil(1000 - elapsed % 1000));
}
document.addEventListener('visibilitychange', updateElapsed);
updateElapsed();
onBeforeUnmount(() => {
  document.removeEventListener('visibilitychange', updateElapsed);
  clearTimeout(timer);
});
</script>
<template>
  <div class="startup-preparation startup-surface" :class="{ desktop: !!desktop }">
      <img class="startup-icon" :src="icon" width="64" height="64" alt="">
      <h1>NexusPipeline</h1>
      <p class="startup-stage" role="status" aria-live="polite">{{ t(stage) }}<template v-if="total"> · {{ completed }}/{{ total }}</template></p>
      <progress :max="total || 1" :value="total ? completed : undefined" :aria-label="t(stage)" />
      <p class="startup-elapsed">{{ t('已用时 {seconds} 秒').replace('{seconds}', String(seconds)) }}</p>
  </div>
</template>
<style scoped>
.startup-preparation { position: fixed; inset: 0; z-index: 900; }
.startup-preparation.desktop { top: 40px; }
@media (prefers-reduced-motion: no-preference) {
  .startup-leave-active { transition: opacity 150ms ease-out; pointer-events: none; }
  .startup-leave-to { opacity: 0; }
}
</style>
