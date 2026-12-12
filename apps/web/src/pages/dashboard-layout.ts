import { computed, reactive, shallowRef, toRefs, watch } from 'vue';
import type { AppStore } from '../app/store';
import { interfaceSettings } from '../app/settings-writes';
import { dashboardCards, dashboardDefaults, dashboardSelection, type DashboardCard } from '../control/interface';

type Layout = { dashboardCards: DashboardCard[]; dashboardAvailableCards: DashboardCard[] };

export const dashboardColumns = 12;
const minimumCardWidth = 260;
export function dashboardGridFit(width: number, gap: number) {
  const column = (width - (dashboardColumns - 1) * gap) / dashboardColumns;
  const fits = (span: number) => span * column + (span - 1) * gap >= minimumCardWidth;
  return { columns: fits(4) ? 3 : fits(6) ? 2 : 1, weightedPair: fits(5) };
}

export function dashboardSpans(cards: readonly DashboardCard[], { columns, weightedPair }: ReturnType<typeof dashboardGridFit>,
  banners: ReadonlySet<DashboardCard>, full: ReadonlySet<DashboardCard> = new Set()) {
  const spans = new Map<DashboardCard, number>();
  for (let index = 0; index < cards.length;) {
    const first = cards[index]!, next = cards[index + 1];
    if (!next || columns === 1 || full.has(first) || full.has(next)) {
      spans.set(first, 12);
      index++;
    } else if (columns === 3 && (index + 3 === cards.length || full.has(cards[index + 3]!)) &&
      !cards.slice(index, index + 3).some(id => banners.has(id))) {
      for (const id of cards.slice(index, index + 3)) spans.set(id, 4);
      index += 3;
    } else {
      const banner = banners.has(first) || banners.has(next);
      const wideFirst = first === 'heatmap-90d' || first === 'time-saved' || first === 'weekly-wave';
      const span = banner && columns === 3 ? (banners.has(first) ? 8 : 4) :
        !weightedPair ? 6 : wideFirst ? 7 : 5;
      spans.set(first, span);
      spans.set(next, dashboardColumns - span);
      index += 2;
    }
  }
  return spans;
}

export function useDashboardLayout(store: AppStore, contributions: () => DashboardCard[],
  catalog: (() => DashboardCard[]) | undefined) {
  const defaults = () => [...contributions(), ...dashboardDefaults];
  const availableCatalog = catalog ?? defaults;
  const owner = shallowRef<ReturnType<typeof interfaceSettings>>();
  const preview = shallowRef<Layout>();
  const state = reactive({ editing: false, saving: false });
  let instance = '';
  function commands() {
    if (!store.state.interface) throw Error('布局读取未完成。');
    const current = store.state.capabilities!.instanceId;
    if (!owner.value || instance !== current) {
      owner.value = interfaceSettings(store); instance = current;
    }
    return owner.value;
  }
  const selected = () => {
    if (preview.value) return preview.value.dashboardCards;
    const snapshot = store.state.interface;
    if (!snapshot) return defaults();
    return dashboardSelection(commands().state.values, contributions());
  };
  const available = () => preview.value?.dashboardAvailableCards ?? dashboardCards([
    ...(commands().state.values.dashboardAvailableCards ?? []), ...availableCatalog()
  ]).filter(id => !selected().includes(id));
  watch(() => store.state.interface, value => { if (value) commands().observe(value); }, { immediate: true });
  const close = () => { state.editing = false; preview.value = undefined; };
  function change(cards: DashboardCard[], availableCards: string[]): void {
    if (!state.editing || state.saving || !store.can('settings.write')) return;
    preview.value = { dashboardCards: dashboardCards(cards),
      dashboardAvailableCards: dashboardCards([...availableCards, ...selected()]).filter(id => !cards.includes(id)) };
  }
  async function begin(): Promise<void> {
    if (!store.state.interface) {
      try { await store.inspectInterface(); } catch (reason) { store.report(reason); return; }
    }
    const writer = commands(); writer.observe(store.state.interface!);
    if (writer.state.pending) { await writer.resume(); if (writer.state.pending) return; }
    preview.value = { dashboardCards: [...selected()], dashboardAvailableCards: [...available()] };
    state.editing = true;
  }
  async function save(): Promise<void> {
    const value = preview.value;
    if (!value || state.saving || !store.can('settings.write')) return;
    state.saving = true;
    try {
      const writer = commands();
      await writer.patch(value);
      if (!writer.state.error && preview.value === value) close();
    } catch (reason) { store.report(reason); }
    finally { state.saving = false; }
  }
  const { editing } = toRefs(state);
  return {
    layout: computed(() => store.state.interface),
    layoutCards: computed(() => state.editing ? selected() : null),
    layoutAvailableCards: computed(() => state.editing ? available() : []),
    layoutOpen: editing, layoutSaving: toRefs(state).saving, layoutBusy: computed(() => state.saving || owner.value?.state.unknown || false),
    layoutError: computed(() => owner.value?.state.error || ''),
    cards: computed(selected), beginLayout: begin, cancelLayout: close, saveLayout: save,
    readLayout: async () => { try { const latest = await store.inspectInterface(); commands().observe(latest); } catch (reason) { store.report(reason); } },
    changeLayout: (cards: DashboardCard[]) => change(cards, available()),
    changeAvailableLayout: (cards: DashboardCard[]) => {
      const ids = available();
      if (cards.length === ids.length && new Set(cards).size === cards.length && cards.every(id => ids.includes(id)))
        change(selected(), cards);
    },
    resetLayout: () => change(defaults(), availableCatalog())
  };
}
