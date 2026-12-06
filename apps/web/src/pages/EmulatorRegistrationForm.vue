<script setup lang="ts">
import { computed, ref } from 'vue';
import { t } from '../app/locale';
import { emulatorKey, emulatorVendors, type EmulatorInventory, type EmulatorVendor } from '../control/emulators';
import type { EmulatorCatalogGroup, EmulatorCatalogIdentification } from '../control/wire.generated';
import { vendorName } from './emulator-presentation';

const props = defineProps<{
  formId: string;
  group?: EmulatorCatalogGroup;
  inventory?: EmulatorInventory;
  registered: ReadonlySet<string>;
  scanning: boolean;
  busy: boolean;
}>();
const emit = defineEmits<{
  scan: [];
  register: [value: { vendor: EmulatorVendor; displayName: string; remark: string; identification: EmulatorCatalogIdentification }];
}>();
const vendor = ref<EmulatorVendor>(props.group?.vendor ?? 'adb');
const name = ref('');
const remark = ref('');
const endpoint = ref('');
const path = ref('');
const selected = ref('');
const validationError = ref('');
const candidates = computed(() => props.inventory?.find(group => group.vendor === vendor.value)?.instances
  .filter(instance => !props.registered.has(emulatorKey(instance.identification))) ?? []);

function choose(value: string): void {
  selected.value = value;
  if (!name.value.trim()) name.value = candidates.value.find(item => emulatorKey(item.identification) === value)?.displayName ?? '';
}
function genericIdentification(): EmulatorCatalogIdentification | undefined {
  const address = endpoint.value.trim();
  const parts = /^(\d{1,3}(?:\.\d{1,3}){3}|\[[0-9a-f:.]+\]):(\d{1,5})$/i.exec(address);
  if (!parts || Number(parts[2]) < 1 || Number(parts[2]) > 65535 || !URL.canParse('http://' + address)) {
    validationError.value = '请输入有效的 IP 地址和端口，例如 127.0.0.1:5555。';
    return;
  }
  const cleanPath = path.value.trim().replace(/\//g, '\\');
  if (!cleanPath) return { endpoint: address };
  if (!/^[a-z]:\\[^:*?"<>|]*$/i.test(cleanPath)) {
    validationError.value = '请输入 Host 上的完整 ADB 程序或目录路径。';
    return;
  }
  const adbPath = /\.exe$/i.test(cleanPath) ? cleanPath : cleanPath.replace(/\\+$/, '') + '\\adb.exe';
  return { endpoint: address, adbPath };
}
function submit(): void {
  if (props.busy || !name.value.trim()) return;
  validationError.value = '';
  const identification = vendor.value === 'adb' ? genericIdentification() :
    candidates.value.find(item => emulatorKey(item.identification) === selected.value)?.identification;
  if (identification) emit('register', {
    vendor: vendor.value, displayName: name.value.trim(), remark: remark.value.trim(), identification
  });
}
</script>

<template>
  <form :id="formId" class="emulator-form" @submit.prevent="submit">
    <label v-if="!group">
      {{ t('识别方式') }}
      <select v-model="vendor" :disabled="busy" @change="selected = ''; validationError = ''">
        <option v-for="type in emulatorVendors" :key="type" :value="type">{{ vendorName(type) }}</option>
      </select>
    </label>
    <template v-if="vendor !== 'adb'">
      <label>
        {{ t('模拟器实例') }}
        <select :value="selected" :disabled="busy || scanning || !candidates.length" required
          @change="choose(($event.target as HTMLSelectElement).value)">
          <option value="" disabled>{{ t('请选择要登记的厂商实例') }}</option>
          <option v-for="item in candidates" :key="emulatorKey(item.identification)" :value="emulatorKey(item.identification)">
            {{ item.displayName }} · {{ item.identification.installPath }} · {{ item.identification.nativeSelector }}
          </option>
        </select>
      </label>
      <button type="button" :disabled="scanning || busy" @click="emit('scan')">
        {{ t(scanning ? '正在发现模拟器…' : '扫描厂商实例') }}
      </button>
      <p v-if="inventory && !candidates.length">{{ t('没有可登记的厂商实例。') }}</p>
    </template>
    <label>
      {{ t(group ? '实例名称' : '模拟器名称') }}
      <input v-model="name" required maxlength="512" :disabled="busy" />
    </label>
    <label>
      {{ t('备注') }}
      <textarea v-model="remark" rows="2" maxlength="4000" :disabled="busy" />
    </label>
    <fieldset v-if="vendor === 'adb'">
      <legend>{{ t('通用模拟器识别设置') }}</legend>
      <label>
        {{ t('ADB 地址') }}
        <input v-model="endpoint" required maxlength="64" placeholder="127.0.0.1:5555" :disabled="busy" />
      </label>
      <label>
        {{ t('ADB 程序或便携目录') }}
        <input v-model="path" :disabled="busy" />
        <small>{{ t('选填。目录中应包含 adb.exe。') }}</small>
      </label>
    </fieldset>
    <p v-if="validationError" role="alert" class="validation-error">{{ t(validationError) }}</p>
  </form>
</template>

<style scoped>
.emulator-form, fieldset, label { display: grid; gap: 10px; min-width: 0; }
.emulator-form { gap: 14px; }
.emulator-form > button { justify-self: start; }
fieldset { border: 1px solid var(--border); border-radius: var(--nx-radius-sm); padding: 12px; }
small, p { color: var(--muted); margin: 0; }
.validation-error { color: var(--bad); }
</style>
