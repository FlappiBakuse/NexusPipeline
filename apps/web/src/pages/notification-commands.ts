import { createIdentity } from '../control/identity';
import { ControlFailure, integerValue, objectValue, type ControlClient } from '../control/client';
import type { ControlNotificationCommandInput, ControlNotificationCommandSecret, ControlNotificationCommand } from '../control/wire.generated';
import { copyDraft } from '../app/editor-drafts';
import { reactive } from 'vue';
import { secretFields, type NotificationCatalog, type SecretField, type SecretState, notificationCatalog, secretStates } from './notification-types';
import type { EditorDraftStore } from '../app/editor-drafts';

const utf8 = new TextEncoder();
export function invalidNotificationFields(input: ControlNotificationCommandInput, taskId: string,
  tasks: NotificationCatalog['tasks']): ('name' | 'remark')[] {
  const invalid: ('name' | 'remark')[] = [];
  const name = input.name.trim();
  if (utf8.encode(name).length > 64 || tasks.some(task => task.id !== taskId &&
      task.name.length === name.length && task.name.toUpperCase() === name.toUpperCase())) invalid.push('name');
  if (utf8.encode(input.remark.trim()).length > 512) invalid.push('remark');
  return invalid;
}

export interface NotificationSession extends Record<string, unknown> {
  draft: ControlNotificationCommandInput;
  baseline: string;
  catalogRevision: number;
  taskRevision: number;
  taskId: string;
  pending: string;
  pendingAction: 'save' | 'test' | '';
  verifiedSave?: string;
  busy: boolean;
  error: string;
  notice: string;
  testResult?: NotificationTestResult;
  conflict: boolean;
}
export class NotificationCommands {
  constructor(
    private readonly port: NotificationEditorPort,
    private readonly session: NotificationSession,
    private readonly credentials: NotificationCredentials,
    private readonly existing: boolean,
    private readonly validate: () => boolean
  ) {}
  private target(operationId: string) {
    return {
      operationId,
      taskId: this.session.taskId,
      expectedCatalogRevision: this.session.catalogRevision,
      expectedTaskRevision: this.session.taskRevision
    };
  }
  private dirty(): boolean {
    return JSON.stringify(this.session.draft) !== this.session.baseline || this.credentials.dirty;
  }
  private clearPending(): void {
    this.session.pending = '';
    this.session.pendingAction = '';
    this.port.markDirty(this.dirty());
  }
  private finishSaved(): boolean {
    if (!this.port.current()) return false;
    this.credentials.clear();
    this.session.baseline = JSON.stringify(this.session.draft);
    this.clearPending();
    this.port.removeDraft('saved');
    return true;
  }
  async save(): Promise<NotificationCatalog | undefined> {
    if (
      !this.port.current() ||
      this.session.busy ||
      this.session.pending ||
      this.session.conflict ||
      !this.credentials.view.ready ||
      !this.port.can('notifications.write')
    )
      return;
    if (!this.validate()) return;
    this.session.busy = true;
    this.session.error = '';
    this.session.notice = '';
    this.session.testResult = undefined;
    const id = createIdentity();
    try {
      const input = copyDraft(this.session.draft);
      const secrets = this.credentials.edits();
      this.session.pending = id;
      this.session.pendingAction = 'save';
      const saved = await this.port.save(this.target(id), input, secrets);
      if (this.finishSaved()) return saved;
    } catch (reason) {
      this.session.error = reason instanceof Error ? reason.message : '保存失败；草稿已保留';
      if (reason instanceof ControlFailure && reason.status === 409) this.session.conflict = true;
      if (!(reason instanceof ControlFailure && reason.uncertain)) this.clearPending();
    } finally {
      this.session.busy = false;
    }
  }
  async test(): Promise<void> {
    if (
      !this.port.current() ||
      !this.existing ||
      this.session.busy ||
      this.session.pending ||
      this.dirty() ||
      !this.port.can('notifications.test')
    ) {
      this.session.notice = '先保存当前修改，再测试已保存的任务。';
      return;
    }
    this.session.busy = true;
    this.session.error = '';
    this.session.notice = '';
    this.session.testResult = undefined;
    const id = createIdentity();
    try {
      this.session.pending = id;
      this.session.pendingAction = 'test';
      await this.port.testSaved(this.target(id));
    } catch (reason) {
      if (this.port.current() && !(reason instanceof ControlFailure && reason.uncertain)) {
        this.session.error = reason instanceof Error ? reason.message : '测试请求失败';
        this.clearPending();
      }
    } finally {
      this.session.busy = false;
    }
  }
  async checkPending(signal: AbortSignal): Promise<NotificationCatalog | false> {
    const { pending, pendingAction } = this.session;
    if (!pending || !pendingAction || this.session.busy || signal.aborted)
      return false;
    if (pendingAction === 'test') {
      await this.checkTest(pending, this.session.taskId, signal);
      return false;
    }
    if (!this.port.can('operations.read')) return false;
    this.session.busy = true;
    try {
      if ((this.session.verifiedSave === pending || await this.port.checkSave(pending)) &&
          this.port.current() && this.port.can('operations.read') && this.session.pending === pending) {
        this.session.verifiedSave = pending;
        if (!this.port.can('notifications.read')) return false;
        const catalog = await this.port.readCatalog(this.port.signal);
        if (!this.port.current() || this.session.pending !== pending || !this.port.can('notifications.read') ||
            catalog.revision < this.session.catalogRevision + 1) return false;
        if (catalog.revision === this.session.catalogRevision + 1 &&
            catalog.tasks.find(task => task.id === this.session.taskId)?.revision !== this.session.taskRevision + 1) return false;
        return this.finishSaved() ? catalog : false;
      } else this.session.notice = '结果待确认';
    } catch {
      this.session.error = '无法确认原通知操作；草稿与操作 ID 已保留。';
    } finally {
      this.session.busy = false;
    }
    return false;
  }

  private async checkTest(operationId: string, taskId: string, signal: AbortSignal): Promise<void> {
    if (!this.port.can('notifications.read')) return;
    const result = await this.port.readTest(operationId, taskId, signal);
    if (signal.aborted || !this.port.can('notifications.read') || this.session.pending !== operationId ||
        this.session.pendingAction !== 'test' || this.session.taskId !== taskId) return;
    if (result.state === 'queued' || result.state === 'sending') return;
    this.session.testResult = result;
    this.clearPending();
  }
}

export class NotificationCredentials {
  readonly view;
  private owner?: AbortController;
  private alive = true;

  constructor(
    private readonly port: Pick<NotificationEditorPort, 'current' | 'readCredentials' | 'drafts'>,
    private readonly taskId: string | undefined,
    private readonly draft: () => ControlNotificationCommandInput,
    private readonly revision: () => number,
    private readonly failed: (message: string) => void
  ) {
    this.view = port.drafts.protect('credentials', () => reactive({
      statuses: [] as SecretState[],
      ready: false,
      modes: Object.fromEntries(secretFields.map((field) => [field, 'keep'])) as Record<
        SecretField,
        'keep' | 'set' | 'clear'
      >,
      values: Object.fromEntries(secretFields.map((field) => [field, ''])) as Record<SecretField, string>
    }), view => {
      for (const field of secretFields) { view.values[field] = ''; view.modes[field] = 'keep'; }
    });
    this.view.ready = !taskId || this.view.ready;
  }

  get shown(): SecretField[] {
    const draft = this.draft();
    if (draft.kind === 'smtp') return ['smtp-password'];
    return [
      'webhook-url',
      'webhook-secret',
      ...(draft.configuration.webhookKind === 'feishu' ? (['feishu-app-secret'] as SecretField[]) : []),
      ...(draft.configuration.webhookKind === 'slack' ? (['slack-bot-token'] as SecretField[]) : [])
    ];
  }

  get dirty(): boolean {
    return secretFields.some((field) => this.view.modes[field] !== 'keep');
  }

  async read(id: string): Promise<void> {
    if (id !== this.taskId || !this.alive || !this.port.current()) return;
    this.owner?.abort();
    this.view.ready = false;
    const owner = new AbortController();
    this.owner = owner;
    try {
      const statuses = await this.port.readCredentials(id, this.revision(), owner.signal);
      owner.signal.throwIfAborted();
      if (this.alive && this.port.current()) {
        this.view.statuses = statuses;
        this.view.ready = true;
      }
    } catch (error) {
      if (!owner.signal.aborted && this.alive && this.port.current()) {
        this.failed(error instanceof Error ? error.message : '凭据状态读取失败');
      }
    }
  }

  edit(field: SecretField, value: string): void {
    this.view.values[field] = value;
    this.view.modes[field] = value ? 'set' : 'keep';
  }


  edits(): ControlNotificationCommandSecret[] {
    return this.shown.flatMap((field) => {
      const disposition = this.view.modes[field];
      if (disposition === 'keep' && !this.taskId) return [];
      if (disposition === 'set' && !this.view.values[field]) throw new Error('缺少新值');
      return [
        {
          field,
          disposition,
          expectedRevision: this.view.statuses.find((item) => item.field === field)?.revision ?? 0,
          ...(disposition === 'set' ? { value: this.view.values[field] } : {})
        }
      ];
    });
  }

  clear(): void {
    for (const field of secretFields) {
      this.view.values[field] = '';
      this.view.modes[field] = 'keep';
    }
  }

  dispose(): void {
    this.alive = false;
    this.owner?.abort();
  }
}

interface NotificationTarget {
  operationId: string;
  taskId: string;
  expectedCatalogRevision: number;
  expectedTaskRevision: number;
}

type EditorAction = 'save' | 'test';
type EditorCapability = 'notifications.read' | 'notifications.write' | 'notifications.test' | 'operations.read';
const route = '/control/v1/notifications';
const testStates = ['queued', 'sending', 'succeeded', 'failed', 'skipped', 'unknown'] as const;
export type NotificationTestResult = {
  state: typeof testStates[number];
  protocolStatusCode: number | null;
  isSimulated?: boolean;
};

function command(action: EditorAction, target: NotificationTarget): ControlNotificationCommand {
  return { format: 'nexus.control.notification-command', version: 1, action, ...target };
}

export function notificationEditorPort(
  store: {
    state: { capabilities: { instanceId: string } | null };
    client: ControlClient;
    can(capability: EditorCapability): boolean;
    drafts: Map<string, Record<string, unknown>>;
    dirty: Set<string>;
    editors: EditorDraftStore;
  },
  instanceId: string,
  draftName: string
) {
  const { client, state, drafts, dirty } = store;
  const key = 'notification/editor/' + instanceId + '/' + draftName;
  const memory = () => store.editors.target(instanceId, 'notification', draftName);
  const editorSignal = store.editors.signal;
  const authority = client.authoritySignal;
  const current = () => state.capabilities?.instanceId === instanceId && !editorSignal.aborted && !authority.aborted;
  return {
    current, signal: authority,
    get drafts() { return memory(); },
    can: (capability: EditorCapability) => current() && store.can(capability),
    readDraft: () => drafts.get(key),
    keepDraft(draft: Record<string, unknown>): void {
      drafts.set(key, draft);
    },
    markDirty(edited: boolean): void {
      if (edited) dirty.add(key);
      else dirty.delete(key);
    },
    removeDraft(reason: 'cancel' | 'saved' | 'disposed'): void {
      memory().settle(reason);
      drafts.delete(key);
      dirty.delete(key);
    },
    readCatalog: (signal: AbortSignal) => client.read(route, notificationCatalog, signal),
    readCredentials(taskId: string, revision: number, signal: AbortSignal) {
      return client.read(route + '/' + taskId + '/credentials', (value) => {
        const row = objectValue(value), fields = secretStates(value);
        if (row.taskId !== taskId || integerValue(row.catalogRevision) < revision ||
            fields.length !== secretFields.length || new Set(fields.map((field) => field.field)).size !== secretFields.length)
          throw new Error('notification_credentials_invalid');
        return fields;
      }, signal);
    },
    save(target: NotificationTarget, input: ControlNotificationCommandInput, secrets: ControlNotificationCommandSecret[]) {
      return client.write(route + '/save', { ...command('save', target), input, secrets }, (value) => {
        const saved = notificationCatalog(value);
        const task = saved.tasks.find((item) => item.id === target.taskId);
        if (saved.revision !== target.expectedCatalogRevision + 1 || task?.revision !== target.expectedTaskRevision + 1)
          throw new TypeError('notification_save_result_unbound');
        return saved;
      }, target.operationId);
    },
    testSaved(target: NotificationTarget) {
      return client.write(route + '/test', command('test', target), (value) => {
        const accepted = objectValue(value);
        if (accepted.operationId !== target.operationId || accepted.taskId !== target.taskId || typeof accepted.isNew !== 'boolean')
          throw new TypeError('notification_test_result_unbound');
      }, target.operationId, authority, 202);
    },
    readTest(operationId: string, taskId: string, signal: AbortSignal) {
      return client.read(route + '/test/' + operationId, (value): NotificationTestResult => {
        const row = objectValue(value);
        const state = testStates.find(item => item === row.state);
        const protocolStatusCode = row.protocolStatusCode === null ? null : integerValue(row.protocolStatusCode);
        const isSimulated = row.isSimulated === true;
        if (Object.keys(row).length !== (isSimulated ? 5 : 4) || row.operationId !== operationId || row.taskId !== taskId || !state ||
            (protocolStatusCode !== null && (protocolStatusCode < 100 || protocolStatusCode > 599)))
          throw new TypeError('notification_test_result_unbound');
        return { state, protocolStatusCode, isSimulated };
      }, AbortSignal.any([signal, authority, editorSignal]));
    },
    async checkSave(id: string): Promise<boolean> {
      const operation = await client.read('/control/v1/operations/' + id, objectValue, authority);
      if (operation.operationId !== id || operation.kind !== 'notification.task.save')
        throw Error('通知操作类型不匹配；草稿已保留。');
      return operation.status === 'completed';
    }
  };
}

export type NotificationEditorPort = ReturnType<typeof notificationEditorPort>;
