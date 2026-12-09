import { nextTick, ref } from 'vue';
import type { AppStore } from './store';
import type { FrontendLoader } from '../extensions/frontend-loader';
import type { FrontendRegistry } from '../extensions/frontend-registry';
import { abortable } from '../control/control-reads';
import { preparePages } from './page-preparation';
import { desktop } from './desktop';
import { startScriptIconPreparation } from './script-icon-preparation';

export function interfacePreparation(store: AppStore, frontend: FrontendLoader, registry: FrontendRegistry,
  beforePluginRead?: () => Promise<void>) {
  const preparing = ref(true), surfacesReady = ref(false), failed = ref(false), coreFailed = ref(false);
  const stage = ref('准备界面'), count = ref({ done: 0, total: 0 });
  let current: AbortController | undefined, work: Promise<void> | undefined;
  let scriptIcons: ReturnType<typeof startScriptIconPreparation> | undefined;
  let presented = false;
  const progress = (done: number, total: number) => {
    count.value = { done, total };
    if (!presented) void desktop?.preparation?.({ stage: stage.value, done, total }).catch(store.report);
  };
  const report = (error: unknown) => { failed.value = true; store.report(error); };
  function prepare(afterRestart = false): Promise<void> {
    if (work) return work;
    current?.abort();
    const owner = new AbortController(); current = owner;
    work = run(owner, afterRestart).finally(() => { if (current === owner) work = undefined; });
    return work;
  }
  async function run(owner: AbortController, afterRestart: boolean): Promise<void> {
    preparing.value = afterRestart || !presented; failed.value = false; coreFailed.value = false;
    if (afterRestart) surfacesReady.value = false;
    const advance = (done: number, total: number) => {
      if (current === owner && !owner.signal.aborted) progress(done, total);
    };
    frontend.progress = advance;
    try {
      stage.value = '准备界面'; progress(0, 0);
      if (!afterRestart) await abortable(store.start(owner.signal), owner.signal);
      performance.mark('nexus.session.prepared');
    } catch (error) {
      if (owner.signal.aborted) return;
      preparing.value = false;
      if (!store.state.capabilities || !presented) { surfacesReady.value = false; coreFailed.value = true; }
      throw error;
    }
    if (owner.signal.aborted || current !== owner) return;
    void (scriptIcons ??= startScriptIconPreparation(store)).ready.catch(error => {
      if (!owner.signal.aborted) report(error);
    });
    let timer: ReturnType<typeof setTimeout> | undefined;
    const settledPages = new Set<string>();
    const foreground = async () => {
      const page = store.state.page;
      stage.value = '加载插件界面'; progress(0, 0);
      if (beforePluginRead) await beforePluginRead();
      owner.signal.throwIfAborted();
      await Promise.all([
        abortable(frontend.synchronize(), owner.signal)
          .then(() => { performance.mark('nexus.plugins.prepared'); })
          .catch(error => { if (!owner.signal.aborted) report(error); }),
        preparePages(store, owner.signal, () => {}, true, settledPages).then(({ failures, revoked }) => {
          owner.signal.throwIfAborted();
          if (failures.length) {
            if (store.state.page === page) report(failures[0]);
          } else if (!revoked) performance.mark('nexus.current-page.prepared');
        })
      ]);
      owner.signal.throwIfAborted();
      surfacesReady.value = true;
      registry.retryMounts();
      stage.value = '准备首次显示'; progress(0, 0);
      await nextTick();
      await registry.settled(owner.signal);
    };
    const pending = foreground().catch(error => { if (!owner.signal.aborted) report(error); });
    try {
      await abortable(Promise.race([pending, new Promise<void>(resolve => { timer = setTimeout(resolve, 5000); })]), owner.signal);
      if (owner.signal.aborted || current !== owner) return;
      surfacesReady.value = true;
      await nextTick();
      preparing.value = false;
      if (!presented) {
        presented = true;
        performance.mark('nexus.interface.presented');
        await desktop?.presented?.();
      }
      void pending.then(async () => {
        owner.signal.throwIfAborted();
        const { failures, revoked } = await preparePages(store, owner.signal, () => {}, false, settledPages);
        performance.clearMarks('nexus.pages.preparation-failed');
        if (failures.length) performance.mark('nexus.pages.preparation-failed', { detail: { failedReads: failures.length } });
        else if (!revoked) performance.mark('nexus.pages.prepared');
      }).catch(error => { if (!owner.signal.aborted) report(error); });
    } catch (error) {
      if (!owner.signal.aborted) throw error;
    } finally { clearTimeout(timer); }
  }
  function cancel(): void {
    current?.abort(); current = undefined; work = undefined;
    scriptIcons?.dispose(); scriptIcons = undefined;
    frontend.cancelPending();
  }
  return { preparing, surfacesReady, failed, coreFailed, stage, count, prepare, cancel, report };
}
