import {
  contractFingerprint, sdkVersion, type ExtensionManifest, type FrontendExtension,
} from '@nexuspipeline/extension-sdk';
import { FrontendRegistry } from '../../apps/web/src/extensions/frontend-registry.js';
import { createApp, h, nextTick } from 'vue';
import SurfaceOutlet from '../../apps/web/src/extensions/SurfaceOutlet.vue';
import theme from '../../apps/web/src/styles/theme.css?inline';

function backgroundPixel(element: Element): string {
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = 1;
  const context = canvas.getContext('2d')!;
  context.fillStyle = getComputedStyle(element).backgroundColor;
  context.fillRect(0, 0, 1, 1);
  return [...context.getImageData(0, 0, 1, 1).data].join(',');
}

function manifest(id: string): ExtensionManifest {
  return { format: 'nexus.extension.manifest', version: 1, extensionId: id, artifactName: 'Fixture', displayName: 'Fixture',
    packageVersion: '0.5.0', kind: 'managed-code', minHostVersion: '0.18.0', sdkVersion, contractFingerprint,
    capabilities: ['ui.contribute'], permissions: {},
    managed: { entryAssembly: 'Fixture.dll', entryType: 'Fixture.Extension' },
    frontend: { entry: 'web/main.js', styles: [], sdkVersion } };
}
function extension(id: string, activate: FrontendExtension['activate']): FrontendExtension {
  return { extensionId: id, sdkVersion, contractFingerprint, activate };
}
async function rejects(work: Promise<unknown>): Promise<boolean> {
  try { await work; return false; } catch { return true; }
}

export async function registryContracts(checks: string[]): Promise<void> {
  const assert = (condition: unknown, name: string): void => {
    if (!condition) throw new Error(name);
    checks.push(name);
  };
  const registry = new FrontendRegistry({ locale: 'en', appearance: 'dark', translate: (_id, key) => key }, undefined);
  let rollbackCount = 0;
  const failed = extension('failed-fixture', async context => {
    context.registerStyle('body{--failed-fixture:1}');
    context.registerSurface({ id: 'card', target: 'overview.cards', mount: () => {} });
    context.registerRoute({ id: 'route', path: '/plugin/failed-fixture/tasks', label: 'Tasks', mount: () => {} });
    await context.scope.own(() => { rollbackCount++; });
    assert(registry.listRoutes().length === 0 && registry.listSurfaces('overview.cards').length === 0,
      'staged extension registrations are undiscoverable during activation');
    throw new Error('Controlled activation failure');
  });
  assert(await rejects(registry.activate(manifest(failed.extensionId), failed)), 'failed activation is reported');
  assert(rollbackCount === 1 && registry.listRoutes().length === 0 && registry.listSurfaces('overview.cards').length === 0
    && !document.querySelector('style[data-extension-id=failed-fixture]'), 'failed activation rolls back all resource kinds');

  const good = extension('good-fixture', context => {
    context.registerStyle('body{--good-fixture:1}');
    context.registerRoute({ id: 'tasks', path: '/plugin/good-fixture/tasks', label: 'Tasks', mount: () => {} });
    context.registerSurface({ id: 'preview', target: 'execution.running.preview', mount: surface => {
      assert(!surface.visible && !surface.element.isConnected, 'surface prepares detached with no visible work');
      const child = document.createElement('nexus-card');
      child.textContent = 'Fixture preview';
      surface.element.append(child);
      return () => { mountsDisposed++; };
    } });
  });
  let mountsDisposed = 0;
  const owner = await registry.activate(manifest(good.extensionId), good);
  const container = document.createElement('section');
  document.body.append(container);
  for (let index = 0; index < 100; index++) {
    const session = await registry.mount(good.extensionId, 'preview', container,
      { surfaceId: 'execution.running.preview', instanceId: 'fixture-instance', runId: 'fixture-run', attemptId: 'fixture-attempt' });
    session.setVisible(true);
    if (!session.visible) throw new Error('Connected surface did not become visible');
    await session.scope.dispose();
    if (container.childElementCount) throw new Error('Disposed surface left a connected candidate');
  }
  assert(mountsDisposed === 100, 'one hundred mount disposal cycles clean exactly once');
  assert(registry.listRoutes().length === 1 && registry.listSurfaces('execution.running.preview').length === 1,
    'successful activation commits routes and surfaces together');
  await owner.dispose();
  assert(registry.listRoutes().length === 0 && registry.listSurfaces('execution.running.preview').length === 0
    && !document.querySelector('style[data-extension-id=good-fixture]'), 'extension disposal withdraws every registration and style');
  container.remove();

  let resolveActivation!: () => void;
  let lateCleanup = 0;
  const cancellation = new AbortController();
  const pending = extension('pending-fixture', async () => {
    await new Promise<void>(resolve => { resolveActivation = resolve; });
    return () => { lateCleanup++; };
  });
  const activation = registry.activate(manifest(pending.extensionId), pending, cancellation.signal);
  cancellation.abort();
  resolveActivation();
  assert(await rejects(activation) && lateCleanup === 1, 'canceled activation cleans late completion without publication');

  let completeLate!: () => void;
  const cancelledOwner = new AbortController();
  const delayed = registry.activate(manifest('retry-fixture'), extension('retry-fixture', async context => {
    await new Promise<void>(resolve => { completeLate = resolve; });
    context.registerSurface({ id: 'late', target: 'overview.cards', mount() {} });
  }), cancelledOwner.signal);
  const observed = delayed.catch(() => {});
  cancelledOwner.abort();
  const replacement = await registry.activate(manifest('retry-fixture'), extension('retry-fixture', context => {
    for (const key of ['first', 'second']) context.registerSurface({ id: key, target: 'overview.cards',
      dashboard: { key, title: key, description: 'Prepared contribution', defaultVisible: true, order: 0 }, mount() {} });
  }));
  completeLate(); await observed;
  assert(registry.listSurfaces('overview.cards').filter(item => item.extensionId === 'retry-fixture').length === 2,
    'retry publishes multiple generic cards and late cancelled activation cannot replace them');
  await replacement.dispose();

  const alreadyCancelled = new AbortController();
  alreadyCancelled.abort();
  let cancelledCalled = false;
  assert(await rejects(registry.activate(manifest('cancelled-fixture'), extension('cancelled-fixture', () => {
    cancelledCalled = true;
  }), alreadyCancelled.signal)) && !cancelledCalled, 'pre-cancelled extension never enters activation');

  const appearance = extension('appearance-fixture', context => {
    context.registerSurface({ id: 'theme', target: 'application.appearance', mount: () => {} });
    context.registerSurface({ id: 'other', target: 'overview.cards', mount: () => {} });
  });
  const appearanceOwner = await registry.activate(manifest(appearance.extensionId), appearance);
  const appearanceHost = document.createElement('section'); document.body.append(appearanceHost);
  const originalTheme = document.body.dataset.theme;
  const originalAccent = document.body.style.getPropertyValue('--accent');
  const originalPanel = document.body.style.getPropertyValue('--panel');
  const originalSoft = document.body.style.getPropertyValue('--panel-soft');
  const originalHover = document.body.style.getPropertyValue('--panel-hover');
  const style = document.createElement('style'); style.textContent = theme;
  const primary = document.createElement('nexus-card');
  const secondary = document.createElement('nexus-card'); secondary.setAttribute('surface', 'secondary');
  const nested = document.createElement('nexus-card'); nested.setAttribute('surface', 'nested');
  const field = document.createElement('nexus-text-input');
  const modal = document.createElement('nexus-modal'); modal.setAttribute('surface', 'secondary');
  const modalCard = document.createElement('nexus-card'); modalCard.setAttribute('surface', 'nested');
  const modalField = document.createElement('nexus-text-input'); modalCard.append(modalField); modal.append(modalCard);
  const modalPanel = modal.shadowRoot!.querySelector('.panel')!;
  const modalColors = () => [modalPanel, modalCard, modalField.shadowRoot!.querySelector('input')!].map(backgroundPixel);
  appearanceHost.append(style, primary, secondary, nested, field, modal);
  document.body.dataset.theme = 'dark';
  const appearanceSession = await registry.mount(appearance.extensionId, 'theme', appearanceHost,
    { surfaceId: 'application.appearance', instanceId: 'fixture-instance' });
  appearanceSession.setAppearance({ accent: '#334455', accentStrong: '#445566', cardDark: '#112233',
    cardLight: '#eeeeee', cardOpacity: .6, secondaryTransparent: true });
  assert(document.body.style.getPropertyValue('--accent') === '#334455' &&
    document.body.style.getPropertyValue('--panel').includes('#112233') &&
    getComputedStyle(document.body).getPropertyValue('--panel-soft') ===
      getComputedStyle(document.body).getPropertyValue('--panel'),
  'appearance applies validated accent, card opacity and secondary transparency');
  let invalidAppearance = false;
  try { appearanceSession.setAppearance({ accent: '#bad', extra: 'unsafe' } as never); }
  catch { invalidAppearance = true; }
  assert(invalidAppearance && document.body.style.getPropertyValue('--accent') === '#334455',
    'appearance rejects invalid or unknown fields without mutating current colors');
  appearanceSession.setAppearance({ accent: '#334455', cardDark: '#112233', cardLight: '#eeeeee',
    cardOpacity: .6, secondaryTransparent: false });
  const darkOverlay = modalColors();
  assert(darkOverlay[0]!.endsWith(',255') && darkOverlay.slice(1).every(color => color.endsWith(',0')) &&
    backgroundPixel(primary).endsWith(',153'),
    'the independently painted overlay is opaque and its nested controls do not repaint it');
  assert([secondary, nested, field.shadowRoot!.querySelector('input')!].every(element => backgroundPixel(element).endsWith(',153')),
    'standalone main-page surfaces retain transparency when secondary transparency is disabled');
  document.body.dataset.theme = 'light';
  await new Promise(resolve => setTimeout(resolve, 0));
  assert(document.body.style.getPropertyValue('--panel').includes('#eeeeee'),
    'appearance chooses the light card color when Host theme changes');
  const lightOverlay = modalColors();
  assert(lightOverlay[0]!.endsWith(',255') && lightOverlay[0] !== darkOverlay[0] &&
    lightOverlay.slice(1).every(color => color.endsWith(',0')),
    'opaque overlay surfaces follow a live light-theme change');
  appearanceSession.setAppearance({ accent: '#334455', cardDark: '#112233', cardLight: '#eeeeee',
    cardOpacity: .6, secondaryTransparent: true });
  assert([secondary, nested, field.shadowRoot!.querySelector('input')!, modalPanel]
    .every(element => backgroundPixel(element).endsWith(',153')) && modalColors().slice(1).every(color => color.endsWith(',0')),
    'enabling secondary transparency changes opacity without discarding the current palette');
  const otherSession = await registry.mount(appearance.extensionId, 'other', appearanceHost,
    { surfaceId: 'overview.cards', instanceId: 'fixture-instance' });
  let wrongSurface = false;
  try { otherSession.setAppearance({ accent: '#ffffff' }); } catch { wrongSurface = true; }
  assert(wrongSurface && document.body.style.getPropertyValue('--accent') === '#334455',
    'non-appearance surfaces cannot write Host appearance');
  await otherSession.scope.dispose();
  appearanceSession.setAppearance(null);
  assert(document.body.style.getPropertyValue('--accent') === originalAccent &&
    document.body.style.getPropertyValue('--panel') === originalPanel &&
    document.body.style.getPropertyValue('--panel-soft') === originalSoft &&
    document.body.style.getPropertyValue('--panel-hover') === originalHover,
    'clearing appearance restores prior Host inline tokens');
  appearanceSession.setAppearance({ accent: '#abcdef', cardOpacity: .4 });
  await appearanceSession.scope.dispose();
  assert(document.body.style.getPropertyValue('--accent') === originalAccent &&
    document.body.style.getPropertyValue('--panel') === originalPanel,
    'appearance scope disposal restores Host tokens');
  let lateAppearance = false;
  try { appearanceSession.setAppearance({ accent: '#ffffff' }); } catch { lateAppearance = true; }
  assert(lateAppearance && document.body.style.getPropertyValue('--accent') === originalAccent,
    'late appearance writes from a disposed surface are rejected');
  await appearanceOwner.dispose(); appearanceHost.remove();
  if (originalTheme === undefined) delete document.body.dataset.theme;
  else document.body.dataset.theme = originalTheme;

  const invalids: ExtensionManifest[] = [
    { ...manifest('invalid-fixture'), version: 2 as 1 },
    { ...manifest('invalid-fixture'), capabilities: [] },
    { ...manifest('invalid-fixture'), contractFingerprint: '0'.repeat(64) },
  ];
  for (const value of invalids) {
    let called = false;
    assert(await rejects(registry.activate(value, extension(value.extensionId, () => { called = true; }))) && !called,
      'invalid frontend schema capability or fingerprint is rejected before activation');
  }
  let language = 'zh-CN', localeChanges = 0;
  const localized = new FrontendRegistry({ get locale() { return language; }, appearance: 'dark',
    translate: (_id, key) => key }, undefined);
  const localeOwner = await localized.activate(manifest('locale-fixture'), extension('locale-fixture', context => {
    context.registerRoute({ id: 'route', path: '/plugin/locale-fixture/tasks',
      get label() { return context.locale === 'en-US' ? 'Tasks' : '任务'; },
      mount: surface => {
        const draft = document.createElement('textarea'), title = document.createElement('h2');
        draft.value = '{ invalid ordinary draft';
        const refresh = () => { localeChanges++; title.textContent = context.locale; };
        const stop = context.onLocaleChanged(refresh);
        surface.signal.addEventListener('abort', () => stop(), { once: true });
        surface.element.append(title, draft);
      } });
  }));
  const localeHost = document.createElement('section'); document.body.append(localeHost);
  const localeSession = await localized.mount('locale-fixture', 'route', localeHost,
    { surfaceId: 'application.navigation', instanceId: 'locale-instance' });
  const ordinaryDraft = localeHost.querySelector('textarea')!;
  ordinaryDraft.focus();
  language = 'en-US'; localized.refreshLocale();
  assert(localeHost.querySelector('h2')!.textContent === 'en-US' && localized.listRoutes()[0]!.label === 'Tasks',
    'activated extension context and navigation label observe locale changes');
  const translatedDraft = localeHost.querySelector('textarea')!;
  assert(translatedDraft.value === '{ invalid ordinary draft' && document.activeElement === translatedDraft,
    'locale notification preserves the mounted ordinary draft and focus');
  await localeSession.scope.dispose();
  language = 'zh-CN'; localized.refreshLocale();
  assert(localeChanges === 1, 'disposed surface cannot receive a later locale callback');
  await localeOwner.dispose(); localeHost.remove();
  await retainedOutlet(checks);
  await retryOutlet(checks);
}

async function retryOutlet(checks: string[]): Promise<void> {
  const registry = new FrontendRegistry({ locale: 'en', appearance: 'dark', translate: (_id, key) => key }, undefined);
  let release!: () => void, attempts = 0, failures = 0, disposed = 0;
  const blocked = new Promise<void>(resolve => { release = resolve; });
  const owner = await registry.activate(manifest('retry-fixture'), extension('retry-fixture', context => {
    context.registerSurface({ id: 'healthy', target: 'settings.panels', mount: surface => {
      const draft = document.createElement('input'); draft.value = 'unsaved'; surface.element.append(draft);
    } });
    context.registerSurface({ id: 'slow', target: 'settings.panels', async mount(surface) {
      attempts++;
      if (attempts === 1) await blocked;
      const content = document.createElement('span'); content.textContent = 'prepared'; surface.element.append(content);
      return () => { disposed++; };
    } });
  }));
  const host = document.createElement('section'); document.body.append(host);
  const controller = new AbortController(); registry.preparationSignal = controller.signal;
  registry.preparationFailure = () => { failures++; };
  const app = createApp({ render: () => h(SurfaceOutlet, { registry, target: 'settings.panels',
    context: { surfaceId: 'settings.panels', instanceId: 'fixture' }, visible: true }) });
  const flush = async () => { await nextTick(); await new Promise(resolve => setTimeout(resolve, 0)); };
  try {
    app.mount(host); await flush();
    const draft = host.querySelector('input')!;
    if (!draft || attempts !== 1) throw new Error('Expected healthy and pending contributions');
    controller.abort(); await flush();
    registry.preparationSignal = undefined;
    await registry.settled(new AbortController().signal);
    if (!failures || !host.querySelector('nexus-toast[role=alert]:popover-open') ||
        !host.querySelector('.surface-outlet > button')) throw new Error('Mount cancellation lacks feedback or retry');
    registry.retryMounts(); await registry.settled(new AbortController().signal); await flush();
    if (host.querySelector('nexus-toast[role=alert]') || host.querySelector('span')?.textContent !== 'prepared' || host.querySelector('input')?.value !== 'unsaved')
      throw new Error('Retry failed or replaced the healthy ordinary draft');
    release(); await flush();
    if (host.querySelectorAll('span').length !== 1 || disposed !== 1) throw new Error('Late cancelled mount leaked content or cleanup');
    checks.push('mount timeout reports failure, releases the readiness barrier and retries only failed contributions');
    checks.push('late cancelled mount cleans up without replacing the recovered surface or healthy draft');
    const other = await registry.activate(manifest('other-fixture'), extension('other-fixture', context => {
      context.registerSurface({ id: 'other', target: 'settings.panels', mount(surface) {
        surface.element.textContent = 'Independent contribution';
      } });
    }));
    await registry.settled(new AbortController().signal); await flush();
    if (host.querySelector('input')?.value !== 'unsaved' || !host.textContent?.includes('Independent contribution'))
      throw new Error('Adding another plugin lost the existing draft');
    await other.dispose(); await registry.settled(new AbortController().signal); await flush();
    if (host.querySelector('input')?.value !== 'unsaved' || host.textContent?.includes('Independent contribution'))
      throw new Error('Disabling another plugin lost the existing draft');
    checks.push('unrelated contribution activation and removal preserve existing unsaved input');
  } finally { release(); app.unmount(); await owner.dispose(); host.remove(); }
}

async function retainedOutlet(checks: string[]): Promise<void> {
  const registry = new FrontendRegistry({ locale: 'zh-CN', appearance: 'dark', translate: (_id, key) => key }, undefined);
  let disposed = 0;
  const card = extension('retained-fixture', context => {
    context.registerSurface({ id: 'card', target: 'overview.cards', mount: surface => {
      surface.element.append(document.createElement('input'));
      return () => { disposed++; };
    } });
  });
  let owner = await registry.activate(manifest(card.extensionId), card);
  const host = document.createElement('section'); document.body.append(host);
  const app = createApp({ render: () => h(SurfaceOutlet, { registry, target: 'overview.cards',
    context: { surfaceId: 'overview.cards', instanceId: 'retained-instance' }, visible: true,
    extensionIds: ['retained-fixture'] }) });
  const flush = async () => { await nextTick(); await new Promise(resolve => setTimeout(resolve, 0)); };
  let unrelated: typeof owner | undefined;
  let mainFailure: unknown;
  try {
    app.mount(host); await flush();
    const draft = host.querySelector('input');
    if (!draft) throw new Error('Retained surface did not mount');
    draft.value = 'unsaved draft'; draft.focus();
    unrelated = await registry.activate(manifest('unrelated-fixture'), extension('unrelated-fixture', context => {
      context.registerSurface({ id: 'other', target: 'overview.cards', mount: () => {} });
    }));
    await flush();
    if (host.querySelector('input')?.value !== 'unsaved draft' || document.activeElement !== host.querySelector('input'))
      throw new Error('Unrelated activation replaced the selected surface and its draft');
    await unrelated.dispose(); unrelated = undefined; await flush();
    if (host.querySelector('input')?.value !== 'unsaved draft' || document.activeElement !== host.querySelector('input'))
      throw new Error('Unrelated retirement replaced the selected surface');
    checks.push('unrelated extension activation and retirement preserve the mounted surface and ordinary draft');
    await owner.dispose(); await flush();
    if (host.querySelector('input') || disposed < 1) throw new Error('Selected extension retirement did not release its surface');
    owner = await registry.activate(manifest(card.extensionId), card); await flush();
    if (host.querySelector('input')?.value !== '')
      throw new Error('Selected extension reactivation did not mount its current contribution');
    checks.push('selected extension retirement and reactivation replace only its own surface');
  } catch (error) {
    mainFailure = error;
    throw error;
  } finally {
    const failures: unknown[] = [];
    try { app.unmount(); await flush(); } catch (error) { failures.push(error); }
    try { await unrelated?.dispose(); } catch (error) { failures.push(error); }
    try { await owner.dispose(); } catch (error) { failures.push(error); }
    host.remove();
    if (failures.length) {
      const reason = failures.map(String).join(', ');
      throw new AggregateError(failures, (mainFailure ? String(mainFailure) + '\n' : '') +
        'Retained outlet cleanup failed: ' + reason, { cause: mainFailure });
    }
  }
}
