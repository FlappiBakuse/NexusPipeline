<script setup lang="ts">
import { computed, nextTick, ref, watch, onBeforeUnmount, onMounted } from 'vue';
import type { RecordsStore } from '../app/store';
import { recordPage } from '../control/models';
import type { RecordPage, RecordRow } from '../control/models';
import { objectValue, arrayValue } from '../control/client';
import HistoryDetail from './HistoryDetail.vue';
import ModalTransition from '../components/ModalTransition.vue';
import { locale, registerMessages, t } from '../app/locale';
import './history-messages';
import type { DateRange } from '@nexuspipeline/extension-sdk';
import { HistoryPageCache } from './history-page-cache';
import HistoryIndex from './HistoryIndex.vue';
import { historyDate, outcomeName, localDate, timeRange } from './history-format';
import HistoryRecords from './HistoryRecords.vue';
import { HistoryLink } from './history-link';
const props = defineProps<{ store: RecordsStore; visible: boolean }>();
const page = ref<RecordPage>();
registerMessages({
  暂无运行记录: 'No run history yet',
  '任务结束后，日志、结果和截图会归档到这里。': 'Logs, results and screenshots appear here after a run finishes.',
  前往运行中心: 'Open run center'
});
const pageNumber = ref(1);
const records = new HistoryPageCache();
const user = ref('');
const business = ref('');
const lifecycle = ref('');
const selectedStatus = computed({
  get: () => lifecycle.value === 'cancelled' ? 'cancelled' : business.value,
  set: (value: string) => {
    lifecycle.value = value === 'cancelled' ? 'cancelled' : '';
    business.value = value === 'cancelled' ? '' : value;
  }
});
const from = ref('');
const until = ref('');
const descriptionTarget = ref<HTMLElement | null>(null);
onMounted(() => { descriptionTarget.value = document.getElementById('page-description-override'); });
const dateDescription = computed(() => [from.value, until.value]
  .map(historyDate)
  .join(locale.value === 'zh-CN' ? ' 至 ' : ' to '));
const loading = ref(false);
const summary = ref<Record<string, unknown>>();
const chosenDate = ref('');
const chosenUser = ref('');
const selectedTotal = ref<number | null>(null);
const summaryBusy = ref(false);
const summaryError = ref('');
const recordError = ref('');
const today = new Date();
until.value = localDate(today);
from.value = localDate(new Date(today.getFullYear(), today.getMonth(), today.getDate() - 29));
const noRecords = ref(false);
const dateRange = computed<DateRange>(() => ({ from: from.value || null, to: until.value || null }));
function applyRange(event: CustomEvent<{ value: DateRange }>): void {
  const { from: start, to: end } = event.detail.value;
  if (!start || !end) return;
  from.value = start;
  until.value = end;
}
let owner: AbortController | undefined;
let summaryOwner: AbortController | undefined;
const users = computed(() => props.store.state.automation?.bundle.users || []);
const days = computed(() => arrayValue(summary.value?.days || [], objectValue));
const selectedName = computed(() =>
  chosenUser.value === 'null'
    ? '脚本组'
    : users.value.find((item) => item.id === (chosenUser.value || user.value))?.name ||
      chosenUser.value ||
      user.value ||
      '全部账号'
);
function summaryQuery(start: string, end: string): string {
  const range = timeRange(start, end);
  const query = new URLSearchParams({
    endedFromInclusive: range.from,
    endedUntilExclusive: range.until,
    offsetMinutes: String(-new Date().getTimezoneOffset())
  });
  if (business.value) query.set('business', business.value);
  if (lifecycle.value) query.set('lifecycle', lifecycle.value);
  if (user.value) query.set('userId', user.value);
  return '/control/v1/records/summary/days?' + query;
}
async function loadSummary(): Promise<void> {
  summaryOwner?.abort();
  selectedTotal.value = null;
  if (!props.visible || !from.value || !until.value) return;
  const controller = new AbortController();
  summaryOwner = controller;
  summaryBusy.value = true;
  summaryError.value = '';
  try {
    if (from.value > until.value || (Date.parse(until.value) - Date.parse(from.value)) / 86400000 > 365)
      throw Error('日期范围须在 366 天内');
    const result = await props.store.client.read(
      summaryQuery(from.value, until.value),
      objectValue,
      controller.signal
    );
    controller.signal.throwIfAborted();
    // A quiet month must not hide access to older records.
    const unfiltered = !business.value && !lifecycle.value && !user.value;
    const empty = unfiltered && !arrayValue(result.days, objectValue).length;
    const anyRecord = empty
      ? await props.store.client.read('/control/v1/records?limit=1', recordPage, controller.signal)
      : undefined;
    controller.signal.throwIfAborted();
    noRecords.value = !!anyRecord && !anyRecord.items.length;
    summary.value = result;
    if (
      !selected.value &&
      (!chosenDate.value ||
        !arrayValue(result.days, objectValue).some((item) => item.date === chosenDate.value))
    )
      chosenDate.value = String(arrayValue(result.days, objectValue)[0]?.date || '');
  } catch (error) {
    if (!controller.signal.aborted)
      summaryError.value = error instanceof Error ? error.message : String(error);
  } finally {
    if (summaryOwner === controller) summaryBusy.value = false;
  }
}
async function load(target: number, reset: boolean): Promise<void> {
  owner?.abort();
  if (!props.visible || !chosenUser.value) {
    page.value = undefined;
    return;
  }
  const controller = new AbortController();
  owner = controller;
  loading.value = true;
  recordError.value = '';
  const query = new URLSearchParams({ limit: '50' });
  if (chosenUser.value === 'null') query.set('scope', 'groups');
  if (chosenUser.value && chosenUser.value !== 'null') query.set('userId', chosenUser.value);
  else if (user.value && chosenUser.value !== 'null') query.set('userId', user.value);
  if (business.value) query.set('business', business.value);
  if (lifecycle.value) query.set('lifecycle', lifecycle.value);
  const range = timeRange(chosenDate.value || from.value, chosenDate.value || until.value);
  query.set('endedFromInclusive', range.from);
  query.set('endedUntilExclusive', range.until);
  try {
    const fetchPage = (cursor: RecordPage['next'], limit: number) => {
      const requested = new URLSearchParams(query);
      if (cursor) {
        requested.set('afterEndedAt', cursor.endedAt);
        requested.set('afterRunId', cursor.runId);
      }
      requested.set('limit', String(limit));
      return props.store.client.read('/control/v1/records?' + requested, recordPage, controller.signal);
    };
    const result = await records.read(
      target,
      (cursor) => fetchPage(cursor, 50),
      controller.signal,
      reset,
      JSON.stringify([query.toString(), props.store.state.capabilities?.instanceId,
        props.store.state.capabilities?.hostVersion, props.store.state.capabilities?.capabilities])
    );
    controller.signal.throwIfAborted();
    page.value = result.data;
    pageNumber.value = result.number;
  } catch (error) {
    if (!controller.signal.aborted) {
      recordError.value = error instanceof Error ? error.message : String(error);
    }
  } finally {
    if (owner === controller) loading.value = false;
  }
}
function updateTotal(date: string, id: string, total: number | null): void {
  if (props.visible && date === chosenDate.value && id === chosenUser.value) selectedTotal.value = total;
}
function chooseUser(date: string, id: string, total: number | null): void {
  chosenDate.value = date;
  chosenUser.value = id;
  updateTotal(date, id, total);
  clearSelection();
  void load(1, true);
}
const historyLeft = ref<HTMLElement>();
async function backToDates(): Promise<void> {
  const source = historyLeft.value?.querySelector<HTMLElement>('.history-user[aria-pressed="true"]');
  chosenUser.value = '';
  selectedTotal.value = null;
  page.value = undefined;
  clearSelection();
  await nextTick();
  source?.focus({ preventScroll: true });
}
const link = new HistoryLink(
  props.store,
  () => props.visible,
  async (row) => {
    chosenDate.value = localDate(new Date(String(row.endedAt)));
    chosenUser.value = String(row.userId || 'null');
    selectedTotal.value = null;
    await load(1, true);
  },
  () => summaryOwner?.abort()
);
const { selected, detailOpen, attemptId, deepLinkError } = link;
const select = (row: RecordRow) => link.select(row, '', false);
const clearSelection = () => link.clear();
const chooseAttempt = (id: string) => link.chooseAttempt(id);
async function refreshPage(): Promise<void> {
  await loadSummary();
  await load(1, true);
}
watch(() => props.store.state.preparationRevision, () => {
  if (props.visible) void refreshPage();
});
watch([user, business, lifecycle, from, until], () => {
  chosenDate.value = '';
  chosenUser.value = '';
  selectedTotal.value = null;
  clearSelection();
  void refreshPage();
});
watch(
  () => props.visible,
  (visible) => {
    if (visible)
      void (async () => {
        await loadSummary();
        await load(pageNumber.value, false);
        await link.restore();
      })();
    else {
      owner?.abort();
      link.abort();
      summaryOwner?.abort();
    }
  },
  { immediate: true }
);
onBeforeUnmount(() => {
  owner?.abort();
  link.abort();
  summaryOwner?.abort();
  link.dispose();
});
</script>
<template>
  <PageActions v-if="chosenUser" :visible="visible" :back-label="t('返回用户列表')" @back="backToDates" />
  <Teleport :to="descriptionTarget || 'body'" :disabled="!descriptionTarget">
    <span v-if="visible && !noRecords">{{ dateDescription }}</span>
  </Teleport>
  <nexus-empty-state v-if="noRecords && !summaryError && !selected" class="page-empty"
    :title="t('暂无运行记录')" :description="t('任务结束后，日志、结果和截图会归档到这里。')">
    <nexus-icon slot="icon" name="history" />
    <a slot="actions" class="history-start" href="#/dispatch">{{ t('前往运行中心') }} ↗</a>
  </nexus-empty-state>
  <div v-else class="history-layout" :data-selected="!!chosenUser">
    <div ref="historyLeft" class="history-left">
      <div class="history-filters">
        <nexus-date-range-picker
          :aria-label="t('日期范围')"
          :value.prop="dateRange"
          :max.prop="localDate(new Date())"
          @nexus-change="applyRange"
        />
        <FormSelect v-model="selectedStatus" :aria-label="t('全部状态')">
          <option value="">{{ t('全部状态') }}</option>
          <option
            v-for="item in ['succeeded', 'failed', 'partial', 'cancelled', 'notApplicable']"
            :key="item"
            :value="item"
          >
            {{ outcomeName(item) }}
          </option>
        </FormSelect>
      </div>
      <HistoryIndex
        :store="store"
        :days="days"
        :visible="visible"
        :selected-date="chosenDate"
        :selected-user="chosenUser"
        :business="business"
        :lifecycle="lifecycle"
        :loading="summaryBusy"
        :error="summaryError"
        @select="chooseUser"
        @count="updateTotal"
        @retry="loadSummary"
      />
    </div>
    <HistoryRecords
      :store="store"
      :visible="visible"
      :page="page"
      :page-number="pageNumber"
      :total="selectedTotal"
      :user-selected="!!chosenUser"
      :selected-name="selectedName"
      :loading="loading"
      :error="recordError"
      :link-error="deepLinkError"
      @retry="load(pageNumber, false)"
      @select="select"
      @page="load($event, false)"
    />
  </div>
  <ModalTransition>
    <HistoryDetail
      v-if="selected && detailOpen"
      :store="store"
      :row="selected"
      :attempt-id="attemptId"
      :visible="visible"
      @attempt="chooseAttempt"
      @close="detailOpen = false"
    />
  </ModalTransition>
</template>
<style scoped>
.history-start {
  display: inline-flex;
  align-items: center;
  padding: 0 16px;
  min-height: var(--nx-action-height, 40px);
  background: var(--accent-strong);
  color: white;
  border-radius: var(--nx-radius-sm);
  text-decoration: none;
  font-size: 14px;
  font-weight: 600;
}
.history-layout {
  display: grid;
  flex: 1;
  grid-template-columns: minmax(220px, 0.36fr) minmax(0, 0.64fr);
  grid-template-rows: minmax(0, 1fr);
  gap: var(--workspace-card-gap);
  min-height: 0;
}
.history-left {
  display: grid;
  min-height: 0;
  min-width: 0;
  grid-template-rows: auto minmax(0, 1fr);
  gap: 12px;
}
.history-filters {
  display: grid;
  grid-template-columns: minmax(0, 2fr) minmax(0, 1fr);
  gap: 8px;
}
@media (max-width: 767px) {
  .history-layout {
    grid-template-columns: minmax(0, 1fr);
  }
  .history-layout:not([data-selected='true']) .history-records,
  .history-layout[data-selected='true'] .history-left {
    display: none;
  }
}
</style>
