<script setup lang="ts">
import { fieldHelp as vHelp, markInvalidField, reportInvalidField } from '../components/form-validation';
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue';
import type { ControlHostSettingsValues } from '../control/wire.generated';
import type { InterfaceValues } from '../control/interface';
import type { UiElement } from '@nexuspipeline/extension-sdk';
import { t } from '../app/locale';

const props = defineProps<{
  category: string;
  value: ControlHostSettingsValues;
  disabled: boolean;
  remote?: boolean;
  locale: InterfaceValues['locale'];
  localeDisabled: boolean;
  feedback?: '' | 'waiting' | 'saving';
  localeFeedback?: '' | 'waiting' | 'saving';
}>();
const emit = defineEmits<{
  patch: [value: Partial<ControlHostSettingsValues>];
  locale: [value: InterfaceValues['locale']];
  'proxy-inactive': [];
}>();
type Values = ControlHostSettingsValues;
const activeField = ref('');
const feedback = computed(() => activeField.value === 'interfaceLocale' ? props.localeFeedback : props.feedback);
watch(feedback, value => { if (!value) activeField.value = ''; });
function status(field: string): string {
  return activeField.value === field && feedback.value ? t(feedback.value === 'saving' ? '保存中…' : '结果待确认') : '';
}
function submit(field: string, value: Partial<Values>): void {
  activeField.value = field;
  emit('patch', value);
}
function changeLocale(value: InterfaceValues['locale']): void {
  activeField.value = 'interfaceLocale';
  emit('locale', value);
}
const mcpPortField = ref<HTMLElement>();
function service(value: Partial<Values['service']>): boolean {
  const next = { ...props.value.service, ...value };
  if (next.mcpEnabled && next.webPort === next.mcpPort) {
    const port = mcpPortField.value?.querySelector<HTMLElement>('nexus-number-input');
    if (port) {
      markInvalidField(port);
      reportInvalidField(port);
    }
    return false;
  }
  submit(Object.keys(value)[0]!, { service: next });
  return true;
}
function changeMcpEnabled(event: CustomEvent<{ value: boolean }>): void {
  if (!service({ mcpEnabled: event.detail.value }))
    (event.currentTarget as UiElement<'nexus-switch-setting'>).value = props.value.service.mcpEnabled;
}
function desktop(value: Partial<Values['desktop']>): void {
  submit(Object.keys(value)[0]!, { desktop: { ...props.value.desktop, ...value } });
}
const proxyInput = ref<Values['proxy']>();
const proxyValue = computed(() => proxyInput.value || props.value.proxy);
const proxyInactive = computed(() => proxyValue.value.mode !== 'http');
const proxyDisabled = computed(() => props.disabled || proxyInactive.value);
const proxyAddressInvalid = ref(false);
const proxyAddressField = ref<HTMLInputElement>();
watch(() => props.value.proxy, () => { proxyInput.value = undefined; proxyAddressInvalid.value = false; });
watch(() => props.category === 'proxy' && proxyInactive.value, (inactive) => {
  if (inactive) {
    proxyAddressInvalid.value = false;
    emit('proxy-inactive');
  }
}, { flush: 'sync' });
onBeforeUnmount(() => { if (props.category === 'proxy') emit('proxy-inactive'); });

function validProxyAddress(value: string | null): boolean {
  if (!value || value.length > 2048 || value !== value.trim() || /[\p{Cc}#]/u.test(value) || !/^https?:\/\//i.test(value)) return false;
  const url = URL.parse(value);
  return !!url?.hostname && !url.username && !url.password;
}
function editProxyAddress(url: string): void {
  proxyInput.value = { ...proxyValue.value, url: url || null };
  proxyAddressInvalid.value = false;
}
async function proxy(value: Partial<Values['proxy']>): Promise<void> {
  if (props.disabled || (!value.mode && proxyDisabled.value)) return;
  const next = value.mode && value.mode !== 'http'
    ? { ...props.value.proxy, mode: value.mode }
    : { ...proxyValue.value, ...value };
  proxyInput.value = next;
  if (next.mode === 'http' && !validProxyAddress(next.url)) {
    proxyAddressInvalid.value = true;
    await nextTick();
    if (proxyAddressInvalid.value && proxyAddressField.value)
      reportInvalidField(proxyAddressField.value, t('请输入有效的 HTTP 或 HTTPS 代理地址。'));
    return;
  }
  proxyAddressInvalid.value = false;
  submit(Object.keys(value)[0]!, { proxy: next });
}
function updates(value: Partial<Values['updates']>): void {
  submit(Object.keys(value)[0]!, { updates: { ...props.value.updates, ...value } });
}
</script>

<template>
  <div class="settings-fields">
    <template v-if="category === 'service'">
      <nexus-switch-list>
        <nexus-switch-setting
          :title="[t('开机自启'), status('autoStart')].filter(Boolean).join(' · ')"
          :description="t('注册到当前用户启动项')"
          :value.prop="value.autoStart"
          :disabled.prop="disabled"
          @nexus-change="submit('autoStart', { autoStart: $event.detail.value })"
        />
        <nexus-switch-setting
          :title="[t('登录自启动时显示客户端'), status('openOnStartup')].filter(Boolean).join(' · ')"
          :description="
            t(
              '登录自启动时显示桌面客户端；轻量模式下也决定首次启动是否打开网页。关闭后仍可双击或通过托盘打开。'
            )
          "
          :value.prop="value.desktop.openOnStartup"
          :disabled.prop="disabled"
          @nexus-change="desktop({ openOnStartup: $event.detail.value })"
        />
      </nexus-switch-list>
      <div class="columns three">
        <label>
          {{ t('历史保留天数') }} <small v-if="status('historyRetentionDays')" role="status">{{ status('historyRetentionDays') }}</small>
          <FormNumber
            :disabled="disabled"
            :model-value="value.historyRetentionDays"
            :min="1"
            :max="180"
            @update:model-value="$event !== null && submit('historyRetentionDays', { historyRetentionDays: $event })"
          />
        </label>
        <label v-help="t('填写 0 或 1024–65535；0 由系统分配端口。端口修改在重启后生效，日志级别即时生效。')">
          <span class="field-help-caption"><span>{{ t('Web 端口') }} <small v-if="status('webPort')" role="status">{{ status('webPort') }}</small></span></span>
          <FormNumber
            :disabled="disabled"
            :model-value="value.service.webPort"
            :aria-label="t('Web 端口')"
            :min="0"
            :max="65535"
            :validate="(port) => port === 0 || (port !== null && port >= 1024 &&
              (!value.service.mcpEnabled || port !== value.service.mcpPort))"
            @update:model-value="$event !== null && service({ webPort: $event })"
          />
        </label>
        <label>
          {{ t('日志级别') }} <small v-if="status('logLevel')" role="status">{{ status('logLevel') }}</small>
          <FormSelect
            :disabled="disabled"
            :model-value="value.logLevel"
            @update:model-value="submit('logLevel', { logLevel: $event })"
          >
            <option value="debug">{{ t('调试') }}</option>
            <option value="info">{{ t('信息') }}</option>
            <option value="warning">{{ t('警告') }}</option>
            <option value="error">{{ t('错误') }}</option>
            <option value="fatal">{{ t('致命') }}</option>
          </FormSelect>
        </label>
      </div>
      <div class="columns">
        <label>
          {{ t('界面语言') }} <small v-if="status('interfaceLocale')" role="status">{{ status('interfaceLocale') }}</small>
          <FormSelect
            :model-value="locale"
            :disabled="disabled || localeDisabled"
            @update:model-value="changeLocale($event)"
          >
            <option value="zh-CN">简体中文</option>
            <option value="en-US">English</option>
          </FormSelect>
        </label>
        <label v-help="t('控制 CLI、托盘、通知和后台日志；界面语言单独设置。')">
          <span class="field-help-caption"><span>{{ t('宿主语言') }} <small v-if="status('locale')" role="status">{{ status('locale') }}</small></span></span>
          <FormSelect
            :disabled="disabled"
            :model-value="value.locale"
            @update:model-value="submit('locale', { locale: $event })"
          >
            <option value="zhCn">简体中文</option>
            <option value="enUs">English</option>
          </FormSelect>
        </label>
      </div>
    </template>
    <template v-else-if="category === 'remote'">
      <nexus-switch-list>
        <nexus-switch-setting
          :title="[t('远程访问'), status('allowRemoteAccess')].filter(Boolean).join(' · ')"
          :description="t('绑定所有网卡，API 需要访问令牌；本地 127.0.0.1 请求豁免') + '\n' + t('其他设备请使用本机局域网 IP 与实际 Web 端口，并提供访问令牌。localhost 与 0.0.0.0 用于本机地址或监听配置。') + (remote ? '\n' + t('关闭后会立即断开远程访问。如需重启，请在宿主本机打开设置。') : '')"
          :value.prop="value.service.allowRemoteAccess"
          :disabled.prop="disabled"
          @nexus-change="service({ allowRemoteAccess: $event.detail.value })"
        />
      </nexus-switch-list>
      <slot name="token" />
      <nexus-switch-list>
        <nexus-switch-setting
          :title="[t('启用 MCP 服务'), status('mcpEnabled')].filter(Boolean).join(' · ')"
          :description="t('重启后监听本机 MCP 端点')"
          :value.prop="value.service.mcpEnabled"
          :disabled.prop="disabled"
          @nexus-change="changeMcpEnabled"
        />
        <nexus-switch-setting
          :title="[t('允许 MCP 写入与执行'), status('mcpWriteEnabled')].filter(Boolean).join(' · ')"
          :description="t('默认关闭。开启后允许修改配置、运行任务和发送测试通知。')"
          :value.prop="value.service.mcpWriteEnabled"
          :disabled.prop="disabled"
          @nexus-change="service({ mcpWriteEnabled: $event.detail.value })"
        />
      </nexus-switch-list>
      <label ref="mcpPortField" v-help="t('MCP 使用本机独立端口；监听与工具权限变更需重启服务，端口冲突会使 MCP 不可用。')">
        <span class="field-help-caption"><span>{{ t('MCP 端口') }} <small v-if="status('mcpPort')" role="status">{{ status('mcpPort') }}</small></span></span>
        <FormNumber
          :disabled="disabled"
          :model-value="value.service.mcpPort"
          :aria-label="t('MCP 端口')"
          :min="1024"
          :max="65535"
          :validate="(port) => port !== null && (!value.service.mcpEnabled || port !== value.service.webPort)"
          @update:model-value="$event !== null && service({ mcpPort: $event })"
        />
      </label>
    </template>
    <div v-else-if="category === 'proxy'" class="proxy-fields">
      <label v-help="t('下载、更新和宿主 HTTP 请求使用代理，回环地址直连；SMTP 不使用此 HTTP 代理。')">
        <span class="field-help-caption"><span>{{ t('代理模式') }} <small v-if="status('mode')" role="status">{{ status('mode') }}</small></span></span>
        <FormSelect
          :disabled="disabled"
          :model-value="proxyValue.mode"
          @update:model-value="proxy({ mode: $event })"
        >
          <option value="none">{{ t('不使用代理') }}</option>
          <option value="system">{{ t('系统代理') }}</option>
          <option value="http">{{ t('HTTP 代理') }}</option>
        </FormSelect>
      </label>
      <label v-help="t('代理地址需包含 http:// 或 https://。')">
        <span class="field-help-caption"><span>{{ t('代理地址') }} <small v-if="status('url')" role="status">{{ status('url') }}</small></span></span>
        <input
          ref="proxyAddressField"
          :aria-label="t('代理地址')"
          :disabled="proxyDisabled"
          :value="proxyValue.url || ''"
          type="url"
          :required="!proxyDisabled"
          :aria-invalid="proxyAddressInvalid ? 'true' : undefined"
          placeholder="http://127.0.0.1:7890"
          @input="editProxyAddress(($event.target as HTMLInputElement).value)"
          @change="proxy({ url: ($event.target as HTMLInputElement).value || null })"
        />
      </label>
      <label>
        {{ t('用户名') }} <small v-if="status('userName')" role="status">{{ status('userName') }}</small>
        <input
          :disabled="proxyDisabled"
          :value="proxyValue.userName"
          autocomplete="off"
          maxlength="256"
          @change="proxy({ userName: ($event.target as HTMLInputElement).value })"
        />
      </label>
      <slot name="proxy-password" :disabled="proxyInactive" />
    </div>
    <template v-else-if="category === 'updates'">
      <nexus-switch-list>
        <nexus-switch-setting
          :title="[t('定期检查更新'), status('checkEnabled')].filter(Boolean).join(' · ')"
          :description="t('服务启动约 5 秒后首次检查，此后每次自动检查完成后间隔 12 小时')"
          :value.prop="value.updates.checkEnabled"
          :disabled.prop="disabled"
          @nexus-change="updates({ checkEnabled: $event.detail.value })"
        />
        <nexus-switch-setting
          :title="[t('闲时自动更新'), status('autoApplyEnabled')].filter(Boolean).join(' · ')"
          :description="t('发现新版本后自动下载；运行期间在安全闲时应用，启动时先更新再启动。')"
          :value.prop="value.updates.autoApplyEnabled"
          :disabled.prop="disabled"
          @nexus-change="updates({ autoApplyEnabled: $event.detail.value })"
        />
        <nexus-switch-setting
          :title="[t('插件自动更新'), status('pluginAutoUpdateEnabled')].filter(Boolean).join(' · ')"
          :description="t('启动时检查并下载；运行期间定期下载，闲时安全重启应用。')"
          :value.prop="value.updates.pluginAutoUpdateEnabled"
          :disabled.prop="disabled"
          @nexus-change="updates({ pluginAutoUpdateEnabled: $event.detail.value })"
        />
      </nexus-switch-list>
      <div class="columns">
        <label>
          {{ t('更新渠道') }} <small v-if="status('channel')" role="status">{{ status('channel') }}</small>
          <FormSelect
            :disabled="disabled"
            :model-value="value.updates.channel"
            @update:model-value="updates({ channel: $event })"
          >
            <option value="stable">{{ t('稳定版 (Stable)') }}</option>
            <option value="prerelease">{{ t('预发布 (Pre-release)') }}</option>
          </FormSelect>
        </label>
        <label v-help="t('留空时使用默认 GitHub 更新源。')">
          <span class="field-help-caption"><span>{{ t('镜像源地址') }} <small v-if="status('sourceUrl')" role="status">{{ status('sourceUrl') }}</small></span></span>
          <input
            :disabled="disabled"
            :value="value.updates.sourceUrl || ''"
            :placeholder="t('默认 GitHub')"
            @change="updates({ sourceUrl: ($event.target as HTMLInputElement).value || null })"
          />
        </label>
      </div>
      <slot name="updates" />
    </template>
  </div>
</template>

<style scoped>
.settings-fields {
  display: grid;
  gap: var(--nx-form-group-gap);
  min-width: 0;
}
.columns {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: var(--nx-form-group-gap) 16px;
}
.proxy-fields {
  display: grid;
  gap: var(--nx-form-group-gap) 16px;
  align-items: start;
}
@media (min-width: 701px) {
  html[data-desktop='true'] .proxy-fields {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}
.three {
  grid-template-columns: repeat(3, minmax(0, 1fr));
}
label {
  display: grid;
  align-content: start;
  gap: var(--nx-form-label-gap);
  min-width: 0;
  color: var(--muted);
  font-size: 12px;
  font-weight: 600;
}
input {
  width: 100%;
  box-sizing: border-box;
  min-height: 40px;
  font: inherit;
  font-weight: 400;
}
@media (max-width: 700px) {
  .columns,
  .three {
    grid-template-columns: minmax(0, 1fr);
  }
}
</style>
