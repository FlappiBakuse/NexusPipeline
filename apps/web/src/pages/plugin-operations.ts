import { createIdentity } from '../control/identity';
import { reactive } from 'vue';
import type { AppStore } from '../app/store';
import { copyDraft } from '../app/editor-drafts';
import { ControlFailure, integerValue, objectValue, stringValue } from '../control/client';
import {
  extensionList,
  extensionState,
  type ExtensionDirectory,
  type ExtensionState,
  type LocalExtensionCandidate,
  type ExtensionCatalog,
  type CatalogEntry
} from '../control/extensions';
import { completedSettings, savedSettings } from '../control/settings';
import type { ControlExtensionApply, ControlExtensionReconcile, ControlHostSettings } from '../control/wire.generated';
import { t } from '../app/locale';
import { leaveModal } from '../ui/modal-surface';
import type { ConfirmDialog } from '../ui/dialog-elements';

interface PluginCommand {
  kind: 'apply' | 'local' | 'setting' | 'reconcile';
  extensionId: string;
  apply: ControlExtensionApply | null;
  setting: ControlHostSettings | null;
  reconcile: ControlExtensionReconcile | null;
  journalId: string;
  local?: { candidateId: string; operationId: string; reject: boolean };
}
interface PluginSession {
  pending: PluginCommand | null;
  busy: boolean;
  error: string;
  errorExtensionId: string;
  notice: string;
  retryable: boolean;
}

export class PluginOperations {
  readonly state: PluginSession;
  private readonly instance: string;
  private readonly key: string;
  constructor(private readonly store: AppStore) {
    this.instance = store.state.capabilities!.instanceId;
    this.key = 'extensions/' + this.instance;
    if (!store.drafts.has(this.key))
      store.drafts.set(
        this.key,
        reactive({ pending: null, busy: false, error: '', errorExtensionId: '', notice: '', retryable: false })
      );
    this.state = store.drafts.get(this.key) as unknown as PluginSession;
  }
  private current(): boolean {
    return this.store.state.capabilities?.instanceId === this.instance;
  }
  private mark(): void {
    if (this.state.pending) this.store.dirty.add(this.key);
    else this.store.dirty.delete(this.key);
  }
  private finish(notice: string): void {
    this.state.pending = null;
    this.state.error = '';
    this.state.errorExtensionId = '';
    this.state.notice = notice;
    this.state.retryable = false;
    this.mark();
  }
  private failed(reason: unknown): void {
    this.state.error = reason instanceof Error ? reason.message : '插件操作失败。';
  }
  async apply(
    item: CatalogEntry | ExtensionState,
    action: 'install' | 'upgrade' | 'remove',
    installed: ExtensionState | undefined,
    catalog: ExtensionCatalog | null
  ): Promise<void> {
    await this.applyCommand(item, action, installed, catalog, this.store.client.authoritySignal, true);
  }

  async upgradeAll(items: readonly { candidate: CatalogEntry; installed: ExtensionState }[],
    catalog: ExtensionCatalog, visible: () => boolean): Promise<void> {
    const authority = this.store.client.authoritySignal;
    const ready = () => this.current() && !authority.aborted && visible() && this.store.can('extensions.write');
    let started = false;
    try {
      for (const item of items) {
        if (!ready()) break;
        if (started) await this.store.refreshSettings(undefined, authority, false);
        if (!ready()) break;
        started = true;
        if (!await this.applyCommand(item.candidate, 'upgrade', item.installed, catalog, authority, false)) break;
      }
    } catch (reason) {
      if (this.current() && !authority.aborted) this.failed(reason);
    } finally {
      if (started && this.current() && !authority.aborted) {
        try { await this.store.refresh(authority); }
        catch (reason) { if (!authority.aborted) this.store.report(reason); }
      }
    }
  }

  private async applyCommand(
    item: CatalogEntry | ExtensionState,
    action: 'install' | 'upgrade' | 'remove',
    installed: ExtensionState | undefined,
    catalog: ExtensionCatalog | null,
    authority: AbortSignal,
    refresh: boolean
  ): Promise<boolean> {
    const saved = this.store.state.settings?.saved;
    if (
      !this.current() ||
      authority.aborted ||
      !saved ||
      this.state.busy ||
      this.state.pending ||
      !this.store.can('extensions.write')
    )
      return false;
    const body: ControlExtensionApply = {
      format: 'nexus.control.extension-apply',
      version: 1,
      operationId: createIdentity(),
      command: {
        extensionId: item.extensionId,
        action,
        expectedInstalledRevision: installed?.installedRevision || 0,
        expectedSettingsRevision: saved.revision,
        catalog: action === 'remove' ? null : copyDraft(catalog?.identity),
        candidate: action === 'remove' ? null : copyDraft(item)
      }
    };
    this.state.pending = {
      kind: 'apply',
      extensionId: item.extensionId,
      apply: body,
      setting: null,
      reconcile: null,
      journalId: ''
    };
    this.state.busy = true;
    this.state.error = '';
    this.state.errorExtensionId = '';
    this.state.notice = '';
    this.mark();
    try {
      const accepted = await this.store.client.write(
        '/control/v1/extensions/apply',
        body,
        (value) => {
          const row = objectValue(value);
          if (row.operationId !== body.operationId || (row.status !== 'accepted' && row.status !== 'completed'))
            throw new TypeError('extension_acceptance_unbound');
          return stringValue(row.journalId);
        },
        body.operationId, authority
      );
      this.state.pending!.journalId = accepted;
      return await this.inspectApply(this.state.pending!, authority, refresh);
    } catch (reason) {
      if (!(reason instanceof ControlFailure && reason.uncertain) && !this.state.pending?.journalId)
        this.state.pending = null;
      this.failed(reason);
      return false;
    } finally {
      this.state.busy = false;
      this.mark();
    }
  }
  async enableLocal(item: LocalExtensionCandidate, reject = false): Promise<void> {
    if (!this.current() || this.state.busy || this.state.pending ||
      (reject ? !item.canReject : item.state !== 'pendingApproval' && item.state !== 'pendingUpdate') ||
      !this.store.can('extensions.write') || !this.store.can('settings.write')) return;
    const authority = this.store.client.authoritySignal;
    const body = { candidateId: item.candidateId, operationId: createIdentity() };
    this.state.pending = { kind: 'local', extensionId: item.extensionId, local: { ...body, reject }, apply: null,
      setting: null, reconcile: null, journalId: '' };
    this.state.busy = true;
    this.state.error = '';
    this.state.errorExtensionId = item.extensionId;
    this.state.notice = '';
    this.mark();
    try {
      const status = await this.store.client.write('/control/v1/extensions/local/' + (reject ? 'reject' : 'enable'), body, value => {
        const result = objectValue(value);
        if (result.operationId !== body.operationId ||
          (reject ? result.status !== 'rejected' : result.status !== 'installed' && result.status !== 'pending'))
          throw new TypeError('extension_acceptance_unbound');
        return result.status;
      }, body.operationId, authority);
      if (status !== 'pending') {
        this.finish('插件操作已完成。');
        if (this.current() && !authority.aborted) await this.store.refresh(authority);
      }
    } catch (reason) {
      if (!(reason instanceof ControlFailure && reason.uncertain)) this.state.pending = null;
      this.state.errorExtensionId = item.extensionId;
      this.failed(reason);
    } finally {
      this.state.busy = false;
      this.mark();
    }
  }
  private async inspectApply(pending: PluginCommand, authority: AbortSignal, refresh: boolean): Promise<boolean> {
    const body = pending.apply;
    const operationId = pending.local?.operationId ?? body!.operationId;
    const result = await this.store.client.read(
      '/control/v1/extensions/operations/' + operationId,
      objectValue, authority
    );
    const operation = objectValue(result.operation);
    const rejection = pending.local?.reject === true;
    const journal = stringValue(operation.initialJournalId);
    if (
      operation.operationId !== operationId ||
      operation.kind !== (rejection ? 'extension.local.reject' : 'extension.apply') ||
      result.extensionId !== pending.extensionId ||
      (!rejection && (body ? result.action !== body.command.action : result.action !== 'install' && result.action !== 'upgrade')) ||
      !journal || (pending.journalId && journal !== pending.journalId)
    )
      throw new TypeError('extension_operation_unbound');
    pending.journalId = journal;
    if (operation.status !== 'completed') {
      this.state.error = '结果待确认';
      return false;
    }
    if (
      result.phase !== 'committed' ||
      (rejection ? result.outcome !== 'rejected' :
        !['installed', 'removed', 'originalRestored', 'notExecuted'].includes(String(result.outcome)))
    )
      throw new TypeError('extension_completion_invalid');
    if (result.outcome === 'installed' || result.outcome === 'removed') {
      if (
        (result.outcome === 'removed') !== (body?.command.action === 'remove') ||
        (body && integerValue(result.resultInstalledRevision) !== body.command.expectedInstalledRevision + 1) ||
        (!body && integerValue(result.resultInstalledRevision) < 1) ||
        result.resultIsInstalled !== (result.outcome === 'installed')
      )
        throw new TypeError('extension_revision_unbound');
    }
    if (authority.aborted || this.state.pending !== pending) return false;
    this.finish(
      result.outcome === 'originalRestored'
        ? '插件操作未完成，原版本已恢复。'
        : result.outcome === 'notExecuted'
          ? '插件操作未执行。'
          : '插件操作已完成。'
    );
    if (refresh && this.current()) await this.store.refresh(authority);
    return result.outcome === 'installed' || result.outcome === 'removed';
  }
  async enable(item: ExtensionState): Promise<ExtensionDirectory | undefined> {
    const saved = this.store.state.settings?.saved;
    if (
      !this.current() ||
      !saved ||
      this.state.busy ||
      this.state.pending ||
      !this.store.can('extensions.write') ||
      !this.store.can('settings.write')
    )
      return;
    const values = copyDraft(saved.values);
    const body: ControlHostSettings = {
      format: 'nexus.control.host-settings',
      version: 1,
      operationId: createIdentity(),
      expectedRevision: saved.revision,
      values: {
        ...values,
        extensions: [
          ...values.extensions.filter((value) => value.extensionId !== item.extensionId),
          { extensionId: item.extensionId, enabled: !item.desiredEnabled }
        ].sort((left, right) => left.extensionId < right.extensionId ? -1 : left.extensionId > right.extensionId ? 1 : 0)
      }
    };
    this.state.pending = {
      kind: 'setting',
      extensionId: item.extensionId,
      apply: null,
      setting: body,
      reconcile: {
        extensionId: item.extensionId,
        expectedInstalledRevision: item.installedRevision,
        expectedSettingsRevision: saved.revision + 1
      },
      journalId: ''
    };
    const pending = this.state.pending;
    const authority = this.store.client.authoritySignal;
    this.state.busy = true;
    this.state.error = '';
    this.state.errorExtensionId = '';
    this.state.notice = '';
    this.mark();
    try {
      await this.store.client.write(
        '/control/v1/settings',
        body,
        (value) => savedSettings(value, body),
        body.operationId, authority
      );
      pending.kind = 'reconcile';
      if (this.current() && !authority.aborted)
        return await this.reconcile(pending, authority, pending.reconcile!.expectedSettingsRevision);
    } catch (reason) {
      if (pending.kind === 'setting' && !(reason instanceof ControlFailure && reason.uncertain))
        this.state.pending = null;
      this.failed(reason);
    } finally {
      this.state.busy = false;
      this.mark();
    }
  }
  private async reconcile(pending: PluginCommand, authority: AbortSignal, acceptedSettings?: number): Promise<ExtensionDirectory | undefined> {
    this.state.retryable = false;
    await this.store.client.write('/control/v1/extensions/reconcile', pending.reconcile, (value) => {
      const result = extensionState(value);
      if (
        result.extensionId !== pending.extensionId ||
        result.installedRevision !== pending.reconcile!.expectedInstalledRevision
      )
        throw new TypeError('extension_reconcile_unbound');
      return result;
    }, undefined, authority);
    return this.inspectReconcile(pending, authority, acceptedSettings);
  }
  private async inspectReconcile(pending: PluginCommand, authority: AbortSignal, acceptedSettings?: number): Promise<ExtensionDirectory | undefined> {
    if (!this.current() || authority.aborted || this.state.pending !== pending) return;
    this.state.retryable = false;
    const command = pending.reconcile!;
    const [saved, result] = await Promise.all([
      this.store.refreshSettings(acceptedSettings, authority, false),
      this.store.client.read('/control/v1/extensions', extensionList, authority)
    ]);
    if (!this.current() || authority.aborted || this.state.pending !== pending) return;
    const current = result.items.find((item) => item.extensionId === pending.extensionId);
    const enabled = pending.setting!.values.extensions.find(
      (item) => item.extensionId === pending.extensionId
    )!.enabled;
    if (
      !current ||
      current.installedRevision !== command.expectedInstalledRevision ||
      saved.revision < command.expectedSettingsRevision
    )
      throw new TypeError('extension_target_changed');
    if (current.desiredEnabled === enabled && (enabled ? !!current.activationId : !current.activationId)) {
      this.finish('插件状态已更新。');
      return result;
    }
    // Reconciliation has no durable operation ID; only an explicit retry may repeat an unresolved activation.
    this.state.retryable = saved.revision === command.expectedSettingsRevision &&
      saved.values.extensions.some(item => item.extensionId === pending.extensionId && item.enabled === enabled);
    this.state.error = current.unavailableReason || '偏好已保存，运行状态尚未确认。';
    return result;
  }
  async inspect(): Promise<ExtensionDirectory | undefined> {
    const pending = this.state.pending;
    if (!this.current() || !pending || this.state.busy || !this.store.can('operations.read')) return;
    const authority = this.store.client.authoritySignal;
    this.state.busy = true;
    try {
      if (pending.kind === 'apply' || pending.kind === 'local') await this.inspectApply(pending, authority, true);
      else {
        if (pending.kind === 'setting') {
          const operation = await this.store.client.read(
            '/control/v1/operations/' + pending.setting!.operationId,
            objectValue, authority
          );
          if (!this.current() || authority.aborted || this.state.pending !== pending) return;
          if (!completedSettings(operation, pending.setting!))
            throw new TypeError('settings_operation_unbound');
          pending.kind = 'reconcile';
        }
        return await this.inspectReconcile(pending, authority);
      }
    } catch (reason) {
      this.failed(reason);
    } finally {
      this.state.busy = false;
      this.mark();
    }
  }
  async retry(): Promise<ExtensionDirectory | undefined> {
    const pending = this.state.pending;
    if (
      !this.current() ||
      !pending ||
      pending.kind !== 'reconcile' ||
      !this.state.retryable ||
      this.state.busy ||
      !this.store.can('extensions.write')
    )
      return;
    const authority = this.store.client.authoritySignal;
    this.state.busy = true;
    try {
      const result = await this.inspectReconcile(pending, authority);
      if (this.current() && !authority.aborted && this.state.pending === pending && this.state.retryable)
        return await this.reconcile(pending, authority);
      return result;
    } catch (reason) {
      this.failed(reason);
    } finally {
      this.state.busy = false;
      this.mark();
    }
  }
}

let pending: Promise<boolean> | undefined;
export function confirmAction(message: string, signal: AbortSignal | undefined,
  options: { title?: string; confirmLabel?: string }): Promise<boolean> {
  if (pending || signal?.aborted) return Promise.resolve(false);
  pending = new Promise<boolean>((resolve) => {
    const dialog = document.createElement('nexus-confirm-dialog') as ConfirmDialog;
    Object.assign(dialog, { open: true, title: options.title || t('确认'), message, confirmLabel: options.confirmLabel || '' });
    const scope = new AbortController();
    const finish = (value: boolean): void => {
      if (scope.signal.aborted) return;
      scope.abort();
      leaveModal(dialog, () => {
        dialog.remove();
        resolve(value);
      });
    };
    dialog.addEventListener('nexus-confirm', () => finish(true), { signal: scope.signal });
    dialog.addEventListener('nexus-cancel', () => finish(false), { signal: scope.signal });
    dialog.addEventListener('nexus-close', () => finish(false), { signal: scope.signal });
    window.addEventListener('hashchange', () => finish(false), { signal: scope.signal });
    signal?.addEventListener('abort', () => finish(false), { once: true, signal: scope.signal });
    document.body.append(dialog);
  }).finally(() => {
    pending = undefined;
  });
  return pending;
}
