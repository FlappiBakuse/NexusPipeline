import { reactive } from 'vue';
import { ControlClient, ControlFailure } from '../control/client.js';
import { interfaceSnapshot, type InterfaceSnapshot, type InterfaceValues } from '../control/interface.js';

type Pending = {
  id: string;
  revision: number;
  values: InterfaceValues;
  state: 'sending' | 'unknown' | 'querying';
  proof?: InterfaceSnapshot;
};
type Change = { pending: Pending | null; error: string };
type State = {
  interface: InterfaceSnapshot | null;
  capabilities: { instanceId: string } | null;
  eventStreamId: string;
  uncertainOperation: string;
  error: string;
  notice?: string;
};

// Keep the event revision from the host. Only presentation fields belong to the browser.
function browserPreferences(instance: string, initial: InterfaceValues, state: State) {
  const key = 'nexus.appearance/' + instance;
  let values: InterfaceValues = { ...initial, pinnedSettings: [], collapsedSettings: [] };
  const cardList = (list: unknown): list is string[] =>
    Array.isArray(list) && list.length <= 512 && list.every(id => typeof id === 'string' && id.length <= 256);
  try {
    const data = localStorage.getItem(key);
    if (data) {
      const saved = JSON.parse(data);
      if (!saved || typeof saved !== 'object') throw new SyntaxError('invalid_browser_preferences');
      if (saved.theme === 'light' || saved.theme === 'dark' || saved.theme === 'system') values.theme = saved.theme;
      if (saved.locale === 'zh-CN' || saved.locale === 'en-US') values.locale = saved.locale;
      if (cardList(saved.dashboardCards) && cardList(saved.dashboardAvailableCards)) {
        values.dashboardCards = saved.dashboardCards;
        values.dashboardAvailableCards = saved.dashboardAvailableCards;
        if (saved.dashboardSizes && typeof saved.dashboardSizes === 'object') {
          const sizes = Object.entries(saved.dashboardSizes);
          if (sizes.length <= 128 && sizes.every(([id, size]) => /^[a-z][a-z0-9.-]{0,95}$/.test(id) &&
            typeof size === 'string' && ['auto', 'small', 'medium', 'large', 'extra'].includes(size)))
            values.dashboardSizes = saved.dashboardSizes;
        }
      }
    }
  } catch (error) {
    if (!(error instanceof DOMException || error instanceof SyntaxError)) throw error;
    state.notice = '无法读取此浏览器的界面偏好。';
  }
  return {
    instance,
    get values() { return values; },
    save(next: InterfaceValues) {
      const { theme, locale, dashboardCards, dashboardAvailableCards = [], dashboardSizes } = next;
      const appearance = { theme, locale, dashboardCards, dashboardAvailableCards, dashboardSizes };
      values = { ...values, ...appearance };
      try { localStorage.setItem(key, JSON.stringify(appearance)); }
      catch (error) {
        if (!(error instanceof DOMException)) throw error;
        state.notice = '浏览器存储不可用，界面偏好仅在当前会话生效。';
      }
      return values;
    }
  };
}

export class InterfaceChanges {
  private preferences?: ReturnType<typeof browserPreferences>;
  constructor(
    private readonly client: ControlClient,
    private readonly state: State
  ) {}

  private readonly commands = reactive(new Map<string, Change>());

  private key(instance: string | undefined): string {
    return 'interface-command/' + instance;
  }
  current(): Change {
    const key = this.key(this.state.capabilities?.instanceId);
    if (!this.commands.has(key)) this.commands.set(key, { pending: null, error: '' });
    return this.commands.get(key)!;
  }

  observe(snapshot: InterfaceSnapshot): void {
    const instance = this.state.capabilities?.instanceId;
    if (this.client.hasBearer && instance) {
      if (this.preferences?.instance !== instance) this.preferences = browserPreferences(instance, snapshot.values, this.state);
      snapshot = { ...snapshot, values: this.preferences.values };
    }
    if (snapshot.revision >= (this.state.interface?.revision ?? -1)) this.state.interface = snapshot;
    const change = this.current(),
      pending = change.pending;
    if (pending && this.matches(snapshot, pending)) {
      pending.proof = snapshot;
      this.accept(change, pending.id);
    }
  }

  async save(values: InterfaceValues, revision: number, id: string): Promise<InterfaceSnapshot> {
    const instance = this.state.capabilities?.instanceId,
      stream = this.state.eventStreamId,
      authority = this.client.authoritySignal,
      change = this.current();
    if (!instance || change.pending) throw new ControlFailure(409, 'interface_change_pending', undefined, undefined, false);
    if (this.client.hasBearer) {
      if (this.preferences?.instance !== instance) this.preferences = browserPreferences(instance, values, this.state);
      const saved = { operationId: id, revision: this.state.interface!.revision, values: this.preferences.save(values) };
      this.state.interface = saved;
      return saved;
    }
    const pending: Pending = {
      id,
      revision,
      values: {
        ...values,
        dashboardCards: [...values.dashboardCards],
        pinnedSettings: [...values.pinnedSettings],
        collapsedSettings: [...values.collapsedSettings]
      },
      state: 'sending'
    };
    change.pending = pending;
    change.error = '';
    try {
      const saved = await this.client.write(
        '/control/v1/settings/interface/change',
        {
          format: 'nexus.control.interface-change',
          version: 1,
          operationId: id,
          expectedRevision: revision,
          values: pending.values
        },
        (response) => {
          const snapshot = interfaceSnapshot(response);
          if (!this.matches(snapshot, pending)) throw new TypeError('interface_result_unbound');
          return snapshot;
        },
        id
      );
      pending.proof = saved;
      this.accept(change, id);
      if (this.state.capabilities?.instanceId === instance && this.state.eventStreamId === stream && !authority.aborted)
        this.observe(saved);
      return saved;
    } catch (reason) {
      if (pending.proof) return pending.proof;
      if (change.pending?.id === id) {
        if (reason instanceof ControlFailure && reason.uncertain) {
          change.pending.state = 'unknown';
          change.error = '界面设置结果待确认，页面将自动更新。';
        } else {
          change.pending = null;
        }
      }
      throw reason;
    }
  }

  async inspect(): Promise<InterfaceSnapshot> {
    const instance = this.state.capabilities?.instanceId,
      stream = this.state.eventStreamId,
      authority = this.client.authoritySignal,
      change = this.current(),
      pending = change.pending;
    if (pending && pending.state !== 'unknown') throw new Error('interface_change_busy');
    if (pending) pending.state = 'querying';
    try {
      const latest = await this.client.read('/control/v1/settings/interface', interfaceSnapshot, authority);
      authority.throwIfAborted();
      if (this.state.capabilities?.instanceId !== instance || this.state.eventStreamId !== stream)
        throw new Error('event_state_changed');
      this.observe(latest);
      if (change.pending) change.error = '尚无法确认原操作；选择与操作编号已保留。';
      return this.state.interface!;
    } finally {
      if (change.pending?.id === pending?.id && change.pending) change.pending.state = 'unknown';
    }
  }

  private matches(value: InterfaceSnapshot, pending: Pending): boolean {
    return (
      value.operationId === pending.id &&
      value.revision === pending.revision + 1 &&
      JSON.stringify(value.values) === JSON.stringify(pending.values)
    );
  }

  private accept(change: Change, id: string): void {
    const pending = change.pending;
    if (pending?.id !== id) return;
    if (pending && this.state.uncertainOperation === pending.id) {
      this.state.uncertainOperation = '';
      this.state.error = '';
    }
    change.pending = null;
    change.error = '';
  }
}
