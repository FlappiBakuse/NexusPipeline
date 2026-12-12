import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch, type Ref } from 'vue';
import type { AppStore } from '../app/store';
import { recordPage, type RecordRow } from '../control/records';
import type { AutomationBundle } from '../control/wire.generated';
import { dashboardDays, dashboardRange, dashboardSummary, dashboardSummaryPath, type RecordSummary } from './dashboard-summary';

export function useDashboardData(store: AppStore, visible: () => boolean, cards: Ref<readonly string[]>) {
  const now = shallowRef(new Date());
  const count = computed(() => dashboardDays(cards.value));
  const offset = computed(() => now.value.getTimezoneOffset());
  const day = computed(() => now.value.toDateString());
  const range = computed(() => {
    void day.value;
    void offset.value;
    return dashboardRange(new Date(), count.value);
  });
  const summary = shallowRef<RecordSummary>();
  const finished = shallowRef<RecordRow[]>();
  const error = ref(false);
  const timelineError = ref(false);
  const instance = () => store.state.capabilities?.instanceId;
  const allowed = () => store.can('records.read');
  const complete = () => store.state.events?.completedRuns;
  watch([instance, allowed, range], () => { summary.value = undefined; }, { flush: 'sync' });
  watch([instance, allowed, day], () => { finished.value = undefined; }, { flush: 'sync' });
  watch([visible, instance, allowed, range, complete, () => store.state.preparationRevision],
    async ([show, id, allowed, request], _, cleanup) => {
      error.value = false;
      if (!show || !id || !allowed || !request.dates.length) return;
      const controller = new AbortController();
      cleanup(() => controller.abort());
      try {
        const value = await store.client.read(dashboardSummaryPath(request), dashboardSummary, controller.signal);
        if (!controller.signal.aborted) summary.value = value;
      } catch { if (!controller.signal.aborted) error.value = true; }
    }, { immediate: true });
  watch([visible, instance, allowed, day, complete, () => cards.value.includes('rhythm-dial')],
    async ([show, id, allowed, currentDay, , needsTimeline], _, cleanup) => {
      timelineError.value = false;
      if (!show || !id || !allowed || !needsTimeline) return;
      const from = new Date(currentDay);
      const until = new Date(from.getFullYear(), from.getMonth(), from.getDate() + 1);
      const query = new URLSearchParams({ limit: '200',
        endedFromInclusive: from.toISOString(), endedUntilExclusive: until.toISOString() });
      const controller = new AbortController();
      cleanup(() => controller.abort());
      try {
        const page = await store.client.read('/control/v1/records?' + query, recordPage, controller.signal);
        if (!controller.signal.aborted) finished.value = page.items;
      } catch { if (!controller.signal.aborted) timelineError.value = true; }
    }, { immediate: true });
  let clock: ReturnType<typeof setTimeout> | undefined;
  function tick(): void {
    clearTimeout(clock);
    if (!visible() || document.hidden) return;
    now.value = new Date();
    clock = setTimeout(tick, 60000 - now.value.getTime() % 60000);
  }
  watch(visible, tick, { flush: 'sync' });
  onMounted(() => { document.addEventListener('visibilitychange', tick); tick(); });
  onBeforeUnmount(() => { document.removeEventListener('visibilitychange', tick); clearTimeout(clock); });
  return { now, range, summary, finished, error, timelineError };
}

const minutes = (value: Date) => value.getHours() * 60 + value.getMinutes();
const hour = 3600000;
export interface DashboardBeat { minute: number; label: string; finished: boolean }

export function dashboardBeats(bundle: AutomationBundle | undefined, records: readonly RecordRow[], now: Date): DashboardBeat[] {
  const labels = new Map(bundle?.scripts.map(item => [item.id, item.name]));
  for (const queue of bundle?.queues ?? []) labels.set(queue.id, queue.name);
  const beats = new Map<number, { label: string; finished: boolean }[]>();
  function add(minute: number, label: string, finished: boolean) {
    const bucket = beats.get(minute);
    if (bucket) bucket.push({ label, finished });
    else beats.set(minute, [{ label, finished }]);
  }
  for (const record of records) add(minutes(new Date(record.endedAt)), labels.get(record.automationId) ?? '', true);
  const queues = new Set(bundle?.queues.filter(queue => queue.scheduleEnabled && queue.scriptIds.length).map(queue => queue.id));
  const offsetsByZone = new Map<string, number[]>();
  for (const schedule of bundle?.schedules ?? []) {
    if (!schedule.enabled || !queues.has(schedule.queueId)) continue;
    try {
      const formatter = new Intl.DateTimeFormat('en-CA', { timeZone: schedule.timeZoneId, year: 'numeric', month: '2-digit',
        day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
      const wallTime = (instant: number) => {
        const fields = new Map(formatter.formatToParts(instant).map(({ type, value }) => [type, Number(value)]));
        return Date.UTC(fields.get('year')!, fields.get('month')! - 1, fields.get('day')!, fields.get('hour')!, fields.get('minute')!);
      };
      const epoch = Math.floor(now.getTime() / 60000) * 60000;
      const offsets = offsetsByZone.get(schedule.timeZoneId) ??
        [...new Set([-24, 0, 24].map(delta => epoch + delta * hour).map(value => wallTime(value) - value))];
      offsetsByZone.set(schedule.timeZoneId, offsets);
      const zoneDate = Math.floor(wallTime(epoch) / (24 * hour)) * 24 * hour;
      for (const delta of [-24, 0, 24]) {
        const slot = zoneDate + delta * hour + schedule.localMinute * 60000;
        if (!schedule.weekdays.includes(new Date(slot).getUTCDay())) continue;
        const match = offsets.map(offset => slot - offset).filter(value => wallTime(value) === slot).sort((a, b) => a - b)[0];
        if (match === undefined || match <= epoch) continue;
        const local = new Date(match);
        if (local.toDateString() === now.toDateString() && !beats.get(minutes(local))?.some(beat => beat.label === labels.get(schedule.queueId)))
          add(minutes(local), labels.get(schedule.queueId) ?? '', false);
      }
    } catch (error) {
      if (!(error instanceof RangeError)) throw error;
    }
  }
  return [...beats].sort(([a], [b]) => a - b).flatMap(([minute, items]) => items.map(item => ({ minute, ...item })));
}
