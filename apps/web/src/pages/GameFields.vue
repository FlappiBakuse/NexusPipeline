<script setup lang="ts">
import { fieldHelp as vHelp } from '../components/field-help';
import { computed, watch } from 'vue';
import { useAdapterAvailability } from './adapter-availability';
import type { AutomationBundle } from '../control/wire.generated';
import type { AutomationStore } from '../app/store-ports';
import { desktop } from '../app/desktop';
import { usePathPicker } from './editor-path-picker';
import { readScriptPaths, scriptPathKey, type ScriptPaths } from './script-paths';
import { t, registerMessages } from '../app/locale';
registerMessages({ '客户端由脚本自身启动': 'The script launches its own client' });
import EmulatorFields from './EmulatorFields.vue';
type Script = AutomationBundle['scripts'][number];
type Target = NonNullable<Script['target']>;
const props = defineProps<{ modelValue: Script; store: AutomationStore }>();
const emit = defineEmits<{ 'update:modelValue': [value: Script] }>();
const paths = computed(() => readScriptPaths(props.store, props.modelValue));
const choosePath = usePathPicker();
const available = useAdapterAvailability(props.store, () => props.modelValue.extensionId || null, () => true, () => {});
const policyPending = computed(() => props.modelValue.kind === 'specialized' && !available.details.value);
const policy = computed(() => available.details.value?.manifest.specialized?.instancePolicy);
const selfManagedPc = computed(() => policy.value?.selfManagedPcLaunch === true && target.value.kind === 'pc');
watch([policy, () => props.modelValue.target?.kind], () => {
  const rule = policy.value;
  if (!rule) return;
  const next = { ...props.modelValue, updateConfigurationAtFinish: rule.requiresConfigurationSync ? true : props.modelValue.updateConfigurationAtFinish };
  if (rule.selfManagedPcLaunch && next.target?.pc) {
    next.target = { ...next.target, launchByHost: false, waitSeconds: 0, pc: { ...next.target.pc, arguments: [] } };
    paths.value.gameArguments = '';
  }
  if (JSON.stringify(next) !== JSON.stringify(props.modelValue)) emit('update:modelValue', next);
});
function path(key: Exclude<keyof ScriptPaths, 'judgeLanguage' | 'emulatorRoot'>, value: string): void {
  paths.value[key] = value;
  props.store.dirty.add(scriptPathKey(props.modelValue.id));
  if (!props.modelValue.target) update({});
  if (key === 'androidTool' && target.value.android?.emulator) {
    const { emulator: omitted, ...manual } = target.value.android;
    update({ android: manual });
  }
}
async function browse(key: 'gamePath' | 'androidTool'): Promise<void> {
  const mode = target.value.kind;
  const selected = await choosePath('file');
  if (!selected || mode !== target.value.kind) return;
  if (key === 'gamePath') pcPath(selected);
  else path(key, selected);
}
const target = computed<Target>(
  () =>
    props.modelValue.target || {
      kind: 'pc',
      launchByHost: false,
      forceCloseAtEnd: props.modelValue.kind === 'specialized',
      waitSeconds: 30,
      pc: {
        launchExecutable: { rootId: props.modelValue.rootId, relative: '' },
        readyExecutable: { rootId: props.modelValue.rootId, relative: '' },
        arguments: [],
        readinessMode: 'process'
      }
    }
);
function update(value: Partial<Target>): void {
  emit('update:modelValue', { ...props.modelValue, target: { ...target.value, ...value } });
}
function mode(value: string): void {
  if (value === target.value.kind || value === 'android' && policy.value?.supportsAndroid === false) return;
  const common = {
    launchByHost: target.value.launchByHost,
    forceCloseAtEnd: target.value.forceCloseAtEnd,
    waitSeconds: target.value.waitSeconds
  };
  const path = { rootId: props.modelValue.rootId, relative: '' };
  emit('update:modelValue', {
    ...props.modelValue,
    target:
      value === 'pc'
        ? {
            ...common,
            kind: 'pc',
            pc: {
              launchExecutable: path,
              readyExecutable: path,
              arguments: [],
              readinessMode: 'process'
            }
          }
        : {
            ...common,
            kind: 'android',
            android: {
              driver: 'genericAdb',
              tool: path,
              endpoint: '127.0.0.1:5555',
              package: '',
              startArguments: []
            }
          }
  });
}
function pcPath(value: string): void {
  path('gamePath', value);
  if (!target.value.pc) return;
  const game = { rootId: props.modelValue.rootId, relative: value };
  update({ pc: { ...target.value.pc, launchExecutable: game, readyExecutable: game } });
}
function android(key: string, value: string): void {
  if (target.value.android) {
    const { emulator, ...manual } = target.value.android;
    update({ android: { ...manual, ...(key !== 'endpoint' && emulator ? { emulator } : {}), [key]: value } });
  }
}
</script>

<template>
  <section class="game-fields">
    <h3>{{ t('游戏联动设置') }}</h3>
    <div class="switch-grid">
      <nexus-switch-setting
        data-draft-field="GameFields/selfManagedPc ? false : target.launchByHost"
        :title="t('启动游戏')"
        :description="t('任务开始前主动启动游戏')"
        :value.prop="selfManagedPc ? false : target.launchByHost"
        :disabled.prop="policyPending || selfManagedPc"
        @nexus-change="update({ launchByHost: $event.detail.value })"
      />
      <nexus-switch-setting
        data-draft-field="GameFields/target.forceCloseAtEnd"
        :title="t('强制关闭')"
        :description="t('仅清理本次持有的游戏进程')"
        :value.prop="target.forceCloseAtEnd"
        @nexus-change="update({ forceCloseAtEnd: $event.detail.value })"
      />
      <nexus-switch-setting
        data-draft-field="GameFields/modelValue.updateConfigurationAtFinish"
        :title="t('自动更新配置')"
        :description="t('运行结束时同步用户配置')"
        :value.prop="modelValue.updateConfigurationAtFinish"
        :disabled.prop="policyPending || policy?.requiresConfigurationSync === true"
        @nexus-change="
          emit('update:modelValue', { ...modelValue, updateConfigurationAtFinish: $event.detail.value })
        "
      />
    </div>
    <div class="game-grid">
      <template v-if="target.kind === 'pc'">
        <label v-help="t('游戏路径用于启动与进程身份核验；清理仅作用于本次持有的目标。')">
          <span class="field-help-caption"><span>{{ t('游戏路径') }} </span><em v-if="target.launchByHost || target.forceCloseAtEnd">*</em></span>
          <nexus-path-picker
            :aria-label="t('游戏路径')"
            :aria-required="target.launchByHost || target.forceCloseAtEnd"
            :value.prop="paths.gamePath"
            :placeholder="t('游戏可执行文件路径')"
            :kinds.prop="['file']"
            :browse-allowed.prop.camel="!!desktop"
            @nexus-change="pcPath($event.detail.value)"
            @nexus-browse="browse('gamePath')"
          />
        </label>
        <label v-help="selfManagedPc ? t('客户端由脚本自身启动时，此项停用。') : t('启动游戏时传给游戏主程序的命令行参数；包含空格的参数使用双引号。')">
          <span class="field-help-caption"><span>{{ t('脚本自启动参数') }}</span></span>
          <nexus-text-input
        data-draft-field="GameFields/paths.gameArguments"
            :aria-label="t('游戏启动参数')"
            :value.prop="paths.gameArguments"
            :disabled.prop="policyPending || selfManagedPc"
            @nexus-change="path('gameArguments', $event.detail.value)"
          />
        </label>
      </template>
      <template v-else>
        <EmulatorFields :model-value="modelValue" :store="store" @update:model-value="emit('update:modelValue', $event)" />
        <label v-help="t('选择 Host 上用于连接安卓设备的 ADB 可执行文件；设备地址和游戏包名分别填写。')">
          <span class="field-help-caption"><span>{{ t('ADB 程序路径') }}</span></span>
          <nexus-path-picker
            :placeholder="t('ADB 可执行文件路径')"
          :aria-label="t('ADB 程序路径')"
            :kinds.prop="['file']"
            :value.prop="paths.androidTool"
            :browse-allowed.prop.camel="!!desktop"
            @nexus-change="path('androidTool', $event.detail.value)"
            @nexus-browse="browse('androidTool')"
          />
        </label>
        <label v-help="t('填写精确的 ADB serial/address；发现模拟器实例后会带入对应地址。')">
          <span class="field-help-caption"><span>{{ t('ADB 地址') }}</span></span>
          <nexus-text-input
        data-draft-field="GameFields/target.android?.endpoint || ''"
            :placeholder="t('模拟器 ADB 地址')"
          :aria-label="t('ADB 地址')"
            :value.prop="target.android?.endpoint || ''"
            @nexus-change="android('endpoint', $event.detail.value)"
          />
        </label>
        <label v-help="t('填写安卓游戏的应用包名，用于启动与本次目标身份核验。')">
          <span class="field-help-caption"><span>{{ t('游戏包名') }}</span></span>
          <nexus-text-input
        data-draft-field="GameFields/target.android?.package || ''"
            :aria-label="t('游戏包名')"
            :value.prop="target.android?.package || ''"
            @nexus-change="android('package', $event.detail.value)"
          />
        </label>
      </template>
      <label v-help="t('PC 客户端使用游戏可执行文件；安卓模拟器使用 ADB 与游戏包名。')">
        <span class="field-help-caption"><span>{{ t('启动方式') }}</span></span>
        <FormSelect
        data-draft-field="GameFields/target.kind" :value="target.kind" @change="mode(($event.target as HTMLSelectElement).value)">
          <option value="pc">{{ t('PC 客户端') }}</option>
          <option value="android" :disabled="policy?.supportsAndroid === false">{{ t('安卓模拟器') }}</option>
        </FormSelect>
      </label>
      <label v-help="t('宿主启动游戏后等待指定秒数，再继续运行脚本；客户端由脚本自身启动时停用。')">
        <span class="field-help-caption"><span>{{ t('启动后等待秒数') }}</span></span>
        <nexus-number-input
        data-draft-field="GameFields/target.waitSeconds"
          :aria-label="t('启动后等待秒数')"
          :min.prop="0"
          :max.prop="604800"
          :value.prop="target.waitSeconds"
          :disabled.prop="policyPending || selfManagedPc"
          @nexus-change="update({ waitSeconds: $event.detail.value })"
        />
      </label>
    </div>
  </section>
</template>

<style scoped>
.game-fields {
  border-top: 1px solid var(--border);
  padding-top: 20px;
}
h3 {
  font-size: 15px;
  line-height: 1.35;
  margin: 0 0 14px;
}
.switch-grid {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: var(--nx-form-group-gap) 12px;
}
.switch-grid nexus-switch-setting {
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  padding: 12px 16px;
  background: var(--content-control);
  box-shadow: var(--nx-surface-shadow);
}
.game-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: var(--nx-form-group-gap) 16px;
  margin-block-start: var(--nx-form-group-gap);
}
label {
  display: flex;
  flex-wrap: wrap;
  align-content: start;
  gap: var(--nx-form-label-gap) 2px;
  color: var(--muted);
  font-size: 12px;
  font-weight: 600;
}
label > :not(em) {
  flex-basis: 100%;
  width: 100%;
}
em {
  color: var(--bad);
  font-style: normal;
}
@media (max-width: 650px) {
  .switch-grid,
  .game-grid {
    grid-template-columns: minmax(0, 1fr);
  }
}
</style>
