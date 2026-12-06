import { shallowRef, watch } from 'vue';
import type { ConfigurationStore } from '../app/store';
import { dailyOutcomes, type OutcomeSeries, type OutcomeTrendState } from '../control/records';

export function useOutcomeTrends(
  store: Pick<ConfigurationStore, 'state' | 'client' | 'can'>,
  kind: 'scripts' | 'notifications',
  active: () => boolean,
  catalogRevision: () => number | undefined
) {
  const items = shallowRef<ReadonlyMap<string, OutcomeSeries>>();
  const loading = shallowRef(false);
  const scripts = kind === 'scripts';
  const capability = scripts ? 'records.read' : 'notifications.read';
  const path = scripts ? '/control/v1/records/summary/scripts/days' : '/control/v1/notifications/summary/days';
  watch([
    active, catalogRevision, () => store.can(capability), () => store.state.capabilities?.instanceId,
    () => store.state.eventStreamId, () => store.state.events?.mutationSequence
  ], async ([visible, revision, allowed, instance], previous, onCleanup) => {
    if (!visible || revision === undefined || !allowed || !instance) {
      loading.value = false;
      items.value = undefined;
      return;
    }
    if (previous[3] !== instance || previous[4] !== store.state.eventStreamId) items.value = undefined;
    const owner = new AbortController();
    onCleanup(() => owner.abort());
    const signal = AbortSignal.any([owner.signal, store.client.authoritySignal]);
    loading.value = true;
    try {
      const result = await store.client.read(path, value => dailyOutcomes(value, scripts ? 'scriptId' : 'taskId'), signal);
      signal.throwIfAborted();
      items.value = result;
    } catch {
      if (!signal.aborted) items.value = undefined;
    } finally {
      if (!signal.aborted) loading.value = false;
    }
  }, { immediate: true });
  return (id: string): OutcomeTrendState => items.value?.get(id) ?? (loading.value ? 'loading' : 'unavailable');
}
