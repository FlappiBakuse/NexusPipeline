<script setup lang="ts">
import { clearInvalidField, fieldHelp as vHelp, markInvalidField, reportInvalidField } from '../components/form-validation';
import { createIdentity } from '../control/identity';
import { computed, nextTick, ref } from 'vue';
import type { ScheduleChangeDetail } from '@nexuspipeline/extension-sdk';
import type { AutomationBundle } from '../control/wire.generated';
import type { AutomationStore } from '../app/store';
import { t } from '../app/locale';
import { useEditorNotifications } from './notification-types';
import QueueTasks from './QueueTasks.vue';
import { mixedQueueTask } from './automation-editor';

type Queue = AutomationBundle['queues'][number];
type Schedule = AutomationBundle['schedules'][number];
const props = defineProps<{
  modelValue: Queue;
  schedules: readonly Schedule[];
  bundle: AutomationBundle;
  store: AutomationStore;
}>();
const emit = defineEmits<{
  'update:modelValue': [value: Queue];
  'update:schedules': [value: readonly Schedule[]];
  discardNewItem: [id: string];
}>();
const expanded = ref(new Set(props.schedules.filter(item => !props.bundle.schedules.some(saved => saved.id === item.id)).map(item => item.id)));
const fields = ref<HTMLElement>();
const mode = computed(() =>
  props.modelValue.runOnStartup
    ? 'startup'
    : (props.modelValue.scheduleEnabled ?? props.schedules.some((item) => item.enabled))
      ? 'schedule'
      : 'none'
);
const notifications = useEditorNotifications(props.store, props.store.report);
function update<K extends keyof Queue>(key: K, value: Queue[K]): void {
  emit('update:modelValue', { ...props.modelValue, [key]: value });
}
function setMode(value: string): void {
  emit('update:modelValue', {
    ...props.modelValue,
    runOnStartup: value === 'startup',
    scheduleEnabled: value === 'schedule'
  });
}
function setSchedule(id: string, changes: Partial<Schedule>): void {
  emit(
    'update:schedules',
    props.schedules.map((item) => (item.id === id ? { ...item, ...changes } : item))
  );
}
function addSchedule(): void {
  const id = createIdentity();
  expanded.value = new Set([...expanded.value, id]);
  emit('update:schedules', [
    ...props.schedules,
    {
      id,
      queueId: props.modelValue.id,
      enabled: true,
      weekdays: [1, 2, 3, 4, 5],
      localMinute: 330,
      timeZoneId: Intl.DateTimeFormat().resolvedOptions().timeZone,
      missedPolicy: 'skip',
      order: props.schedules.length
    }
  ]);
}
function removeSchedule(id: string): void {
  emit('update:schedules', props.schedules.filter(item => item.id !== id));
  if (!props.bundle.schedules.some(item => item.id === id)) emit('discardNewItem', id);
}
function toggle(id: string, open: boolean): void {
  const next = new Set(expanded.value);
  if (open) next.add(id);
  else next.delete(id);
  expanded.value = next;
}
function time(value: number): string {
  return String(Math.floor(value / 60)).padStart(2, '0') + ':' + String(value % 60).padStart(2, '0');
}
function changeSchedule(id: string, value: ScheduleChangeDetail): void {
  if (value.weekdays.length) fields.value?.querySelector(
    'nexus-schedule-card[data-draft-item="' + CSS.escape(id) + '"] .schedule-days')?.removeAttribute('aria-invalid');
  const [hour, minute] = value.time.split(':').map(Number);
  setSchedule(id, { weekdays: value.weekdays, localMinute: hour! * 60 + minute!, enabled: value.enabled });
}
function changeTasks(value: Queue): void {
  fields.value?.querySelectorAll<HTMLElement>('[data-queue-script][aria-invalid="true"]').forEach(clearInvalidField);
  emit('update:modelValue', value);
}
async function validate(): Promise<boolean> {
  const schedule = props.schedules.find(item => !item.weekdays.length);
  if (schedule) {
    toggle(schedule.id, true);
    await nextTick();
    const days = fields.value?.querySelector<HTMLElement>(
      'nexus-schedule-card[data-draft-item="' + CSS.escape(schedule.id) + '"] .schedule-days');
    days?.setAttribute('aria-invalid', 'true');
    const day = days?.querySelector('button');
    if (day) reportInvalidField(day);
    return false;
  }
  const conflict = mixedQueueTask(props.modelValue.scriptIds, props.bundle.scripts);
  if (conflict < 0) return true;
  const input = fields.value?.querySelectorAll<HTMLElement>('[data-queue-script]')[conflict];
  if (input) {
    markInvalidField(input);
    reportInvalidField(input);
  }
  return false;
}
defineExpose({ validate });
</script>

<template>
  <div ref="fields" class="queue-fields">
    <label class="required">
      <span>
        {{ t('队列名称') }}
        <em>*</em>
      </span>
      <nexus-text-input
        data-draft-field="QueueFields/modelValue.name"
        :aria-label="t('队列名称')"
        aria-required="true"
        :value.prop="modelValue.name"
        :max-length.prop.camel="120"
        @nexus-change="update('name', $event.detail.value)"
      />
    </label>
    <div class="columns">
      <label>
        {{ t('自动运行方式') }}
        <FormSelect
        data-draft-field="QueueFields/mode" :value="mode" @change="setMode(($event.target as HTMLSelectElement).value)">
          <option value="none">{{ t('不运行') }}</option>
          <option value="schedule">{{ t('定时运行') }}</option>
          <option value="startup">{{ t('启动时运行') }}</option>
        </FormSelect>
      </label>
      <label>
        {{ t('运行完成操作') }}
        <FormSelect
        data-draft-field="QueueFields/modelValue.completionAction"
          :value="modelValue.completionAction"
          @change="
            update(
              'completionAction',
              ($event.target as HTMLSelectElement).value as Queue['completionAction']
            )
          "
        >
          <option value="none">{{ t('无操作') }}</option>
          <option value="shutdown">{{ t('关机') }}</option>
          <option value="hibernate">{{ t('休眠') }}</option>
          <option value="restart">{{ t('重启') }}</option>
          <option value="exit">{{ t('退出程序') }}</option>
        </FormSelect>
      </label>
    </div>
    <nexus-switch-setting
        data-draft-field="QueueFields/modelValue.notifyEnabled"
      class="notification-setting"
      data-surface="raised"
      :title="t('队列通知')"
      :description="t('开启后仅发送队列汇总，不再发送队列内用户通知；未选择通知任务时不发送。')"
      :value.prop="modelValue.notifyEnabled"
      @nexus-change="update('notifyEnabled', $event.detail.value)"
    />
    <label>
      {{ t('通知任务') }}
      <nexus-select
        data-draft-field="QueueFields/modelValue.notificationTaskIds"
        :aria-label="t('通知任务')"
        :multiple.prop="true"
        :value.prop="modelValue.notificationTaskIds"
        :options.prop="notifications?.map((item) => ({ id: item.id, label: item.name })) || []"
        :placeholder="t('不发送通知')"
        @nexus-change="update('notificationTaskIds', $event.detail.value)"
      />
    </label>
    <section class="queue-section">
      <header>
        <h3 tabindex="0" v-help="t('默认收起；展开后编辑周期与执行时间，拖拽左侧把手排序')">{{ t('定时列表') }}</h3>
      </header>
      <nexus-sortable-list
        :ids.prop="schedules.map((item) => item.id)"
        @nexus-reorder="
          emit(
            'update:schedules',
            $event.detail.ids.map((id: string, order: number) => ({
              ...schedules.find((item) => item.id === id)!,
              order
            }))
          )
        "
      >
        <nexus-schedule-card
          v-for="(item, index) in schedules"
          :key="item.id"
          class="schedule-item"
          :item-id="item.id"
          :data-draft-item="item.id"
          :index.prop="index + 1"
          :expanded.prop="expanded.has(item.id)"
          :weekdays.prop="item.weekdays"
          :time="time(item.localMinute)"
          :enabled.prop="item.enabled"
          @nexus-toggle="toggle(item.id, $event.detail.expanded)"
          @nexus-schedule-change="changeSchedule(item.id, $event.detail)"
          @nexus-action="$event.detail.actionId === 'remove' && removeSchedule(item.id)"
        />
      </nexus-sortable-list>
      <button type="button" @click="addSchedule">+ {{ t('添加定时') }}</button>
    </section>
    <QueueTasks
      :model-value="modelValue"
      :scripts="bundle.scripts"
      :users="bundle.users"
      :bindings="bundle.bindings"
      @update:model-value="changeTasks"
    />
  </div>
</template>

<style scoped>
.queue-fields {
  display: grid;
  gap: var(--nx-form-group-gap);
}
label {
  display: grid;
  gap: var(--nx-form-label-gap);
  color: var(--muted);
  font-size: 12px;
  font-weight: 600;
}
.required::first-line {
  color: var(--muted);
}
em {
  color: var(--bad);
  font-style: normal;
}
.columns {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: var(--nx-form-group-gap);
}
.notification-setting {
  padding: 12px 16px;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  box-shadow: var(--nx-surface-shadow);
}
.queue-section {
  border-top: 1px solid var(--border);
  padding-top: 20px;
}
header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-bottom: 20px;
}
h3 {
  font-size: 15px;
  line-height: 1.35;
  margin: 0;
}
.queue-section > button {
  color: var(--muted);
}
@media (max-width: 600px) {
  .columns { grid-template-columns: minmax(0, 1fr); }
  header { flex-wrap: wrap; }
}
</style>
