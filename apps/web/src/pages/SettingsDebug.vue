<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import FormSelect from '../components/FormSelect';
import ModalTransition from '../components/ModalTransition.vue';
import type { AppStore } from '../app/store';
import { debugBackupDetails, debugBackupTime, debugCoverage, debugOutcomeLabels, debugProfileNames, debugSpeedLabels,
  debugText } from '../app/debug-messages';
import { debugPreviewOptions, debugToastOptions } from '../app/debug-preview';
import { debugExecutionOutcomes, debugExecutionSpeeds, debugProfiles, debugScenes, profileChanged,
  type DebugExecutionOutcome, type DebugExecutionSpeed, type DebugProfile, type DebugProfileSelection,
  type DebugScene, type EnabledDebugState } from '../control/debug';
import { t } from '../app/locale';

const props = defineProps<{ debug: AppStore['debug']; current: EnabledDebugState }>();
const tabs = [
  { id: 'data', label: '数据档位', mark: '▤' },
  { id: 'engine', label: '执行模拟', mark: '▷' },
  { id: 'preview', label: '提示预览', mark: '◇' },
  { id: 'coverage', label: '覆盖检查', mark: '✓' },
  { id: 'performance', label: '性能调试', mark: '⌁' }
] as const;
const activeTab = ref<(typeof tabs)[number]['id']>('data');
const confirmingRestore = ref(false);
const selection = reactive<DebugProfileSelection>({ profile: 'off', historyScale: 600, seedMode: 'fixed' });
watch([() => props.current.activeProfile, () => props.current.historyScale, () => props.current.seedMode],
  ([profile, historyScale, seedMode]) => Object.assign(selection, { profile, historyScale, seedMode }), { immediate: true });
const simulated = computed(() => props.current.activeProfile !== 'off');
const changed = computed(() => profileChanged(props.current, selection));
const locked = computed(() => !props.debug.canWrite.value || !!props.debug.state.action);
const blocked = computed(() => locked.value || !!props.debug.state.pending);
const engineDisabled = computed(() => blocked.value || !simulated.value);
const restarting = computed(() => props.debug.state.action === 'submitting' || props.debug.state.action === 'reconnecting');
const coverageStatus = computed(() => {
  if (props.current.activeProfile === 'off') return { tone: 'neutral', label: '切换模拟档位后生效' };
  if (props.current.activeProfile === 'empty') return { tone: 'info', label: '空数据档位' };
  return { tone: 'success', label: null };
});
const running = computed(() => props.current.runningSimulation);
const sceneInput = ref(0);
const outcomeInput = ref(0);
const selectedSpeed = ref(props.current.executionSpeed);
watch(() => props.current.executionSpeed, speed => { selectedSpeed.value = speed; });
const stageLabels = { mid: '执行中第 2/4 步', retry: '重试等待中', finish: '收尾阶段' };
const steps = { mid: 2, retry: 2, finish: 4 };
const scales = {
  off: '当前实例数据', empty: '0 账号 · 0 脚本 · 0 历史', light: '5 账号 · 7 脚本 · 35 历史',
  heavy: '36 账号 · 30 脚本 · {history} 历史'
};
const optionName = (profile: DebugProfile) => t(profile === 'off' ? '关闭（真实数据）' : debugProfileNames[profile]);
const summary = computed(() => {
  const action = props.debug.state.action;
  if (action === 'submitting') return t('正在提交模拟档位…');
  if (action === 'reconnecting') return t('宿主正在安全重启，正在重新连接…');
  if (props.debug.state.pending) return t('先重新检查上一次重启的结果。');
  if (!changed.value) return t('所选设置已生效。');
  if (selection.profile === 'off') return t('将安全重启并复原真实数据。');
  return debugText('将安全重启并应用「{profile}」。', { profile: optionName(selection.profile) });
});

function apply(): void {
  if (selection.profile === 'off') {
    confirmingRestore.value = true;
    return;
  }
  const scale = selection.profile === 'heavy' ? selection.historyScale : props.current.historyScale;
  void props.debug.changeProfile({ ...selection, historyScale: scale }, false);
}

function restore(): void {
  confirmingRestore.value = false;
  void props.debug.restore();
}

function navigateTab(event: KeyboardEvent, index: number): void {
  const last = tabs.length - 1;
  const destinations: Partial<Record<string, number>> = {
    ArrowLeft: index === 0 ? last : index - 1,
    ArrowRight: index === last ? 0 : index + 1,
    Home: 0,
    End: last
  };
  const destination = destinations[event.key];
  const next = destination === undefined ? undefined : tabs[destination];
  if (!next) return;
  event.preventDefault();
  const tab = event.currentTarget as HTMLButtonElement;
  activeTab.value = next.id;
  tab.parentElement?.querySelector<HTMLButtonElement>('#debug-tab-' + next.id)?.focus();
}

function toggleRunning(event: CustomEvent<{ value: boolean }>): void {
  const target = event.currentTarget as HTMLElement & { value: boolean };
  target.value = running.value.enabled;
  void props.debug.setRunning(event.detail.value, running.value.scene ?? 'mid');
}

async function setScene(scene: DebugScene): Promise<void> {
  if (scene === running.value.scene) return;
  await props.debug.setRunning(true, scene);
  if (running.value.scene !== scene) sceneInput.value++;
}

async function setSpeed(speed: DebugExecutionSpeed): Promise<void> {
  await props.debug.setExecutionSpeed(speed);
  selectedSpeed.value = props.current.executionSpeed;
}

async function setOutcome(outcome: DebugExecutionOutcome): Promise<void> {
  if (outcome === props.current.executionOutcome) return;
  await props.debug.setExecutionOutcome(outcome);
  if (outcome !== props.current.executionOutcome) outcomeInput.value++;
}
</script>

<template>
  <div class="debug-settings">
    <section class="debug-source" :class="{ simulated }" aria-labelledby="debug-source-heading">
      <div class="debug-source-details">
        <div class="debug-source-title">
          <h3 id="debug-source-heading">{{ t('当前数据源') }}</h3>
          <strong>{{ t(debugProfileNames[current.activeProfile]) }}</strong>
          <nexus-badge v-if="current.hasRealBackup" tone="warning" :label="t('真实数据已备份')" />
        </div>
        <p v-if="current.backupSummary">
          {{ debugText('备份于 {time}', { time: debugBackupTime(current.backupSummary) }) }}
          <span class="backup-counts">{{ debugBackupDetails(current.backupSummary) }}</span>
        </p>
        <p v-else>{{ t(simulated ? '等待宿主提供备份摘要。' : '当前使用真实数据。切换模拟档位时，宿主会保存可复原的真实数据备份。') }}</p>
      </div>
      <div v-if="simulated" class="debug-actions">
        <button type="button" :disabled="blocked" @click="debug.regenerate">{{ t('重新生成模拟数据') }}</button>
        <button type="button" class="debug-restore" :disabled="blocked" @click="confirmingRestore = true">{{ t('复原真实数据') }}</button>
      </div>
    </section>

    <div v-if="debug.state.pending && !restarting" class="debug-restart-status">
      <p role="status">{{ t('先重新检查上一次重启的结果。') }}</p>
      <button type="button" @click="debug.retryRestart">{{ t('重新检查连接') }}</button>
    </div>

    <div class="debug-tabs" role="tablist" :aria-label="t('调试工具')">
      <button v-for="(tab, index) in tabs" :id="'debug-tab-' + tab.id" :key="tab.id" type="button" role="tab"
        :aria-selected="activeTab === tab.id" :aria-controls="'debug-panel-' + tab.id" :tabindex="activeTab === tab.id ? 0 : -1"
        @click="activeTab = tab.id" @keydown="navigateTab($event, index)">
        <span aria-hidden="true">{{ tab.mark }}</span>{{ t(tab.label) }}
      </button>
    </div>

    <form v-show="activeTab === 'data'" id="debug-panel-data" class="debug-section" role="tabpanel"
      aria-labelledby="debug-tab-data" tabindex="0" method="post" @submit.prevent="apply">
      <fieldset class="debug-profile-fieldset" aria-describedby="debug-profile-description">
        <legend class="debug-heading">{{ t('模拟数据档位') }}</legend>
        <p id="debug-profile-description" class="debug-description">{{ t('选择预设和生成参数。应用后，服务将安全重启。') }}</p>
        <div class="debug-columns debug-profiles">
          <div v-for="profile in debugProfiles" :key="profile" class="debug-profile" :data-selected="selection.profile === profile">
            <input :id="'debug-profile-' + profile" v-model="selection.profile" type="radio" name="profile"
              :value="profile" :disabled="locked" :aria-describedby="'debug-scale-' + profile" />
            <div class="debug-profile-body">
              <div class="debug-profile-title">
                <label :for="'debug-profile-' + profile" class="debug-profile-label">{{ optionName(profile) }}</label>
                <nexus-badge v-if="current.activeProfile === profile" tone="info" :label="t('生效中')" />
              </div>
              <p :id="'debug-scale-' + profile">{{ debugText(scales[profile], { history: selection.historyScale }) }}</p>
            </div>
          </div>
        </div>
      </fieldset>
      <div class="debug-columns debug-parameters">
        <label class="debug-field">
          {{ t('大量数据历史规模') }}
          <FormSelect v-model.number="selection.historyScale" :disabled="locked || selection.profile !== 'heavy'">
            <option :value="600">{{ t('600 条历史记录（标准压测 · 60 天）') }}</option>
            <option :value="2000">{{ t('2,000 条历史记录（高负载压测 · 90 天）') }}</option>
          </FormSelect>
        </label>
        <label class="debug-field">
          <span>{{ t('模拟数据种子') }} <small v-if="simulated">· {{ debugText('当前种子 {seed}', { seed: current.seed }) }}</small></span>
          <FormSelect v-model="selection.seedMode" :disabled="locked">
            <option value="fixed">{{ t('固定基准种子（可复现）') }}</option>
            <option value="random">{{ t('每次随机生成新种子') }}</option>
          </FormSelect>
        </label>
      </div>
      <div class="debug-submit">
        <p role="status">{{ summary }}</p>
        <button type="submit" class="primary" :disabled="blocked || !changed"
          :aria-busy="restarting">
          {{ t('应用所选档位') }}
        </button>
      </div>
    </form>

    <section v-show="activeTab === 'engine'" id="debug-panel-engine" class="debug-section" role="tabpanel"
      aria-labelledby="debug-tab-engine" tabindex="0">
      <div class="debug-section-heading">
        <div>
          <h3 class="debug-heading">{{ t('实时模拟执行引擎') }}</h3>
          <p class="debug-description">{{ t(simulated ? '运行中心启动的模拟脚本和队列使用以下设置。运行结束后将归档到模拟历史并触发模拟通知。'
            : '切换到模拟数据档位后可配置执行引擎。') }}</p>
        </div>
        <nexus-badge :tone="running.enabled ? 'info' : 'neutral'"
          :label="t(running.enabled ? '模拟任务运行中' : '模拟任务未启动')" />
      </div>
      <fieldset class="debug-profile-fieldset" :disabled="engineDisabled">
        <legend>{{ t('步骤推进速率') }}</legend>
        <div class="debug-speed-options">
          <div v-for="speed in debugExecutionSpeeds" :key="speed" class="debug-profile"
            :data-selected="selectedSpeed === speed">
            <input :id="'debug-speed-' + speed" v-model="selectedSpeed" type="radio" name="executionSpeed" :value="speed"
              :aria-describedby="'debug-speed-description-' + speed" @change="setSpeed(speed)" />
            <div class="debug-profile-body">
              <label :for="'debug-speed-' + speed" class="debug-profile-label">{{ t(debugSpeedLabels[speed].title) }}</label>
              <p :id="'debug-speed-description-' + speed">{{ t(debugSpeedLabels[speed].description) }}</p>
            </div>
          </div>
        </div>
      </fieldset>
      <label class="debug-field" for="debug-execution-outcome">
        {{ t('模拟运行结果策略') }}
        <FormSelect id="debug-execution-outcome" :key="outcomeInput" :model-value="current.executionOutcome"
          :aria-label="t('模拟运行结果策略')" :placeholder="t('切换模拟档位后生效')" :disabled="engineDisabled"
          @update:model-value="setOutcome($event as DebugExecutionOutcome)">
          <option v-for="outcome in debugExecutionOutcomes" :key="outcome" :value="outcome">{{ t(debugOutcomeLabels[outcome]) }}</option>
        </FormSelect>
      </label>
      <div class="debug-running-group">
        <nexus-switch-list>
          <nexus-switch-setting :title="t('启用模拟运行中状态')"
            :description="t(simulated ? '今日概览与运行中心将同步显示模拟任务和实时日志。' : '切换到任一模拟数据档位后可启用。')"
            :value.prop="running.enabled" :disabled.prop="engineDisabled"
            @nexus-change="toggleRunning" />
        </nexus-switch-list>
        <div v-if="running.enabled" class="debug-running">
          <label class="debug-field">
            {{ t('运行阶段预设') }}
            <FormSelect :key="sceneInput" :model-value="running.scene" :disabled="engineDisabled" @update:model-value="setScene($event as DebugScene)">
              <option v-for="scene in debugScenes" :key="scene" :value="scene">{{ t(stageLabels[scene]) }}</option>
            </FormSelect>
          </label>
          <div class="debug-running-details">
            <div class="debug-running-step">
              <strong>{{ t(stageLabels[running.scene]) }}</strong>
              <span>{{ debugText('当前步骤 {step}/{total}', { step: steps[running.scene], total: 4 }) }}</span>
            </div>
            <progress :value="steps[running.scene]" max="4" :aria-label="t('模拟运行进度')" />
            <small>{{ t('同步运行 ID') }} · <code>{{ running.runId }}</code></small>
          </div>
        </div>
        <div v-else class="debug-actions">
          <button type="button" :disabled="engineDisabled" @click="setScene('mid')">{{ t('快捷启动：多端队列运行中') }}</button>
          <button type="button" :disabled="engineDisabled" @click="setScene('retry')">{{ t('快捷启动：重试恢复场景') }}</button>
        </div>
      </div>
    </section>

    <section v-show="activeTab === 'preview'" id="debug-panel-preview" class="debug-section" role="tabpanel"
      aria-labelledby="debug-tab-preview" tabindex="0">
      <div>
        <h3 class="debug-heading">{{ t('异常提示与界面状态预览') }}</h3>
        <p class="debug-description">{{ t('切换持续提醒，或单次触发一条 Toast。') }}</p>
      </div>
      <nexus-switch-list>
        <nexus-switch-setting v-for="item in debugPreviewOptions" :key="item.id" :title="t(item.title)" :description="t(item.description)"
          :value.prop="debug.preview.state[item.id]" @nexus-change="debug.preview.toggle(item.id, $event.detail.value)" />
      </nexus-switch-list>
      <div class="debug-toast-actions">
        <h4>{{ t('单次触发 Toast') }}</h4>
        <div class="debug-actions">
          <button v-for="item in debugToastOptions" :key="item.tone" type="button" :data-tone="item.tone"
            @click="debug.preview.showToast(item.tone)">{{ t(item.label) }}</button>
        </div>
      </div>
    </section>

    <section v-show="activeTab === 'coverage'" id="debug-panel-coverage" class="debug-section" role="tabpanel"
      aria-labelledby="debug-tab-coverage" tabindex="0">
      <div class="debug-section-heading">
        <div>
          <h3 class="debug-heading">{{ t('全板块模拟覆盖健康总览') }}</h3>
          <p class="debug-description">{{ t('查看当前档位下各板块的模拟覆盖状态。') }}</p>
        </div>
        <nexus-badge :tone="coverageStatus.tone"
          :label="coverageStatus.label ? t(coverageStatus.label) : debugText('{count} 项已覆盖', { count: debugCoverage.length })" />
      </div>
      <ul class="debug-columns debug-coverage" role="list">
        <li v-for="[name, status] in debugCoverage" :key="name">
          <span>{{ t(name) }}</span>
          <nexus-badge :tone="coverageStatus.tone" :label="t(coverageStatus.label ?? status)" />
        </li>
      </ul>
    </section>

    <section v-show="activeTab === 'performance'" id="debug-panel-performance" class="debug-section" role="tabpanel"
      aria-labelledby="debug-tab-performance" tabindex="0">
      <h3 class="debug-heading">{{ t('前端性能调试') }}</h3>
      <nexus-switch-list>
        <nexus-switch-setting :title="t('显示前端性能信息浮标')"
          :description="t('采集路由和控制面请求耗时，按需统计 DOM 节点数。')"
          :value.prop="debug.performance.state.enabled" @nexus-change="debug.setPerformance($event.detail.value)" />
      </nexus-switch-list>
    </section>
    <ModalTransition>
      <nexus-confirm-dialog v-if="confirmingRestore" :open.prop="true" tone="danger"
        :title="t('关闭模拟并复原真实数据？')" :message="t('将安全重启并复原真实数据。')"
        :confirm-label="t('复原并安全重启')" :confirm-disabled.prop="blocked"
        @nexus-confirm="restore" @nexus-cancel="confirmingRestore = false" @nexus-close="confirmingRestore = false" />
    </ModalTransition>
  </div>
</template>

<style scoped>
.debug-settings, .debug-section, .debug-profile-body, .debug-field, .debug-source-details, .debug-running-details, .debug-toast-actions {
  display: grid;
  min-width: 0;
}
.debug-settings { container-type: inline-size; gap: 16px; }
.debug-section { gap: 16px; }
.debug-section h3, .debug-section h4, .debug-section p, .debug-source h3, .debug-source p, .debug-restart-status p { margin: 0; }
.debug-heading { color: var(--text); font-size: 17px; font-weight: 700; }
.debug-section h4, .debug-profile-fieldset legend:not(.debug-heading) { font-size: 13px; font-weight: 650; }
.debug-section .debug-description { margin-block-start: 4px; }
.debug-source, .debug-submit, .debug-running-step, .debug-actions, .debug-source-title, .debug-profile-title,
.debug-section-heading, .debug-restart-status {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}
.debug-source, .debug-submit, .debug-running-step, .debug-section-heading, .debug-restart-status { justify-content: space-between; }
.debug-section-heading { align-items: flex-start; gap: 6px 12px; }
.debug-source {
  min-width: 0;
  gap: 10px 16px;
  padding: 12px 14px;
  border: 1px solid var(--border);
  border-inline-start: 3px solid var(--ok);
  border-radius: var(--nx-radius-md);
  background: var(--content-control);
  box-shadow: var(--nx-surface-shadow);
}
.debug-source.simulated { border-inline-start-color: var(--warning); }
.debug-source-details { gap: 3px; }
.debug-source h3 { color: var(--muted); font-size: 12px; font-weight: 500; }
.debug-source strong { font-size: 14px; }
.debug-source .debug-restore {
  color: var(--nx-color-danger);
  border-color: color-mix(in srgb, var(--nx-color-danger) 35%, var(--border));
  background: color-mix(in srgb, var(--nx-color-danger) 8%, var(--content-control));
}
.backup-counts { display: inline-block; margin-inline-start: 8px; }
.debug-section p, .debug-field, .debug-running-details, .debug-restart-status p { color: var(--muted); font-size: 12px; }
.debug-restart-status {
  padding: 8px 12px;
  border: 1px solid var(--warning);
  border-radius: var(--nx-radius-md);
}
.debug-tabs { display: flex; flex-wrap: wrap; gap: 4px 8px; border-bottom: 1px solid var(--border); }
.debug-tabs button {
  flex: 1 0 auto;
  min-width: 0;
  padding: 8px 10px;
  border: 0;
  border-bottom: 2px solid transparent;
  border-radius: var(--nx-radius-md) var(--nx-radius-md) 0 0;
  color: var(--muted);
  background: transparent;
  box-shadow: none;
  font-size: 13px;
  font-weight: 650;
}
.debug-tabs button:hover, .debug-tabs button[aria-selected='true'] { color: var(--text); background: var(--accent-soft); }
.debug-tabs button[aria-selected='true'] { border-bottom-color: var(--accent); }
.debug-tabs button span { margin-inline-end: 6px; color: var(--accent); }
.debug-profile-fieldset { padding: 0; margin: 0; min-inline-size: 0; border: 0; box-shadow: none; }
.debug-profile-fieldset legend { padding: 0; }
.debug-speed-options, .debug-profiles { margin-block-start: 10px; }
.debug-columns, .debug-running { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 9px 12px; }
.debug-profile {
  position: relative;
  display: grid;
  align-items: start;
  grid-template-columns: auto minmax(0, 1fr);
  gap: 9px;
  padding: 11px 12px;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  background: var(--content-control);
  box-shadow: var(--nx-surface-shadow);
}
.debug-profile:hover { border-color: var(--border-strong); }
.debug-profile[data-selected='true'] { border-color: var(--accent); background: var(--accent-soft); }
.debug-profile:focus-within { outline: 2px solid var(--accent); outline-offset: 2px; }
.debug-profile input {
  appearance: auto;
  accent-color: var(--accent);
  min-height: 0;
  width: 15px;
  height: 15px;
  margin: 3px 0 0;
  padding: 0;
  box-shadow: none;
}
.debug-profile-body { gap: 3px; justify-items: start; }
.debug-profile-title { gap: 3px 7px; }
.debug-profile-label { color: var(--text); font-size: 13px; font-weight: 650; cursor: pointer; }
.debug-profile-label::after { content: ''; position: absolute; inset: 0; }
.debug-speed-options { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 8px 12px; }
.debug-profile input:disabled + .debug-profile-body label { cursor: default; }
.debug-coverage { margin: 0; padding: 0; list-style: none; row-gap: 0; column-gap: 18px; }
.debug-coverage li {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 4px 8px;
  min-width: 0;
  padding: 9px 0;
  border-top: 1px solid var(--border);
  color: var(--text);
  font-size: 12px;
}
.debug-field { gap: 4px; align-content: start; }
.debug-field small { font-size: inherit; font-weight: 400; }
.debug-submit { padding-block-start: 12px; border-top: 1px solid var(--border); }
.debug-submit button { margin-inline-start: auto; }
.debug-running-group > :not(nexus-switch-list) {
  padding: 12px 14px;
  background: var(--content-control);
  border: 1px solid var(--border);
  border-top: 0;
  border-radius: 0 0 var(--nx-radius-md) var(--nx-radius-md);
}
.debug-running-group nexus-switch-list { display: block; border-end-start-radius: 0; border-end-end-radius: 0; }
.debug-running { align-items: center; }
.debug-running-details { gap: 3px; }
.debug-running-details progress { width: 100%; height: 8px; accent-color: var(--accent); }
.debug-running-details code { overflow-wrap: anywhere; }
.debug-running-step strong { color: var(--text); }
.debug-toast-actions { gap: var(--nx-action-gap); }
.debug-toast-actions [data-tone='info'] { color: var(--accent); }
.debug-toast-actions [data-tone='warning'] { color: var(--warning); }
.debug-toast-actions [data-tone='danger'] { color: var(--nx-color-danger); }
@container (min-width: 900px) {
  .debug-profiles { grid-template-columns: repeat(4, minmax(0, 1fr)); }
}
@container (max-width: 540px) {
  .debug-tabs { gap: 3px; }
  .debug-tabs button { padding-inline: 4px; font-size: 12px; }
  .debug-tabs button span { display: none; }
  .debug-parameters, .debug-coverage, .debug-running, .debug-speed-options { grid-template-columns: minmax(0, 1fr); }
  .debug-profile { padding: 9px; gap: 6px; }
  .backup-counts { display: block; margin-inline-start: 0; }
  .debug-submit button { margin-inline-start: 0; }
}
</style>
