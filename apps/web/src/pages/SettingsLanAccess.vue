<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import type { AppStore } from '../app/store';
import { t } from '../app/locale';
import SettingsMessage from './SettingsMessage.vue';
import { objectValue } from '../control/client';

const props = defineProps<{ store: AppStore; visible: boolean; remote: boolean }>();
const saved = computed(() => props.store.state.settings?.saved.values.service.allowRemoteAccess);
const listening = computed(() => props.store.state.settings?.effective.service.allowRemoteAccess);
const port = computed(() => props.store.state.status?.currentWebPort);
const addresses = computed(() => props.store.state.status?.accessAddresses);
const active = computed(() => props.visible && saved.value && listening.value && !props.remote && !!port.value);
const hints = {
  blocked: '此程序的 TCP 入站连接被阻止，仅更换端口无法解决。',
  missing: '未找到匹配当前地址和端口的专用网络放行规则。',
  allowed: '本机规则匹配。请在同一局域网的另一台设备上打开推荐地址验证。',
  public: '当前网卡不属于专用网络。请在本机确认网络类型。',
  policy: '防火墙策略不支持自动修复，请在本机检查入站策略。',
  disabled: '专用网络防火墙未开启，请在本机检查网络设置。',
  manual: '发现自定义规则，请在本机核对该程序的 TCP 入站规则。',
  unavailable: '无法检查规则。请核对本机权限和局域网连接。',
  cancelled: '未获得本机授权，规则未变更。',
  changed: '网络或规则已变化，请重新检查。',
  inactive: '远程访问未生效，请重新检查设置。',
  busy: '正在执行其他检查，请稍后重试。'
};
type Check = { state: keyof typeof hints; canRepair: boolean; adapter?: string; address?: string; adapters?: Record<string, string> };
function decode(input: unknown): Check {
  const value = objectValue(input);
  if (typeof value.state !== 'string' || !Object.hasOwn(hints, value.state)) throw new Error('lan_check_invalid');
  return { state: value.state as keyof typeof hints, canRepair: value.canRepair === true,
    adapter: typeof value.adapter === 'string' ? value.adapter : undefined,
    adapters: value.adapters ? objectValue(value.adapters) as Record<string, string> : undefined,
    address: typeof value.address === 'string' ? value.address : undefined };
}
const result = ref<Check>();
const busy = ref(false);
const copied = ref('');
const dialog = ref<'repair' | 'manual'>();
function authorize(): void {
  dialog.value = undefined;
  if (result.value?.canRepair && props.store.can('settings.write')) void check(true);
}
const preferred = computed(() => result.value?.address && port.value
  ? 'http://' + result.value.address + ':' + port.value : addresses.value?.lan[0]);
const others = computed(() => addresses.value?.lan.filter(url => url !== preferred.value) ?? []);
const adapter = (url: string) => result.value?.adapters?.[url.split('/')[2]?.split(':')[0] ?? ''];
const state = computed(() => result.value?.state);
const status = computed(() => {
  if (busy.value) return '检查中…';
  if (state.value === 'allowed') return '已匹配';
  if (state.value === 'blocked') return '已阻止';
  if (state.value === 'missing') return '缺少规则';
  return props.remote ? '仅本机可查' : '待核对';
});
const tone = computed(() => busy.value || !state.value ? 'quiet' : state.value === 'allowed' ? 'ok' : 'warn');
const title = computed(() => {
  if (busy.value) return '正在检查本机配置…';
  switch (state.value) {
    case 'blocked': return 'Windows 防火墙阻止了入站连接';
    case 'allowed': return '本机检查通过';
    case 'missing': return '缺少专用网络放行规则';
    case 'unavailable': return '无法读取防火墙规则';
    default: return status.value;
  }
});
let owner: AbortController | undefined;
watch([active, port], ([enabled], _, cleanup) => {
  dialog.value = undefined;
  result.value = undefined;
  copied.value = '';
  if (!enabled) return;
  owner = new AbortController();
  cleanup(() => { owner?.abort(); busy.value = false; });
  void check(false);
}, { immediate: true });

async function check(repair: boolean): Promise<void> {
  if (!active.value || busy.value || !owner) return;
  const { signal } = owner;
  busy.value = true;
  try {
    const client = props.store.client;
    const value = repair
      ? await client.write('/control/v1/local/lan-access/repair', null, decode, undefined, signal)
      : await client.read('/control/v1/local/lan-access', decode, signal);
    if (!signal.aborted) result.value = value;
  } catch {
    if (!signal.aborted) result.value = { state: 'unavailable', canRepair: false };
  } finally { if (!signal.aborted) busy.value = false; }
}
async function copy(): Promise<void> {
  if (!preferred.value) return;
  try { await navigator.clipboard.writeText(preferred.value); copied.value = '已复制地址'; }
  catch { copied.value = '请选中地址手动复制。'; }
}
</script>

<template>
  <SettingsMessage v-if="!saved" :title="t('远程访问已关闭')">
    {{ t(listening ? '远程请求已被拒绝。重启后仅监听本机地址。' : '仅本机可访问。') }}
  </SettingsMessage>
  <SettingsMessage v-else-if="!listening" :title="t('远程访问已保存')">
    {{ t('当前仅限本机访问，重启后允许局域网连接。') }}
  </SettingsMessage>
  <template v-else>
    <div class="network">
      <div class="line address">
        <div>
          <small><nexus-icon name="wifi" aria-hidden="true" />{{ t('推荐地址') }}<template v-if="result?.adapter"> · {{ result.adapter }}</template>
            <template v-if="!store.state.settings?.effective.service.webPort && port !== 58731"> · {{ t('临时端口') }}</template>
          </small>
          <strong>{{ preferred || t('未检测到可用内网地址') }}</strong>
          <small v-if="copied" role="status">{{ t(copied) }}</small>
        </div>
        <button v-if="preferred" type="button" :aria-label="t('复制地址')" @click="copy">
          <nexus-icon name="copy" aria-hidden="true" /><span>{{ t('复制地址') }}</span>
        </button>
      </div>
      <details>
        <summary class="line">{{ t('其他网卡与公网地址') }}<nexus-icon name="chevronDown" aria-hidden="true" /></summary>
        <div v-for="url in others" :key="url" class="line extra"><span>{{ adapter(url) || t('内网访问地址') }}</span><b>{{ url }}</b></div>
        <p>{{ t('公网访问地址') }} · {{ addresses?.public.join('、') || t('未检测到公网网卡地址；NAT 环境需配置公网域名与端口映射') }}</p>
      </details>
    </div>
    <div class="diagnosis">
      <div class="line">
        <b>{{ t('连接诊断') }}</b>
        <button v-if="!remote" class="recheck" type="button" :disabled="busy" @click="check(false)">
          <nexus-icon name="refresh" aria-hidden="true" />{{ t(busy ? '检查中…' : '重新检查') }}
        </button>
      </div>
      <div class="network">
        <div class="path">
          <div class="ok"><i><nexus-icon name="system" aria-hidden="true" /></i><b>{{ t('Web 服务') }}</b><small>{{ t('监听中') }} {{ port }}</small></div>
          <div :class="!busy && state === 'blocked' ? 'danger' : tone">
            <i><nexus-icon :name="tone === 'ok' ? 'shieldCheck' : 'shield'" aria-hidden="true" /></i>
            <b>{{ t('防火墙') }}</b><small>{{ t(status) }}</small>
          </div>
          <div :class="{ ok: remote }"><i><nexus-icon name="emulators" aria-hidden="true" /></i><b>{{ t('其他设备') }}</b><small>{{ t(remote ? '已连接' : '待验证') }}</small></div>
        </div>
        <SettingsMessage v-if="busy || state" class="result" :tone="tone" :title="t(title)">
          {{ busy ? t('正在核对服务监听和 Windows 防火墙规则。') : state && t(hints[state]) }}
          <template v-if="!remote && !busy" #actions>
            <button v-if="result?.canRepair && store.can('settings.write')" type="button" class="primary" @click="dialog = 'repair'">{{ t('查看修复方案') }}</button>
            <button v-else type="button" class="recheck" @click="dialog = 'manual'">{{ t(state === 'allowed' ? '仍无法访问？' : '查看检查步骤') }}</button>
          </template>
        </SettingsMessage>
      </div>
    </div>
    <nexus-modal v-if="dialog" :open.prop="visible" :title="t(dialog === 'repair' ? '修复入站规则' : '在本机检查连接')" @nexus-close="dialog = undefined">
      <div v-if="dialog === 'repair'" class="instructions">
        <b>{{ t(title) }}</b>
        <dl>
          <dt>{{ t('允许范围') }}</dt><dd>{{ t('专用网络 · 本地子网') }} · {{ result?.adapter }}</dd>
          <dt>{{ t('入站端口') }}</dt><dd>TCP {{ port }}</dd>
        </dl>
        <p>{{ t('仅允许此专用网络的本地子网访问当前 Web 端口。需在本机确认，不更改公用网络、UDP 或 MCP。') }}</p>
      </div>
      <ol v-else class="instructions">
        <li>{{ t('确认两台设备位于同一可信局域网。访客网络可能隔离设备。') }}</li>
        <li>{{ t('在宿主电脑上核对 Windows 防火墙中此程序的 TCP 入站规则。') }}</li>
        <li v-if="preferred">{{ t('从另一台设备打开以下地址，看到登录页后再输入访问令牌。') }} <b>{{ preferred }}</b></li>
      </ol>
      <button slot="footer" type="button" autofocus @click="dialog = undefined">{{ t(dialog === 'repair' ? '取消' : '关闭') }}</button>
      <button v-if="dialog === 'repair'" slot="footer" type="button" class="primary" @click="authorize">{{ t('继续本机授权') }}</button>
    </nexus-modal>
  </template>
</template>

<style scoped>
button { justify-content: center; }
.instructions { line-height: 1.65; font-size: 13px; overflow-wrap: anywhere; }
.instructions li + li { margin-top: 10px; }
dl { display: grid; grid-template-columns: auto 1fr; gap: 10px 16px; }
dt { color: var(--muted); }
dd { margin: 0; text-align: end; }
.network {
  container-type: inline-size;
  min-width: 0;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  font-size: 13px;
  line-height: 1.55;
  overflow-wrap: anywhere;
}
.line, button, .address small { display: flex; align-items: center; gap: 8px; }
.line { justify-content: space-between; flex-wrap: wrap; }
.address { background: var(--hover-bg); border-radius: 9px 9px 0 0; padding: 16px; gap: 12px; }
.address > div { flex: 1 1 215px; min-width: 0; }
.address small { font-weight: 600; }
.address strong { display: block; margin-top: 5px; font: 600 17px/1.5 "Cascadia Mono", Consolas, monospace; letter-spacing: -.55px; user-select: all; }
.address small, details, .path { color: var(--muted); }
small, details { font-size: 12px; }
details { border-top: 1px solid var(--border); padding-inline: 16px; }
summary { min-height: 40px; cursor: pointer; list-style: none; }
details[open] summary nexus-icon { transform: rotate(180deg); }
.extra, p { margin: 0; padding-bottom: 10px; }
.extra b, .path b { color: var(--text); }
.diagnosis { display: grid; gap: 10px; font-size: 14px; }
.recheck { border: 0; background: transparent; box-shadow: none; min-height: 32px; padding: 4px 6px; font-size: 12px; }
.recheck, .address small nexus-icon { color: var(--accent); }
.path { display: flex; gap: 8px; padding: 16px 15px 14px; }
.path > div { flex: 1; display: grid; justify-items: center; align-content: start; gap: 4px; min-width: 0; text-align: center; position: relative; }
.path > div + div::before { content: ''; position: absolute; top: 18px; right: calc(50% + 23px); width: calc(100% - 38px); border-top: 1px dashed var(--border-strong); }
.path b { margin-top: 4px; }
.path i { display: grid; place-items: center; width: 36px; height: 36px; border-radius: 50%; background: color-mix(in srgb,currentColor 10%,transparent); }
.path nexus-icon { width: 19px; height: 19px; }
.ok { color: var(--ok); }
.warn { color: var(--warning); }
.danger { color: var(--nx-color-danger); }
.result { border-width: 1px 0 0; border-radius: 0 0 9px 9px; }
@media (max-width: 820px) { button, summary, .recheck { min-height: 44px; } }
@container (max-width: 420px) {
  .address { padding: 14px; }
  .address strong { font-size: 15px; }
  .address > div { flex-basis: 176px; }
  .address button { width: 44px; padding: 0; }
  .address button span { display: none; }
  .path { padding-inline: 8px; font-size: 12px; }
}
@container (max-width: 310px) {
  .address { padding: 12px; }
  .address strong { font-size: 14px; }
  .path small { font-size: 11px; }
}
</style>
