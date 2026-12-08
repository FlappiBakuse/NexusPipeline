import { ControlClient, ControlFailure } from '../control/client';
import {
  automation,
  settings,
  status,
  type AutomationSnapshot,
  type Capabilities,
  type SettingsSnapshot,
  type HostStatus
} from '../control/models';
import type { ControlAutomationChange, ControlAutomationReorder } from '../control/wire.generated';
import { acceptedCatalogRevision } from '../control/automation';
import { interfaceSnapshot, type InterfaceSnapshot } from '../control/interface';
import type { EventSnapshot } from '../control/event-feed';
import type { InterfaceChanges } from './interface-changes';
import { abortable } from '../control/control-reads';
import { shallowReactive } from 'vue';
import type { AppRoute } from './navigation';
import type { DebugState } from '../control/debug';

export type SnapshotRevisions = { catalog: number; settings: number; appearance: number; mutation: number };
export type SnapshotReads = { settings: number; status: number };
export class SnapshotStreamChanged extends Error {
  constructor() { super('event_stream_changed'); }
}
type ReadPlan = { automation: boolean; settings: boolean; status: boolean; interface: boolean };
type Domain = keyof ReadPlan;
type PendingSnapshot = {
  revision: number | undefined;
  authority: AbortSignal;
  controller: AbortController;
  signal: AbortSignal;
  ticket: number;
  work: Promise<void>;
  owners: number;
  settled: boolean;
};
const revision = (value: unknown): number | null =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : null;

export class HostSnapshots {
  private stream = '';
  private statusMutation = -1;
  private runtimeSettingsRevision = -1;
  private readonly reads = { automation: 0, settings: 0, status: 0, interface: 0 };
  private readonly committed = { settings: 0, status: 0 };
  private readonly pending = new Map<Domain, PendingSnapshot>();
  private generation = new AbortController();
  private catalogReceipt?: { revision: number; generation: AbortController; authority: AbortSignal; settled: Promise<void> };

  constructor(
    private readonly client: ControlClient,
    private readonly state: HostState,
    private readonly interfaces: InterfaceChanges
  ) {}

  get streamId(): string {
    return this.stream;
  }
  get mutation(): number {
    return this.statusMutation;
  }
  get settingsRead(): number {
    return this.committed.settings;
  }
  get settingsRevision(): number {
    return this.runtimeSettingsRevision;
  }
  get statusRead(): number {
    return this.committed.status;
  }

  revisions(snapshot: EventSnapshot): SnapshotRevisions | null {
    const data = snapshot.state;
    const catalog = revision(data.catalogRevision),
      saved = revision(data.settingsRevision);
    const appearance = revision(data.interfaceRevision),
      mutation = revision(data.mutationSequence);
    return catalog === null || saved === null || appearance === null || mutation === null
      ? null
      : { catalog, settings: saved, appearance, mutation };
  }

  aligned(value: SnapshotRevisions | null): boolean {
    return !Object.values(this.missing(value)).some(Boolean);
  }

  missing(target: SnapshotRevisions | null, exact = false): ReadPlan {
    const behind = (current: number | undefined, expected: number | undefined): boolean =>
      current === undefined || (expected !== undefined && (exact ? current !== expected : current < expected));
    return {
      automation: behind(this.state.automation?.catalogRevision, target?.catalog),
      settings: behind(this.state.settings ? this.settingsRevision : undefined, target?.settings),
      status: behind(this.state.status ? this.mutation : undefined, target?.mutation),
      interface: behind(this.state.interface?.revision, target?.appearance)
    };
  }

  observe(snapshot: EventSnapshot): { accepted: boolean; newStream: boolean } {
    const newStream = this.stream !== snapshot.streamId;
    if (!newStream && snapshot.sequence < this.state.revision) return { accepted: false, newStream: false };
    if (!newStream && snapshot.sequence === this.state.revision) return { accepted: true, newStream: false };
    if (newStream) this.client.invalidatePrepared();
    else this.client.invalidateSnapshotPreparations();
    this.stream = snapshot.streamId;
    this.state.eventStreamId = snapshot.streamId;
    this.state.revision = snapshot.sequence;
    this.state.events = snapshot.state;
    if (newStream) {
      this.endGeneration(new SnapshotStreamChanged());
      this.statusMutation = -1;
      this.runtimeSettingsRevision = -1;
    }
    return { accepted: true, newStream };
  }

  async read(plan: ReadPlan, signal?: AbortSignal, target?: Partial<SnapshotRevisions> | null): Promise<SnapshotReads> {
    signal?.throwIfAborted();
    const work: Promise<void>[] = [];
    const issued = { settings: 0, status: 0 };
    const add = (domain: Domain, revision: number | undefined, read: (ticket: number, owner: AbortSignal) => Promise<void>) => {
      const request = this.acquire(domain, revision, read);
      work.push(this.join(request, signal));
      return request.ticket;
    };
    if (plan.automation) add('automation', target?.catalog, (ticket, owner) => this.readAutomation(ticket, owner, target?.catalog));
    if (plan.settings) issued.settings = add('settings', target?.settings, (ticket, owner) => this.readSettings(ticket, owner, false));
    if (plan.status) issued.status = add('status', target?.mutation, (ticket, owner) => this.readStatus(ticket, owner, target?.mutation));
    if (plan.interface) add('interface', target?.appearance, (ticket, owner) => this.readInterface(ticket, owner));
    await Promise.all(work);
    signal?.throwIfAborted();
    return issued;
  }

  async refresh(signal?: AbortSignal): Promise<void> {
    await this.read({ automation: true, settings: true, status: true, interface: true }, signal);
  }

  async writeCatalog(body: ControlAutomationChange | ControlAutomationReorder, authority: AbortSignal): Promise<void> {
    const baseline = this.state.automation, access = this.state.capabilities, generation = this.generation;
    const reorder = body.format === 'nexus.control.automation-reorder';
    const path = reorder ? '/control/v1/automation/reorder' : '/control/v1/automation/change';
    const write = this.client.write(path, body, value => acceptedCatalogRevision(value, body), body.operationId, authority);
    const rename = !reorder && body.users.length === 1 && body.users[0]!.expectedRevision > 0 &&
      !body.roots.length && !body.scripts.length && !body.bindings.length && !body.queues.length && !body.schedules.length && !body.removed.length;
    if ((!reorder && !rename) || !baseline || baseline.catalogRevision !== body.expectedCatalogRevision ||
        !access?.capabilities.includes('automation.read')) { await write; return; }
    const work = write.then(accepted => {
      authority.throwIfAborted();
      if (!baseline || baseline.catalogRevision !== body.expectedCatalogRevision || this.state.automation !== baseline ||
          this.state.capabilities !== access || !access?.capabilities.includes('automation.read') ||
          this.generation !== generation || (revision(this.state.events?.catalogRevision) ?? 0) > accepted) return;
      if (body.format === 'nexus.control.automation-reorder') {
        this.publishOrder(baseline, body, accepted);
      } else {
        const change = body.users[0]!, row = baseline.bundle.users.find(user => user.id === change.value.id);
        const previous = baseline.revisions.find(item => item.kind === 'user' && item.id === change.value.id);
        if (!row || previous?.revision !== change.expectedRevision ||
            JSON.stringify({ ...row, name: change.value.name }) !== JSON.stringify(change.value)) return;
        this.state.automation = { ...baseline, catalogRevision: accepted, bundle: { ...baseline.bundle,
          users: baseline.bundle.users.map(user => user === row ? { ...row, name: change.value.name } : user) },
          revisions: baseline.revisions.map(item => item === previous ? { ...previous, revision: previous.revision + 1 } : item) };
      }
    });
    const receipt = { revision: body.expectedCatalogRevision + 1, authority, generation, settled: work.then(() => {}, () => {}) };
    this.catalogReceipt = receipt;
    try { await work; } finally { if (this.catalogReceipt === receipt) this.catalogReceipt = undefined; }
  }

  private publishOrder(baseline: AutomationSnapshot, body: ControlAutomationReorder, accepted: number): void {
    if (body.kind === 'emulatorGroup' || body.kind === 'emulatorInstance') return;
    const field = ({ script: 'scripts', user: 'users', queue: 'queues' } as const)[body.kind];
    const rows = baseline.bundle[field];
    const byId = new Map(rows.map(row => [row.id, row] as const));
    const members = new Set(body.ids);
    const revisions = baseline.revisions.filter(row => row.kind === body.kind);
    if (members.size !== rows.length || members.size !== body.ids.length || revisions.length !== members.size ||
        !body.ids.every(id => byId.has(id)) || !revisions.every(row => members.has(row.id))) return;
    const reordered = body.ids.map((id, order) => {
      const row = byId.get(id)!;
      return row.order === order ? row : { ...row, order };
    });
    this.state.automation = { ...baseline, catalogRevision: accepted, bundle: { ...baseline.bundle, [field]: reordered },
      revisions: baseline.revisions.map(row => row.kind === body.kind ? { ...row, revision: row.revision + 1 } : row) };
  }

  async refreshCatalog(accepted: number, signal?: AbortSignal): Promise<void> {
    const target = () => Math.max(accepted, revision(this.state.events?.catalogRevision) ?? 0);
    const current = () => this.state.automation?.catalogRevision ?? -1;
    for (let attempt = 0; attempt < 2 && current() < target(); attempt++) {
      await this.read({ automation: true, settings: false, status: false, interface: false }, signal, { catalog: target() });
    }
    signal?.throwIfAborted();
    if (current() < target()) throw new Error('event_state_changed');
  }

  async refreshSettings(accepted: number | undefined, signal: AbortSignal | undefined, refreshStartup: boolean): Promise<NonNullable<HostState['settings']>['saved']> {
    const plan = { automation: false, settings: true, status: false, interface: false };
    const target = () => Math.max(accepted ?? 0, revision(this.state.events?.settingsRevision) ?? 0);
    let issued = 0;
    if (refreshStartup) {
      const request = this.acquire('settings', undefined, (ticket, owner) => this.readSettings(ticket, owner, true));
      await this.join(request, signal);
      issued = request.ticket;
    } else if (accepted === undefined) issued = (await this.read(plan, signal)).settings;
    const fresh = () => this.settingsRead >= issued && this.settingsRevision >= target();
    for (let attempt = 0; attempt < 2 && !fresh(); attempt++)
      await this.read(plan, signal, { settings: target() });
    signal?.throwIfAborted();
    if (!fresh() || !this.state.settings) throw new Error('event_state_changed');
    return this.state.settings.saved;
  }

  reset(): void {
    this.endGeneration();
    this.reads.automation++;
    this.reads.settings++;
    this.reads.status++;
    this.reads.interface++;
    this.committed.settings = 0;
    this.committed.status = 0;
    this.stream = '';
    this.state.eventStreamId = '';
    this.statusMutation = -1;
    this.runtimeSettingsRevision = -1;
    this.state.revision = 0;
    this.state.events = null;
    this.state.automation = null;
    this.state.settings = null;
    this.state.status = null;
    this.state.interface = null;
  }

  private endGeneration(reason?: unknown): void {
    this.generation.abort(reason);
    this.generation = new AbortController();
    this.pending.clear();
  }

  private acquire(domain: Domain, revision: number | undefined,
    read: (ticket: number, signal: AbortSignal) => Promise<void>): PendingSnapshot {
    const authority = this.client.authoritySignal;
    const current = this.pending.get(domain);
    if (revision !== undefined && current?.revision === revision && current.authority === authority && !current.signal.aborted)
      return current;
    const controller = new AbortController();
    const signal = AbortSignal.any([controller.signal, authority, this.generation.signal]);
    const ticket = ++this.reads[domain];
    const work = read(ticket, signal);
    const request: PendingSnapshot = { revision, authority, controller, signal, ticket, work, owners: 0, settled: false };
    this.pending.set(domain, request);
    const finish = () => {
      request.settled = true;
      if (this.pending.get(domain) === request) this.pending.delete(domain);
    };
    void work.then(finish, finish);
    return request;
  }

  private async join(request: PendingSnapshot, owner?: AbortSignal): Promise<void> {
    request.owners++;
    let released = false;
    const release = () => {
      if (released) return;
      released = true;
      if (--request.owners === 0 && !request.settled) request.controller.abort();
    };
    owner?.addEventListener('abort', release, { once: true });
    if (owner?.aborted) release();
    try {
      const signal = owner ? AbortSignal.any([owner, request.signal]) : request.signal;
      await abortable(request.work, signal);
      signal.throwIfAborted();
    } finally {
      owner?.removeEventListener('abort', release);
      release();
    }
  }

  private async readAutomation(ticket: number, signal: AbortSignal, target?: number): Promise<void> {
    const receipt = this.catalogReceipt;
    if (receipt && receipt.revision === target && receipt.generation === this.generation &&
        receipt.authority === this.client.authoritySignal) {
      // A feed notification can beat the response for our own write. A failed or superseded write still needs the read.
      await abortable(receipt.settled, signal);
      if ((this.state.automation?.catalogRevision ?? -1) >= receipt.revision) return;
    }
    const value = await this.client.read('/control/v1/automation', automation, signal);
    signal?.throwIfAborted();
    if (
      ticket === this.reads.automation &&
      value.catalogRevision >= (this.state.automation?.catalogRevision ?? -1)
    )
      this.state.automation = value;
  }

  private async readSettings(ticket: number, signal: AbortSignal | undefined, refreshStartup: boolean): Promise<void> {
    const path = refreshStartup ? '/control/v1/settings?refreshStartup=true' : '/control/v1/settings';
    const value = await this.client.read(path, settings, signal);
    signal?.throwIfAborted();
    if (
      ticket === this.reads.settings &&
      value.saved.revision >= (this.state.settings?.saved.revision ?? -1)
    ) {
      this.state.settings = value;
      this.runtimeSettingsRevision = value.saved.revision;
      this.committed.settings = ticket;
    }
  }

  private async readStatus(ticket: number, signal?: AbortSignal, mutation?: number): Promise<void> {
    const value = await this.client.read('/control/v1/status', status, signal);
    signal?.throwIfAborted();
    if (ticket !== this.reads.status) return;
    if (this.state.capabilities && value.instanceId !== this.state.capabilities.instanceId)
      throw new ControlFailure(409, 'control_instance_changed', undefined, undefined, false);
    this.state.status = value;
    this.committed.status = ticket;
    if (mutation !== undefined) this.statusMutation = mutation;
  }

  private async readInterface(ticket: number, signal?: AbortSignal): Promise<void> {
    const value = await this.client.read('/control/v1/settings/interface', interfaceSnapshot, signal);
    signal?.throwIfAborted();
    if (ticket === this.reads.interface) this.interfaces.observe(value);
  }
}

export function createHostState() {
  return shallowReactive({
    page: 'dashboard' as AppRoute,
    visible: !document.hidden,
    busy: false,
    error: '',
    notice: '',
    capabilities: null as Capabilities | null,
    automation: null as AutomationSnapshot | null,
    settings: null as SettingsSnapshot | null,
    status: null as HostStatus | null,
    debug: null as DebugState | null,
    revision: 0,
    preparationRevision: 0,
    uncertainOperation: '',
    feedError: '',
    eventStreamId: '',
    interface: null as InterfaceSnapshot | null,
    events: null as Record<string, unknown> | null
  });
}

export type HostState = ReturnType<typeof createHostState>;
