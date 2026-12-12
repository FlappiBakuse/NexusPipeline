<script setup lang="ts">
import { computed } from 'vue';
import { extensionIcon as scriptIcon } from '../control/extension-icons';
import { t, registerMessages } from '../app/locale';
import type { ScriptChoice } from './script-types';

registerMessages({ '由驱动插件编译并执行项目': 'Compile and run the project with the driver plugin' });
const props = defineProps<{ choices: ScriptChoice[]; canDeclare: boolean; loading: boolean; error: string }>();
const emit = defineEmits<{ choose: [event: MouseEvent, choice?: ScriptChoice] }>();
const hasDriverChoice = computed(() => props.choices.some(choice => choice.driver));
</script>

<template>
  <div class="script-types choice-cards" :aria-busy="loading">
    <button type="button" class="type-choice" :class="{ 'type-choice-wide': !hasDriverChoice }" @click="emit('choose', $event)">
      <span class="type-icon"><img :src="scriptIcon()" alt="" /></span>
      <span class="choice-copy">
        <strong>{{ t('通用脚本') }}</strong>
        <small>{{ t('手动配置主程序、启动参数、配置与日志路径') }}</small>
      </span>
    </button>
    <template v-for="(choice, index) in choices" :key="choice.extensionId">
      <hr v-if="!choice.driver && (index === 0 || choices[index - 1]?.driver)" class="type-divider" />
      <button
        type="button"
        class="type-choice"
        :disabled="!canDeclare"
        @click="emit('choose', $event, choice)"
      >
        <span class="type-icon"><img :src="scriptIcon(choice.extensionId)" alt="" /></span>
        <span class="choice-copy">
          <strong>{{ choice.driver ? choice.label : choice.label + ' ' + t('专项') }}</strong>
          <small>{{ t(choice.driver ? '由驱动插件编译并执行项目' : '由专用插件自动适配配置') }}</small>
        </span>
      </button>
    </template>
    <nexus-toast v-if="error" tone="danger" :message.prop="t(error)" />
  </div>
</template>

<style scoped>
.type-choice-wide { grid-column: 1 / -1; }
.type-divider { grid-column: 1 / -1; width: 100%; margin: 0; border: 0; border-top: 1px solid var(--border); box-shadow: none; }
.script-types .type-choice { display: flex; align-items: center; gap: 14px; }
.choice-copy { display: grid; min-width: 0; }
.type-icon {
  display: grid;
  place-items: center;
  width: 36px;
  height: 36px;
  flex: none;
  border-radius: var(--nx-radius-sm);
  font-size: 20px;
  color: white;
}
.type-icon img { width: 36px; height: 36px; object-fit: contain; }
</style>
