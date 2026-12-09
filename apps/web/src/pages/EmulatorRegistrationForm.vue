<script setup lang="ts">
import { computed, ref } from 'vue';
import { errorMessage, locale, t } from '../app/locale';
import FormSelect from '../components/FormSelect';
import { markInvalidField, validateForm } from '../components/form-validation';
import { emulatorKey, emulatorVendors, type EmulatorInventory, type EmulatorVendor } from '../control/emulators';
import type { EmulatorCatalogGroup, EmulatorCatalogIdentification } from '../control/wire.generated';
import { summarizeEmulatorScan, type EmulatorScanOutcome, vendorName } from './emulator-presentation';

const props = defineProps<{
  formId: string;
  group?: EmulatorCatalogGroup;
  inventory?: EmulatorInventory;
  lastScan?: EmulatorScanOutcome;
  registered: ReadonlySet<string>;
  scanning: boolean;
  busy: boolean;
}>();
const emit = defineEmits<{
  scan: [vendor: EmulatorVendor];
  'vendor-change': [];
  register: [value: { vendor: EmulatorVendor; displayName: string; remark: string; identification: EmulatorCatalogIdentification }];
}>();
const vendor = ref<EmulatorVendor>(props.group?.vendor ?? 'adb');
const name = ref('');
const remark = ref('');
const endpoint = ref('');
const path = ref('');
const selected = ref('');
const form = ref<HTMLFormElement>();
const endpointField = ref<HTMLInputElement>();
const pathField = ref<HTMLInputElement>();
const candidates = computed(() => props.inventory?.find(group => group.vendor === vendor.value)?.instances
  .filter(instance => !props.registered.has(emulatorKey(instance.identification))) ?? []);
const selectedCandidate = computed(() => candidates.value.find(item => emulatorKey(item.identification) === selected.value));
const result = computed(() => props.lastScan?.vendor === vendor.value ? props.lastScan : undefined);
const scanTime = computed(() => result.value && new Intl.DateTimeFormat(locale.value, {
  hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23'
}).format(new Date(result.value.at)));
const summary = computed(() => result.value ?? (props.inventory && summarizeEmulatorScan(vendor.value, props.inventory, props.registered)));
const scanLabel = computed(() => {
  if (props.scanning) return t('正在扫描…');
  if (result.value?.failed) return t('扫描失败：');
  const status = summary.value;
  if (!status) return '';
  const message = !status.totalFound ? '未检测到本机 {vendor} 实例。' :
    !status.availableCount ? (result.value ? '检测到 {n} 个 {vendor} 实例，均已登记（暂无新增可登记实例）。' : '检测到 {n} 个 {vendor} 实例，均已登记。') :
    result.value ? '发现 {available} 个可登记新实例，已更新下拉列表。' : '已检测到 {n} 个 {vendor} 实例，其中 {available} 个可登记。';
  return (result.value ? t('扫描完成：') : '') + t(message).replace('{vendor}', () => vendorName(status.vendor))
    .replace('{n}', String(status.totalFound)).replace('{available}', String(status.availableCount));
});

function changeVendor(value: EmulatorVendor): void {
  if (vendor.value === value) return;
  vendor.value = value;
  selected.value = '';
  emit('vendor-change');
}

function choose(value: string): void {
  selected.value = value;
  if (!name.value.trim()) name.value = candidates.value.find(item => emulatorKey(item.identification) === value)?.displayName ?? '';
}
function genericIdentification(): EmulatorCatalogIdentification | undefined {
  const address = endpoint.value.trim();
  const parts = /^(\d{1,3}(?:\.\d{1,3}){3}|\[[0-9a-f:.]+\]):(\d{1,5})$/i.exec(address);
  const validAddress = !!parts && Number(parts[2]) >= 1 && Number(parts[2]) <= 65535 &&
    URL.canParse('http://' + address) && !props.registered.has(emulatorKey({ endpoint: address }));
  if (!validAddress && endpointField.value) markInvalidField(endpointField.value);
  const cleanPath = path.value.trim().replace(/\//g, '\\');
  const validPath = !cleanPath || /^[a-z]:\\[^\u0000-\u001f:*?"<>|]*$/i.test(cleanPath) &&
    !cleanPath.split('\\').some(segment => segment === '.' || segment === '..');
  if (!validPath && pathField.value) markInvalidField(pathField.value);
  if (!validAddress || !validPath) return;
  if (!cleanPath) return { endpoint: address };
  const adbPath = /\.exe$/i.test(cleanPath) ? cleanPath : cleanPath.replace(/\\+$/, '') + '\\adb.exe';
  return { endpoint: address, adbPath };
}
function submit(): void {
  if (props.busy || props.scanning) return;
  const identification = vendor.value === 'adb' ? genericIdentification() :
    selectedCandidate.value?.identification;
  if (validateForm(form.value) && identification) emit('register', {
    vendor: vendor.value, displayName: name.value.trim(), remark: remark.value.trim(), identification
  });
}
</script>

<template>
  <form :id="formId" ref="form" class="emulator-form" novalidate @submit.prevent="submit">
    <label>
      <span>{{ t(group ? '实例名称' : '模拟器名称') }} <em aria-hidden="true">*</em></span>
      <input v-model="name" required maxlength="512" :disabled="busy" />
    </label>
    <label>
      {{ t('备注') }}
      <textarea v-model="remark" rows="2" maxlength="4000" :disabled="busy" />
    </label>
    <section class="recognition-section">
      <h3>{{ t(group && vendor !== 'adb' ? '厂商实例识别' : '识别设置') }}</h3>
      <div class="recognition-grid" :class="{ 'manual-registration': !group }">
        <label v-if="!group">
          <span>{{ t('识别方式') }} <em aria-hidden="true">*</em></span>
          <FormSelect :value="vendor" :aria-label="t('识别方式')" :disabled="busy || scanning" required @update:model-value="changeVendor">
            <option v-for="type in emulatorVendors" :key="type" :value="type">{{ vendorName(type) }}</option>
          </FormSelect>
        </label>
        <label v-if="vendor === 'adb'">
          <span>{{ t('ADB 地址') }} <em aria-hidden="true">*</em></span>
          <input ref="endpointField" v-model="endpoint" required maxlength="64" placeholder="127.0.0.1:5555" :disabled="busy" />
        </label>
        <div v-else class="scan-row">
          <label>
            <span>{{ t('模拟器实例') }} <em aria-hidden="true">*</em></span>
            <FormSelect :value="selectedCandidate ? selected : ''" :aria-label="t('模拟器实例')"
              :placeholder="t('请选择要登记的厂商实例')" :disabled="busy || scanning" required @update:model-value="choose">
              <option v-for="item in candidates" :key="emulatorKey(item.identification)" :value="emulatorKey(item.identification)">
                {{ item.displayName }} · {{ item.port ? 'ADB ' + item.port : item.identification.endpoint }} · {{ t(item.status === 'online' ? '运行中' : item.status === 'stopped' ? '已停止' : '未检测') }}
              </option>
            </FormSelect>
          </label>
          <button type="button" :disabled="scanning || busy" :aria-busy="scanning" @click="emit('scan', vendor)">
            {{ t(scanning ? '正在扫描…' : '扫描厂商实例') }}
          </button>
        </div>
      </div>
      <div v-if="vendor !== 'adb'" role="status" aria-atomic="true">
        <div v-if="scanLabel" class="scan-feedback" :class="{ 'scan-failed': !scanning && result?.failed }">
          <time v-if="!scanning && scanTime" :datetime="result?.at">{{ scanTime }}</time>
          <span>{{ scanLabel }}<template v-if="!scanning && summary?.diagnostics.length"> {{ summary.diagnostics.map(errorMessage).join(' · ') }}</template></span>
        </div>
      </div>
      <label v-else>
        {{ t('ADB 程序或便携目录') }}
        <input ref="pathField" v-model="path" :aria-label="t('ADB 程序或便携目录')" :disabled="busy" />
        <small>{{ t('选填。目录中应包含 adb.exe。') }}</small>
      </label>
    </section>
  </form>
</template>

<style scoped>
.emulator-form, .recognition-section { display: grid; gap: var(--nx-form-group-gap); min-width: 0; }
label { display: grid; align-content: start; gap: var(--nx-form-label-gap); min-width: 0; color: var(--muted); font-size: 12px; font-weight: 600; }
em { color: var(--bad); font-style: normal; }
.recognition-section { border-top: 1px solid var(--border); padding-top: 18px; }
.recognition-section h3 { margin: 0; font-size: 15px; line-height: 1.35; }
.recognition-grid.manual-registration { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 16px; }
.scan-row { display: grid; grid-template-columns: minmax(0, 1fr) auto; align-items: end; gap: 8px; }
.scan-row button { white-space: nowrap; }
.scan-feedback {
  display: flex; align-items: baseline; gap: 8px; padding: 8px 10px;
  border: 1px solid var(--border); border-radius: var(--nx-radius-sm); background: var(--content-control);
  color: var(--muted); font-size: 12px;
}
.scan-feedback time { flex: none; font-variant-numeric: tabular-nums; }
.scan-feedback.scan-failed { color: var(--bad); }
small { color: var(--muted); margin: 0; }
@media (max-width: 650px) {
  .recognition-grid.manual-registration { grid-template-columns: minmax(0, 1fr); gap: var(--nx-form-group-gap); }
}
</style>
