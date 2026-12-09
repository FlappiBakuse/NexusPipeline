import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import type { AppStore } from './store';
import { locale, t } from './locale';
import { interfaceSettings } from './settings-writes';
import { desktop } from './desktop';

export function useAppAppearance(store: AppStore) {
  const theme = ref<'dark' | 'light'>('dark');
  const themeBusy = ref(false);
  const themeNotice = ref('');
  const preview = ref<'dark' | 'light'>();
  const system = matchMedia('(prefers-color-scheme: light)');
  let timer: ReturnType<typeof setTimeout> | undefined;
  const themeIcon = computed(
    () => ({ dark: 'moon', light: 'sun', system: 'system' })[store.state.interface?.values.theme || 'dark']
  );
  function apply(): void {
    const mode = store.state.interface?.values.theme || 'dark';
    theme.value = preview.value ?? (mode === 'system' ? (system.matches ? 'light' : 'dark') : mode);
  }
  watch(
    theme,
    (value) => {
      document.body.dataset.theme = value;
    },
    { immediate: true }
  );
  watch(() => store.state.interface, apply, { immediate: true });
  watch(preview, apply);
  watch(() => store.state.interface?.values.theme, value => {
    if (value) void desktop?.setTheme(value).catch(store.report);
  }, { immediate: true });
  watch(
    () => store.state.interface?.values.locale,
    (value) => {
      locale.value = value || 'zh-CN';
      document.documentElement.lang = locale.value;
      if (value) void desktop?.setLocale(value).catch(store.report);
    },
    { immediate: true }
  );
  async function toggleTheme(): Promise<void> {
    const current = store.state.interface;
    if (!current || themeBusy.value || store.interfaceChange.pending || !store.can('settings.write')) return;
    themeBusy.value = true;
    clearTimeout(timer);
    themeNotice.value = '';
    try {
      const mode = ({ system: 'light', light: 'dark', dark: 'system' } as const)[current.values.theme];
      const writer = interfaceSettings(store);
      const saved = await writer.patch({ theme: mode });
      if (writer.state.error) throw new Error(writer.state.error);
      themeNotice.value = t('主题：') + t({ system: '跟随系统', light: '浅色', dark: '深色' }[saved.values.theme]);
      timer = setTimeout(() => {
        themeNotice.value = '';
      }, 3000);
    } catch (error) {
      store.report(error);
    } finally {
      themeBusy.value = false;
    }
  }
  onMounted(() => system.addEventListener('change', apply));
  onBeforeUnmount(() => {
    clearTimeout(timer);
    system.removeEventListener('change', apply);
  });
  const previewTheme = {
    toggle: () => { preview.value = theme.value === 'light' ? 'dark' : 'light'; },
    reset: () => { preview.value = undefined; }
  };
  return { theme, themeBusy, themeNotice, themeIcon, toggleTheme, previewTheme };
}
