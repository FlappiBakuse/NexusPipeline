import { nextTick, onBeforeUnmount, onMounted, ref, type Ref, watch } from 'vue';
import type { UiElement } from '@nexuspipeline/extension-sdk';
import type { InterfaceCategory, InterfaceValues } from '../control/interface';
import type { AppStore } from '../app/store';
import { interfaceSettings } from '../app/settings-writes';

type Card = UiElement<'nexus-collapsible-card'>;
type View = { choose(id: InterfaceCategory): void; toggleCard(id: InterfaceCategory): void; isExpanded(id: InterfaceCategory): boolean; pinned: InterfaceCategory[] };

export function selectedSettingsCategory(categories: readonly InterfaceCategory[],
  values: Pick<InterfaceValues, 'pinnedSettings' | 'collapsedSettings'>): InterfaceCategory | null {
  const preferred = values.pinnedSettings[0] || 'service';
  return categories.includes(preferred) && !values.collapsedSettings.includes(preferred) ? preferred :
    categories.find(id => !values.collapsedSettings.includes(id)) ?? null;
}

export function settingsCategoryOrder(id: InterfaceCategory, ids: readonly InterfaceCategory[],
  pinned: readonly InterfaceCategory[]): number {
  return pinned[0] === id ? 1 : 2 + ids.indexOf(id);
}

export function useSettingsCategories(root: Ref<HTMLElement | undefined>, ids: InterfaceCategory[], view: View,
  builtins: Ref<readonly InterfaceCategory[]>) {
  const extensions = ref<{ id: InterfaceCategory; label: string; element: Card }[]>([]);
  const updateIds = () => ids.splice(0, ids.length, ...builtins.value, ...extensions.value.map(item => item.id));
  watch(builtins, updateIds, { flush: 'sync' });
  let observer: MutationObserver | undefined;
  let selection = 0;
  const opening = ref<InterfaceCategory | null>(null);
  const isExpanded = (id: InterfaceCategory): boolean => opening.value !== id && view.isExpanded(id);
  function synchronize(): void {
    if (!root.value) return;
    const cards = [...root.value.querySelectorAll<Card>('#settings-extension-panels nexus-collapsible-card')];
    const next = cards.flatMap(element => {
      const extension = element.closest<HTMLElement>('[data-extension-id]')?.dataset.extensionId;
      if (!extension || !/^[a-z0-9-]{1,80}$/.test(extension) || !/^[a-z0-9-]{1,40}$/.test(element.panelId)) return [];
      const id: InterfaceCategory = `extension:${extension}:${element.panelId}`;
      return [{ id, label: element.title, element }];
    });
    if (next.map(item => item.id + item.label).join('\n') !== extensions.value.map(item => item.id + item.label).join('\n')) {
      extensions.value = next;
      updateIds();
    }
    next.forEach(({ id, element }) => {
      element.expanded = isExpanded(id);
      element.style.order = String(order(id));
      const container = element.closest<HTMLElement>('[data-extension-id]');
      if (container) container.style.order = String(order(id));
    });
  }
  function order(id: InterfaceCategory): number { return settingsCategoryOrder(id, ids, view.pinned); }
  async function choose(id: InterfaceCategory): Promise<void> {
    const current = ++selection;
    const viewport = root.value?.closest<HTMLElement>('nexus-scroll-area');
    const bar = root.value?.querySelector<HTMLElement>('.categories');
    const top = bar?.getBoundingClientRect().top;
    opening.value = view.isExpanded(id) ? null : id;
    view.choose(id);
    await nextTick();
    synchronize();
    if (viewport && bar && top !== undefined)
      viewport.scrollTop += bar.getBoundingClientRect().top - top;
    // Paint the reordered, collapsed card before starting its height transition.
    await new Promise<void>(resolve => requestAnimationFrame(() => resolve()));
    await new Promise<void>(resolve => requestAnimationFrame(() => resolve()));
    if (current !== selection) return;
    opening.value = null;
    synchronize();
  }

  function toggle(event: Event): void {
    const card = event.composedPath().find((node): node is Card => node instanceof HTMLElement && node.localName === 'nexus-collapsible-card');
    const category = extensions.value.find(item => item.element === card);
    if (category) { event.stopPropagation(); toggleCard(category.id); }
  }
  function toggleCard(id: InterfaceCategory): void {
    selection++;
    opening.value = null;
    view.toggleCard(id);
    synchronize();
  }
  onMounted(() => {
    observer = new MutationObserver(synchronize);
    if (root.value) observer.observe(root.value, { childList: true, subtree: true });
    synchronize();
  });
  onBeforeUnmount(() => { selection++; observer?.disconnect(); });
  return { extensions, choose, toggle, toggleCard, synchronize, order, isExpanded };
}

const selections = new WeakMap<AppStore, {
  instance: string; selected: Ref<InterfaceCategory | null>; pinned: Ref<InterfaceCategory[]>;
}>();

export function useSettingsView(store: AppStore, categories: readonly InterfaceCategory[]) {
  const writer = interfaceSettings(store), state = writer.state;
  // The initial desktop choice is a seed, never a subscription to another window's navigation.
  const instance = store.state.capabilities!.instanceId;
  let selection = selections.get(store);
  if (selection?.instance !== instance) {
    const selected = ref(selectedSettingsCategory(categories, state.values));
    const pinned = ref<InterfaceCategory[]>(state.values.pinnedSettings.filter(id => id === selected.value));
    selection = { instance, selected, pinned };
    selections.set(store, selection);
  }
  const { selected, pinned } = selection;
  watch(() => store.state.interface, value => { if (value) writer.observe(value); });
  const isExpanded = (id: InterfaceCategory) => selected.value === id;
  return { state, pinned, isExpanded,
    choose(id: InterfaceCategory) {
      const closing = isExpanded(id) && pinned.value[0] === id;
      selected.value = closing ? null : id;
      pinned.value = closing ? [] : [id];
    },
    toggleCard(id: InterfaceCategory) {
      selected.value = isExpanded(id) ? null : id;
      pinned.value = [];
    },
    setLocale(locale: typeof state.values.locale) {
      if (store.can('settings.write')) void writer.patch({ locale }).catch(reason => {
        if (!store.editors.signal.aborted && !state.error)
          state.error = reason instanceof Error ? reason.message : '视图设置保存失败。';
      });
    }
  };
}
