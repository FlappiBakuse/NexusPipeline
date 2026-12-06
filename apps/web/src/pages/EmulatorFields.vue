<script setup lang="ts">
import { computed } from 'vue';
import type { AutomationBundle } from '../control/wire.generated';
import type { AutomationStore } from '../app/store';
import { t } from '../app/locale';
import FormSelect from '../components/FormSelect';
import { emulatorKey } from '../control/emulators';
import { emulatorObservations, emulatorScope, instancePresentation, vendorName } from './emulator-presentation';

type Script = AutomationBundle['scripts'][number];
const props = defineProps<{ modelValue: Script; store: AutomationStore }>();
const emit = defineEmits<{ 'update:modelValue': [value: Script] }>();
const observations = emulatorObservations(props.store);
const options = computed(() => {
  const { state } = props.store;
  const bundle = state.automation?.bundle;
  if (!bundle) return [];
  const scope = emulatorScope(props.store);
  const items = observations.value.scope === scope ? observations.value.items : undefined;
  const byGroup = new Map<string, { id: string; order: number; label: string }[]>();
  for (const instance of bundle.emulatorInstances) {
    const observed = items?.get(emulatorKey(instance.identification));
    const { label, port } = instancePresentation(instance,
      observed?.identification.generation === instance.identification.generation ? observed : undefined);
    const entry = { id: instance.id, order: instance.order, label: [instance.displayName, port, label].join(' · ') };
    const group = byGroup.get(instance.groupId);
    if (group) group.push(entry);
    else byGroup.set(instance.groupId, [entry]);
  }
  return [...bundle.emulatorGroups].sort((a, b) => a.order - b.order).flatMap(group => {
    const vendor = vendorName(group.vendor);
    const label = vendor === group.displayName ? vendor : `${vendor} · ${group.displayName}`;
    return (byGroup.get(group.id) ?? []).sort((a, b) => a.order - b.order).map(instance =>
      ({ id: instance.id, label: `${label} · ${instance.label}` }));
  });
});

function select(emulatorInstanceId: string): void {
  const target = props.modelValue.target;
  if (target?.android) emit('update:modelValue', { ...props.modelValue,
    target: { ...target, android: { ...target.android, emulatorInstanceId } } });
}
</script>

<template>
  <label>
    <span class="field-help-caption">{{ t('模拟器实例') }} <em aria-hidden="true">*</em></span>
    <FormSelect name="emulatorInstanceId" required :aria-label="t('模拟器实例')"
      data-draft-field="EmulatorFields/modelValue.target?.android?.emulatorInstanceId"
      :placeholder="t(options.length ? '请选择已登记的实例' : '请先在模拟器管理中登记实例')"
      :value="modelValue.target?.android?.emulatorInstanceId || ''"
      @update:model-value="select">
      <option v-for="instance in options" :key="instance.id" :value="instance.id">{{ instance.label }}</option>
    </FormSelect>
  </label>
</template>

<style scoped>
label { display: grid; align-content: start; gap: var(--nx-form-label-gap); min-width: 0; color: var(--muted); font-size: 12px; font-weight: 600; }
em { color: var(--bad); font-style: normal; }
</style>
