import { computed, reactive, shallowRef, toRefs, watch } from 'vue';
import type { AppStore } from '../app/store';
import { interfaceSettings } from '../app/settings-writes';
import { dashboardCards, dashboardDefaults, dashboardSelection, type DashboardCard, type DashboardSize, type DashboardSizes } from '../control/interface';

type Layout = { dashboardCards: DashboardCard[]; dashboardAvailableCards: DashboardCard[]; dashboardSizes: DashboardSizes };

export const dashboardColumns = 12;
const ordinary = ['auto', 'small', 'medium', 'large'] as const;
const banners = ['medium', 'large', 'extra'] as const;
const labels = { auto: '自动', small: '小', medium: '中', large: '大', extra: '超大' };
const defaults: DashboardSizes = { 'quick-memo': 'medium', 'rhythm-dial': 'large' };
export function dashboardGridFit(width: number, gap: number) {
  return Math.max(1, Math.min(3, Math.floor((width + gap) / (260 + gap))));
}

export function dashboardPlacements(cards: readonly string[], columns: number, extensions: ReadonlySet<string>, sizes: DashboardSizes) {
  const cells = new Map<string, { span: number; size: DashboardSize; preferred: DashboardSize;
    options: { id: DashboardSize; label: string; disabled: boolean }[] }>();
  let free = columns, expand = '';
  function finishRow() {
    const cell = cells.get(expand);
    if (cell && free) {
      cell.size = ordinary[free + 1]!;
      cell.span += free * dashboardColumns / columns;
    }
    free = columns;
    expand = '';
  }
  for (const id of cards) {
    const banner = extensions.has(id);
    const choices: readonly DashboardSize[] = banner ? banners : ordinary;
    const requested = Object.hasOwn(sizes, id) ? sizes[id]! : undefined;
    const preferred = requested && choices.includes(requested) ? requested :
      banner ? 'medium' : defaults[id] ?? 'auto';
    const units = banner ? (preferred === 'medium' && columns > 1 ? columns - 1 : columns) :
      Math.min(columns, Math.max(1, choices.indexOf(preferred)));
    if (units > free) finishRow();
    if (preferred === 'auto') expand = id;
    const size = banner ? (columns === 1 && preferred === 'medium' ? 'large' : preferred) : ordinary[units]!;
    cells.set(id, { span: units * dashboardColumns / columns, size, preferred,
      options: choices.map((key, index) => ({ id: key, label: labels[key],
        disabled: banner ? key === 'medium' && columns === 1 : index > columns })) });
    free -= units;
  }
  finishRow();
  return cells;
}
export type DashboardCells = ReturnType<typeof dashboardPlacements>;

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
  const sizes = () => preview.value?.dashboardSizes ?? owner.value?.state.values.dashboardSizes ?? {};
  const available = () => preview.value?.dashboardAvailableCards ?? dashboardCards([
    ...(commands().state.values.dashboardAvailableCards ?? []), ...availableCatalog()
  ]).filter(id => !selected().includes(id));
  watch(() => store.state.interface, value => { if (value) commands().observe(value); }, { immediate: true });
  const close = () => { state.editing = false; preview.value = undefined; };
  function change(cards: DashboardCard[], availableCards: string[], dashboardSizes = sizes()): void {
    if (!state.editing || state.saving || !store.can('settings.write')) return;
    preview.value = { dashboardCards: dashboardCards(cards),
      dashboardAvailableCards: dashboardCards([...availableCards, ...selected()]).filter(id => !cards.includes(id)), dashboardSizes };
  }
  async function begin(): Promise<void> {
    if (!store.state.interface) {
      try { await store.inspectInterface(); } catch (reason) { store.report(reason); return; }
    }
    const writer = commands(); writer.observe(store.state.interface!);
    if (writer.state.pending) { await writer.resume(); if (writer.state.pending) return; }
    preview.value = { dashboardCards: [...selected()], dashboardAvailableCards: [...available()], dashboardSizes: { ...sizes() } };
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
    sizes: computed(sizes),
    resize: (id: string, size: DashboardSize) => change(selected(), available(), { ...sizes(), [id]: size }),
    cards: computed(selected), beginLayout: begin, cancelLayout: close, saveLayout: save,
    readLayout: async () => { try { const latest = await store.inspectInterface(); commands().observe(latest); } catch (reason) { store.report(reason); } },
    changeLayout: (cards: DashboardCard[]) => change(cards, available()),
    changeAvailableLayout: (cards: DashboardCard[]) => {
      const ids = available();
      if (cards.length === ids.length && new Set(cards).size === cards.length && cards.every(id => ids.includes(id)))
        change(selected(), cards);
    },
    resetLayout: () => change(defaults(), availableCatalog(), {})
  };
}
