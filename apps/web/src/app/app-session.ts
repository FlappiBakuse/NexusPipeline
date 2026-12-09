import { ControlClient, ControlFailure } from '../control/client';
import { capabilities, type Capabilities } from '../control/models';
import { EventFeed, eventSnapshot, type EventSnapshot } from '../control/event-feed';
import type { HostState } from './host-snapshots';
import { HostSnapshots, SnapshotStreamChanged, type SnapshotReads, type SnapshotRevisions } from './host-snapshots';
import type { AppRoute } from './navigation';

const sameAccess = (left: Capabilities | null, right: Capabilities): boolean =>
  !!left &&
  left.instanceId === right.instanceId &&
  left.hostVersion === right.hostVersion &&
  left.capabilities.length === right.capabilities.length &&
  right.capabilities.every((capability) => left.capabilities.includes(capability));

export class AppSession {
  private readonly feed: EventFeed;
  private navigationOwner: AbortController | undefined;
  private updateOwner: AbortController | undefined;
  private updateWork: Promise<void> | undefined;
  private stopFeed: (() => void) | undefined;
  private accessRequiresRefresh = false;
  private prepareNewStream = false;
  private pendingRoute: AppRoute | undefined;
  private authority: AbortSignal;

  constructor(
    private readonly client: ControlClient,
    private readonly state: HostState,
    private readonly snapshots: HostSnapshots,
    private readonly report: (error: unknown) => void,
    private readonly readRoute: () => AppRoute
  ) {
    this.authority = client.authoritySignal;
    client.onCredentialRejected(() => this.revokeCredential());
    this.feed = new EventFeed(
      client,
      (error) => {
        this.client.invalidatePrepared();
        this.client.invalidateDirectories();
        state.feedError = error instanceof Error ? error.message : 'connection_lost';
      },
      () => state.capabilities?.instanceId
    );
    document.addEventListener('visibilitychange', this.visibility);
  }

  async navigate(page: AppRoute, preserveLocation: boolean, initialAccess?: Capabilities, signal?: AbortSignal,
    initialSnapshot?: EventSnapshot): Promise<void> {
    this.pendingRoute = page;
    if (!initialAccess && !this.state.capabilities) return;
    this.navigationOwner?.abort();
    const owner = new AbortController();
    this.navigationOwner = owner;
    const scope = AbortSignal.any([owner.signal, this.client.authoritySignal, ...(signal ? [signal] : [])]);
    this.state.busy = true;
    try {
      const { snapshot, access } = await this.readAccess(scope, initialAccess, initialSnapshot);
      scope.throwIfAborted();
      const plan = this.prepare(snapshot, access);
      await this.synchronize(page, snapshot, plan, scope);
      scope.throwIfAborted();
      if (this.navigationOwner !== owner) return;
      this.state.page = page;
      this.accessRequiresRefresh = false;
      if (!preserveLocation && this.readRoute() !== page) history.pushState(null, '', '#/' + page);
      this.pendingRoute = undefined;
      this.state.error = '';
      this.state.sessionDisconnected = false;
      this.prepareCurrentStream();
      if (!this.stopFeed && this.state.automation) this.subscribe();
    } catch (error) {
      if (initialAccess) throw error;
      if (!scope.aborted) {
        this.recordConnectionFailure(error);
        this.report(error);
      }
    } finally {
      if (this.navigationOwner === owner) this.state.busy = false;
    }
  }

  async start(signal?: AbortSignal): Promise<void> {
    const owner = new AbortController();
    const scope = AbortSignal.any([owner.signal, this.client.authoritySignal, ...(signal ? [signal] : [])]);
    try {
      const { snapshot, access } = await this.readAccess(scope);
      scope.throwIfAborted();
      if (snapshot.instanceId !== access.instanceId) throw new ControlFailure(409, 'control_instance_changed', undefined, undefined, false);
      if (this.state.capabilities && this.state.capabilities.instanceId !== access.instanceId)
        this.navigationOwner?.abort();
      if (this.accessChanged(access)) this.changeAccess(access, snapshot.streamId);
      await this.navigate(this.pendingRoute ?? this.readRoute(), !this.pendingRoute, access, scope, snapshot);
    } catch (error) {
      if (!scope.aborted) this.recordConnectionFailure(error);
      owner.abort();
      throw error;
    }
  }

  async reconnectAfterRestart(signal: AbortSignal): Promise<void> {
    signal.throwIfAborted();
    const access = this.state.capabilities;
    if (!access) throw new ControlFailure(409, 'control_instance_changed', undefined, undefined, false);
    this.navigationOwner?.abort();
    this.client.resetFrontendSession();
    this.changeAccess(access);
    await this.start(signal);
    this.state.preparationRevision++;
  }

  dispose(): void {
    this.client.onCredentialRejected();
    this.stop();
    this.client.invalidateDirectories();
    this.snapshots.reset();
    document.removeEventListener('visibilitychange', this.visibility);
  }

  private stop(): void {
    this.stopFeed?.();
    this.stopFeed = undefined;
    this.feed.reset();
    this.navigationOwner?.abort();
    this.updateOwner?.abort();
    this.updateWork = undefined;
    this.prepareNewStream = false;
  }

  private revokeCredential(): void {
    if (!this.client.hasBearer && !(this.client.isRemote && this.state.capabilities)) return;
    this.client.revokeCredential();
    this.stop();
    this.state.credentialRejected = true;
    this.state.sessionDisconnected = false;
    this.state.error = 'access_denied';
    this.state.capabilities = null;
    this.state.feedError = '';
    this.state.notice = '';
    this.snapshots.reset();
  }

  private accessChanged(access: Capabilities): boolean {
    return this.authority !== this.client.authoritySignal || !sameAccess(this.state.capabilities, access);
  }

  private recordConnectionFailure(error: unknown): void {
    if (error instanceof ControlFailure && error.code === 'connection_lost') this.state.sessionDisconnected = true;
  }

  private changeAccess(access: Capabilities, streamId?: string): void {
    const changedStream = !!streamId && !!this.snapshots.streamId && streamId !== this.snapshots.streamId;
    if (changedStream) this.client.resetFrontendSession();
    this.stopFeed?.();
    this.stopFeed = undefined;
    this.feed.reset();
    this.updateOwner?.abort();
    this.updateWork = undefined;
    this.prepareNewStream = changedStream;
    this.client.clearPrepared();
    this.snapshots.reset();
    this.authority = this.client.authoritySignal;
    this.state.capabilities = access;
    this.accessRequiresRefresh = true;
  }

  private observe(snapshot: EventSnapshot) {
    const hadPreviousStream = !!this.snapshots.streamId;
    const observed = this.snapshots.observe(snapshot);
    if (observed.newStream && hadPreviousStream) {
      this.client.resetFrontendSession();
      this.prepareNewStream = true;
    }
    return observed;
  }

  private prepareCurrentStream(): void {
    if (!this.prepareNewStream) return;
    this.prepareNewStream = false;
    this.state.preparationRevision++;
  }

  private async readAccess(signal: AbortSignal, initialAccess?: Capabilities,
    initialSnapshot?: EventSnapshot): Promise<{ snapshot: EventSnapshot; access: Capabilities }> {
    for (let attempt = 0; attempt < 2; attempt++) {
      const before = this.snapshots.streamId;
      const [snapshot, access] = await Promise.all([
        attempt === 0 && initialSnapshot ? Promise.resolve(initialSnapshot) :
          this.client.read('/control/v1/events/snapshot', eventSnapshot, signal),
        attempt === 0 && initialAccess ? Promise.resolve(initialAccess) : this.client.read('/control/v1/capabilities', capabilities, signal)
      ]);
      signal.throwIfAborted();
      if (
        before === this.snapshots.streamId ||
        !this.snapshots.streamId ||
        snapshot.streamId === this.snapshots.streamId
      )
        return { snapshot, access };
    }
    throw new Error('event_state_changed');
  }

  private prepare(
    snapshot: EventSnapshot,
    access: Capabilities
  ): { current: SnapshotRevisions | null; full: boolean } {
    if (
      snapshot.instanceId !== access.instanceId ||
      (this.state.capabilities && access.instanceId !== this.state.capabilities.instanceId)
    )
      throw new ControlFailure(409, 'control_instance_changed', undefined, undefined, false);
    const accessChanged = this.accessChanged(access);
    if (accessChanged) this.changeAccess(access, snapshot.streamId);
    const restart =
      !!this.stopFeed && !!this.snapshots.streamId && this.snapshots.streamId !== snapshot.streamId;
    if (restart) {
      this.stopFeed?.();
      this.stopFeed = undefined;
      this.updateOwner?.abort();
      this.updateWork = undefined;
    }
    const observed = this.observe(snapshot);
    if (restart) this.subscribe();
    const current = this.snapshots.revisions(
      observed.accepted ? snapshot : { ...snapshot, state: this.state.events || {} }
    );
    const full =
      observed.newStream ||
      accessChanged ||
      this.accessRequiresRefresh ||
      !current ||
      !this.state.automation ||
      !this.state.settings ||
      !this.state.status ||
      !this.state.interface;
    return { current, full };
  }

  private async synchronize(
    page: AppRoute,
    snapshot: EventSnapshot,
    plan: { current: SnapshotRevisions | null; full: boolean },
    signal: AbortSignal
  ): Promise<void> {
    try { await this.synchronizeStream(page, snapshot, plan, signal); }
    catch (error) {
      signal.throwIfAborted();
      if (!(error instanceof SnapshotStreamChanged)) throw error;
      await this.synchronizeStream(page, snapshot, { current: this.latest(snapshot), full: true }, signal);
    }
  }

  private async synchronizeStream(
    page: AppRoute,
    snapshot: EventSnapshot,
    plan: { current: SnapshotRevisions | null; full: boolean },
    signal: AbortSignal
  ): Promise<void> {
    const { current, full } = plan;
    const missing = this.snapshots.missing(current, true);
    const forceStatus = page === 'dashboard' || page === 'settings';
    const issued = await this.snapshots.read(
      {
        automation: full || missing.automation,
        settings: full || missing.settings || page === 'settings',
        status: full || missing.status || forceStatus,
        interface: full || missing.interface
      },
      signal,
      current
    );
    for (let attempt = 0; attempt < 2; attempt++) {
      if (this.snapshots.aligned(this.latest(snapshot)) && this.fresh(page, issued)) break;
      if (this.updateWork) await this.updateWork.catch(() => {});
      signal.throwIfAborted();
      const pending = this.latest(snapshot);
      if (this.snapshots.aligned(pending) && this.fresh(page, issued)) break;
      const remaining = this.snapshots.missing(pending);
      await this.snapshots.read(
        {
          automation: !pending || remaining.automation,
          settings: !pending || remaining.settings || (page === 'settings' && this.snapshots.settingsRead < issued.settings),
          status: !pending || remaining.status || (forceStatus && this.snapshots.statusRead < issued.status),
          interface: !pending || remaining.interface
        },
        signal,
        pending
      );
    }
    if (!this.snapshots.aligned(this.latest(snapshot)) || !this.fresh(page, issued))
      throw new Error('event_state_changed');
  }

  private latest(snapshot: EventSnapshot): SnapshotRevisions | null {
    return this.state.events ? this.snapshots.revisions({ ...snapshot, state: this.state.events }) : null;
  }

  private fresh(page: AppRoute, issued: SnapshotReads): boolean {
    return (
      (page !== 'settings' || this.snapshots.settingsRead >= issued.settings) &&
      ((page !== 'dashboard' && page !== 'settings') || this.snapshots.statusRead >= issued.status)
    );
  }

  private subscribe(): void {
    let initial = true;
    this.stopFeed = this.feed.subscribe((snapshot, fresh) => {
      if (this.authority.aborted) return;
      if (snapshot.instanceId !== this.state.capabilities?.instanceId) {
        this.report(new Error('event_instance_changed'));
        return;
      }
      if (!fresh && this.snapshots.streamId && snapshot.streamId !== this.snapshots.streamId) return;
      const observed = this.observe(snapshot);
      if (!observed.accepted) return;
      this.state.feedError = '';
      const previous = this.updateOwner;
      const owner = new AbortController();
      this.updateOwner = owner;
      const current = this.snapshots.revisions(snapshot);
      // Navigation already aligned the first stream snapshot; reconnects still refresh live status.
      const full = (fresh && !initial) || observed.newStream || !current;
      initial = false;
      const missing = this.snapshots.missing(current, true);
      const work = this.snapshots
        .read(
          {
            automation: full || missing.automation,
            settings: full || missing.settings,
            status: full || missing.status,
            interface: full || missing.interface
          },
          owner.signal,
          current
        )
        .then(() => {
          if (!owner.signal.aborted && this.updateOwner === owner) this.prepareCurrentStream();
        });
      previous?.abort();
      this.updateWork = work;
      void work
        .catch((error) => {
          if (!owner.signal.aborted) this.report(error);
        })
        .finally(() => {
          if (this.updateWork === work) this.updateWork = undefined;
        });
    });
  }

  private readonly visibility = (): void => {
    this.state.visible = !document.hidden;
    this.feed.visibility(this.state.visible);
    if (!this.state.visible) {
      this.client.invalidatePrepared();
      this.client.invalidateDirectories();
      this.updateOwner?.abort();
    }
  };
}
