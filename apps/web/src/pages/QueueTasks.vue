<script setup lang="ts">
import { fieldHelp as vHelp } from '../components/form-validation';
import { createIdentity } from '../control/identity';
import { computed, ref, watch } from 'vue';
import type { Option } from '@nexuspipeline/extension-sdk';
import type { AutomationBundle } from '../control/wire.generated';
import { t } from '../app/locale';

type Queue = AutomationBundle['queues'][number];
const props = defineProps<{
  modelValue: Queue;
  scripts: AutomationBundle['scripts'];
  users: AutomationBundle['users'];
  bindings: AutomationBundle['bindings'];
}>();
const emit = defineEmits<{ 'update:modelValue': [value: Queue] }>();
const allAccounts = 'all-accounts';
const task = (scriptId: string) => ({ id: createIdentity(), scriptId, accountId: '' });
const rows = ref(props.modelValue.scriptIds.map(task));
const scriptOptions = computed(() => props.scripts.map(script => ({ id: script.id, label: script.name })));
const scriptsById = computed(() => new Map(scriptOptions.value.map(option => [option.id, option])));
const hasAccountFilter = computed(() => props.users.length >= 2);
const accounts = computed(() => {
  const ordered = [...props.users].sort((a, b) => a.order - b.order || a.id.localeCompare(b.id));
  return new Map(ordered.map(user => [user.id, { id: user.id, label: user.name }]));
});
const accountOptions = computed(() => [{ id: allAccounts, label: t('全部账号') }, ...accounts.value.values()]);
const optionsByAccount = computed(() => {
  const usersByScript = new Map<string, string[]>();
  for (const { scriptId, userId } of props.bindings) {
    const users = usersByScript.get(scriptId);
    if (users) users.push(userId);
    else usersByScript.set(scriptId, [userId]);
  }
  const options = new Map<string, Option[]>();
  for (const script of scriptOptions.value) {
    for (const userId of usersByScript.get(script.id) ?? []) {
      const matches = options.get(userId);
      if (matches) matches.push(script);
      else options.set(userId, [script]);
    }
  }
  return options;
});
const emptyOptions: readonly Option[] = [];
const optionsFor = (accountId: string) => accountId ? optionsByAccount.value.get(accountId) ?? emptyOptions : scriptOptions.value;
const taskRows = computed(() => rows.value.map(row => {
  const options = optionsFor(row.accountId);
  const retained = row.accountId && row.scriptId && !options.some(option => option.id === row.scriptId)
    ? scriptsById.value.get(row.scriptId)?.label : undefined;
  return { row, options, retained, descriptionId: 'queue-task-' + row.id + '-retained' };
}));

watch(accounts, (available) => {
  for (const row of rows.value)
    if (row.accountId && (!hasAccountFilter.value || !available.has(row.accountId))) row.accountId = '';
});

watch(
  () => props.modelValue.scriptIds,
  (ids) => {
    if (ids.length === rows.value.length && ids.every((id, index) => id === rows.value[index]?.scriptId))
      return;
    const previous = new Map<string, typeof rows.value>();
    for (let index = rows.value.length - 1; index >= 0; index--) {
      const row = rows.value[index]!;
      const matching = previous.get(row.scriptId);
      if (matching) matching.push(row);
      else previous.set(row.scriptId, [row]);
    }
    rows.value = ids.map(scriptId => previous.get(scriptId)?.pop() ?? task(scriptId));
  }
);

function publish(): void {
  const scriptIds = rows.value.map((row) => row.scriptId);
  const positions = new Map<string, number>();
  scriptIds.forEach((id, index) => { if (!positions.has(id)) positions.set(id, index); });
  const dependencies = props.modelValue.successDependencies
    ?.filter((item) => positions.has(item.scriptId))
    .map((item) => ({
      ...item,
      requiredScriptIds: item.requiredScriptIds.filter(
        (id) => (positions.get(id) ?? Infinity) < positions.get(item.scriptId)!
      )
    }));
  emit('update:modelValue', {
    ...props.modelValue,
    scriptIds,
    ...(dependencies ? { successDependencies: dependencies } : {})
  });
}

function add(): void {
  rows.value.push(task(''));
  publish();
}

function choose(id: string, scriptId: string): void {
  const row = rows.value.find((item) => item.id === id);
  if (!row || row.scriptId === scriptId || !optionsFor(row.accountId).some(option => option.id === scriptId)) return;
  row.scriptId = scriptId;
  publish();
}

function remove(id: string): void {
  rows.value = rows.value.filter((item) => item.id !== id);
  publish();
}

function reorder(ids: string[]): void {
  if (ids.length !== rows.value.length || new Set(ids).size !== ids.length) return;
  const indexed = new Map(rows.value.map(row => [row.id, row]));
  const next = ids.map(id => indexed.get(id));
  if (next.some((row) => !row)) return;
  rows.value = next as typeof rows.value;
  publish();
}
</script>

<template>
  <section class="queue-section">
    <header>
      <h3 tabindex="0" v-help="t('按顺序先后执行，拖拽左侧把手排序；长时运行与标准运行不能混合编排')">{{ t('任务列表') }}</h3>
    </header>
    <nexus-sortable-list :ids.prop="rows.map((row) => row.id)" @nexus-reorder="reorder($event.detail.ids)">
      <div v-for="({ row, options, retained, descriptionId }, index) in taskRows" :key="row.id" :data-item-id="row.id" class="task-row">
        <nexus-drag-handle :item-id="row.id" :label="t('调整任务顺序')" />
        <div class="task-selects" :class="{ 'with-account': hasAccountFilter }">
          <nexus-select
            v-if="hasAccountFilter"
            data-draft-ignore
            :aria-label="t('任务') + ' ' + (index + 1) + ' ' + t('账号筛选')"
            :value.prop="row.accountId || allAccounts"
            :options.prop="accountOptions"
            @nexus-change="row.accountId = $event.detail.value === allAccounts ? '' : $event.detail.value"
          />
          <nexus-select
            data-draft-field="QueueTasks/row.scriptId"
            data-queue-script
            :aria-label="t('任务') + ' ' + (index + 1) + ' ' + t('脚本实例')"
            :aria-describedby="retained ? descriptionId : undefined"
            aria-required="true"
            :value.prop="row.scriptId"
            :placeholder="t(row.accountId && !options.length ? '该账号未绑定脚本实例' : '请选择脚本实例')"
            :options.prop="options"
            @nexus-change="choose(row.id, $event.detail.value)"
          />
        </div>
        <div class="entity-card-actions">
          <nexus-icon-button icon="trash" class="danger-action" :label="t('删除任务')" @click="remove(row.id)" />
        </div>
        <p v-show="retained" :id="descriptionId" class="task-retained">
          {{ retained ? t('当前任务仍是「{name}」。选定新实例后替换。').replace('{name}', retained) : '' }}
        </p>
      </div>
    </nexus-sortable-list>
    <button type="button" class="add-task" :disabled="rows.length >= 4096" @click="add">
      + {{ t('添加任务') }}
    </button>
  </section>
</template>

<style scoped>
.queue-section {
  border-top: 1px solid var(--border);
  padding-top: 20px;
  container: queue-tasks / inline-size;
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
.task-row {
  display: grid;
  grid-template-columns: auto minmax(0, 1fr) auto;
  align-items: start;
  gap: var(--nx-space-2);
  padding-block: 14px;
}
.task-row + .task-row {
  border-top: 1px solid var(--border);
}
nexus-drag-handle {
  display: grid;
  place-items: center;
  min-block-size: var(--nx-control-height);
}
.task-selects {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: var(--nx-space-2);
  min-inline-size: 0;
}
.task-selects.with-account {
  grid-template-columns: minmax(0, 1fr) minmax(0, 2fr);
}
.task-retained {
  grid-column: 2;
  margin: 0;
  color: var(--muted);
  font-size: 12px;
  overflow-wrap: anywhere;
}
.add-task {
  margin-top: 12px;
  color: var(--muted);
}
@media (max-width: 600px) {
  nexus-drag-handle { min-block-size: 44px; }
  header {
    align-items: start;
    flex-direction: column;
    gap: 4px;
  }
}
@container queue-tasks (inline-size < 420px) {
  .task-selects.with-account { grid-template-columns: minmax(0, 1fr); }
}
</style>
