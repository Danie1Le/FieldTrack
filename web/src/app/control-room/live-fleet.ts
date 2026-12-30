import { HttpClient } from '@angular/common/http';
import { DestroyRef, Injectable, InjectionToken, WritableSignal, computed, inject, signal } from '@angular/core';
import { HubConnectionBuilder } from '@microsoft/signalr';
import { firstValueFrom } from 'rxjs';
import { AuthService } from '../auth/auth';
import { Alert, AlertRule, AlertStatus, AssetGroup, Geofence, LiveAsset, readAlerts } from './live';

/** The part of SignalR's HubConnection LiveFleet uses; tests fake it at this boundary. */
export interface LiveHubConnection {
  on(event: 'AssetsUpdated', handler: (assets: LiveAsset[]) => void): void;
  on(event: 'AssetsRemoved', handler: (assetIds: string[]) => void): void;
  on(event: 'AlertRaised' | 'AlertUpdated', handler: (alert: Alert) => void): void;
  on(event: 'GeofencesChanged' | 'AlertRulesChanged' | 'AssetGroupsChanged', handler: () => void): void;
  onreconnecting(handler: () => void): void;
  onreconnected(handler: () => void): void;
  onclose(handler: (error?: Error) => void): void;
  start(): Promise<void>;
  stop(): Promise<void>;
}

/** Wait before each retry after a failed connect, the last one repeating. */
const retryDelays = [1_000, 2_000, 5_000, 10_000, 30_000];
const retryDelay = (attempt: number) => retryDelays[Math.min(attempt, retryDelays.length - 1)];

/** An Alert's status only moves forward (a Resolved Alert never reopens), so a copy behind the one held is stale. */
const progress: Record<AlertStatus, number> = { Open: 0, Acknowledged: 1, Resolved: 2 };

/** Builds the connection to the API's live hub; the token factory runs on every connect and reconnect. */
export const LIVE_HUB = new InjectionToken<(accessToken: () => Promise<string>) => LiveHubConnection>('LIVE_HUB', {
  providedIn: 'root',
  factory: () => (accessTokenFactory) =>
    new HubConnectionBuilder()
      .withUrl('/api/hubs/live', { accessTokenFactory })
      .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (r) => retryDelay(r.previousRetryCount) })
      .build(),
});

/**
 * The fleet as the Control room shows it, kept live over SignalR for as long as the user is signed in (SignedInPages).
 * Pushes carry no delivery guarantee (ADR 0005), so every (re)connect and every return to the Control room reloads the
 * fleet over REST. SignalR's automatic reconnect covers a dropped connection; when the connection closes for good (the
 * API closes it when its access token expires, ADR 0002, or reconnecting gave up) this starts a new one, which asks for
 * a fresh token.
 */
@Injectable()
export class LiveFleet {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AuthService);
  private readonly hub = inject(LIVE_HUB)(async () => {
    const token = await this.auth.accessToken();
    if (!token) {
      throw new Error('Signed out');
    }

    return token;
  });
  private stopped = false;
  private failedConnects = 0;
  private retry?: ReturnType<typeof setTimeout>;
  /** One buffer per running load(): pushes that arrive meanwhile, replayed over its snapshot, which may be older than them. */
  private readonly pushedDuringLoads = new Set<(() => void)[]>();
  /** Loads started, and the newest of them applied so far. */
  private loads = 0;
  private appliedLoad = 0;
  /** Where the last load's Active list ends: its oldest raise, and its newest creation. */
  private activeListEnd = { raisedAt: 0, createdAt: 0 };

  readonly assets = signal<LiveAsset[]>([]);
  /** Active and Resolved Alerts, unordered; the Alert feed sorts them. */
  readonly alerts = signal<Alert[]>([]);
  /** Active Alerts too old for the last load's list, which stops at the API's limit; still Active, so still counted. */
  readonly activeCutOff = signal(0);
  /** The same for Resolved Alerts. */
  readonly resolvedCutOff = signal(0);
  /**
   * Every Active Alert, listed or cut off: the one Active count the Control room and the tab title show. It may be off
   * until the next load, by as many Alerts as were Resolved while this load was reading, or when a push comes for a
   * cut-off Alert that was created after every listed one.
   */
  readonly activeCount = computed(() => this.alerts().filter((a) => a.status !== 'Resolved').length + this.activeCutOff());
  readonly groups = signal<AssetGroup[]>([]);
  readonly rules = signal<AlertRule[]>([]);
  readonly geofences = signal<Geofence[]>([]);
  /** The Assets and the Geofences have been read at least once; before that, an empty list may only be on its way. */
  readonly loaded = computed(() => this.assetsRead() && this.geofencesRead());
  private readonly assetsRead = signal(false);
  private readonly geofencesRead = signal(false);
  readonly connection = signal<'connecting' | 'live' | 'reconnecting'>('connecting');

  private readonly loadGroups = this.newestRead('/api/asset-groups', this.groups);
  private readonly loadRules = this.newestRead('/api/alert-rules', this.rules);
  private readonly loadGeofences = this.newestRead('/api/geofences', this.geofences, this.geofencesRead);

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.stopped = true;
      clearTimeout(this.retry);
      void this.hub.stop();
    });
    this.hub.on('AssetsUpdated', (changed) => this.pushed(() => this.merge(changed)));
    this.hub.on('AssetsRemoved', (removed) => this.pushed(() => this.remove(removed)));
    this.hub.on('AlertRaised', (alert) => this.pushed(() => this.mergeAlerts([alert])));
    this.hub.on('AlertUpdated', (alert) => this.pushed(() => this.mergeAlerts([alert])));
    // A failed reload drops the connection, so the reconnect path loads again.
    const reloadOn = (event: 'GeofencesChanged' | 'AlertRulesChanged' | 'AssetGroupsChanged', load: () => Promise<void>) =>
      this.hub.on(event, () => void load().catch(() => this.hub.stop()));
    reloadOn('GeofencesChanged', this.loadGeofences);
    reloadOn('AlertRulesChanged', this.loadRules);
    reloadOn('AssetGroupsChanged', this.loadGroups);
    this.hub.onreconnecting(() => this.connection.set('reconnecting'));
    this.hub.onreconnected(() => void this.load());
    this.hub.onclose(() => {
      this.connection.set('reconnecting');
      this.connectLater();
    });
  }

  /** Connects and loads the fleet; retries until the user signs out or the tab closes. */
  start(): void {
    void this.connect();
  }

  /**
   * Reads the fleet again when it is already live, as pushes can be lost; what is held stays until the answer. Not yet
   * live, or reconnecting, the load on its way does the same.
   */
  refresh(): void {
    if (this.connection() === 'live') {
      void this.load();
    }
  }

  /** Acknowledges an Open Alert as the signed-in user; rejects with the API's error. */
  async acknowledge(alertId: string): Promise<void> {
    this.answered(await firstValueFrom(this.http.post<Alert>(`/api/alerts/${encodeURIComponent(alertId)}/acknowledge`, null)));
  }

  /** Resolves an Active Alert by hand with an optional note; rejects with the API's error. */
  async resolve(alertId: string, note: string): Promise<void> {
    this.answered(await firstValueFrom(this.http.post<Alert>(`/api/alerts/${encodeURIComponent(alertId)}/resolve`, { note })));
  }

  private async connect(): Promise<void> {
    if (this.stopped) {
      return;
    }

    try {
      await this.hub.start();
    } catch {
      this.connectLater();
      return;
    }

    await this.load();
  }

  private connectLater(): void {
    if (!this.stopped) {
      this.retry = setTimeout(() => void this.connect(), retryDelay(this.failedConnects++));
    }
  }

  /** Reads the fleet over REST; on failure drops the connection, so the reconnect path loads again. */
  private async load(): Promise<void> {
    const load = ++this.loads;
    const wasLive = this.connection() === 'live';
    const pushed: (() => void)[] = [];
    this.pushedDuringLoads.add(pushed);
    try {
      const [assets, active, resolved] = await Promise.all([
        firstValueFrom(this.http.get<LiveAsset[]>('/api/assets/live')),
        // Two reads, so a long History cannot crowd Active Alerts out of the API's newest-first limit.
        readAlerts(this.http, { active: true }),
        readAlerts(this.http, { active: false }),
        this.loadGroups(),
        this.loadRules(),
        this.loadGeofences(),
      ]);
      // Older than what a later load already applied.
      if (load < this.appliedLoad) {
        return;
      }
      this.appliedLoad = load;
      this.assets.set(assets);
      this.assetsRead.set(true);
      this.alerts.set([...active.alerts, ...resolved.alerts]);
      this.activeCutOff.set(active.cutOff);
      this.resolvedCutOff.set(resolved.cutOff);
      this.activeListEnd = {
        raisedAt: Math.min(...active.alerts.map((a) => Date.parse(a.raisedAt))),
        createdAt: Math.max(...active.alerts.map((a) => Date.parse(a.createdAt))),
      };
      pushed.forEach((apply) => apply());
      // A refresh leaves the connection as it is: it may have been lost meanwhile.
      if (!wasLive) {
        this.failedConnects = 0;
        this.connection.set('live');
      }
    } catch {
      await this.hub.stop();
    } finally {
      this.pushedDuringLoads.delete(pushed);
    }
  }

  /**
   * Reads a list that its push (GeofencesChanged and the like) only names. The push carries no change to replay, so
   * reads are ordered instead: a read answering after a newer one is dropped, as it may predate the change that the
   * newer one was sent for. `stored` turns true with the first answer kept.
   */
  private newestRead<T>(url: string, into: WritableSignal<T[]>, stored?: WritableSignal<boolean>): () => Promise<void> {
    let reads = 0;
    return async () => {
      const read = ++reads;
      const items = await firstValueFrom(this.http.get<T[]>(url));
      if (read === reads) {
        into.set(items);
        stored?.set(true);
      }
    };
  }

  /**
   * Applies a push now, and again over the snapshot of every load running meanwhile. Before the fleet is live, only
   * over the snapshot: until then there may be no fleet to apply it to.
   */
  private pushed(apply: () => void): void {
    if (this.pushedDuringLoads.size === 0 || this.connection() === 'live') {
      apply();
    }
    this.pushedDuringLoads.forEach((pushed) => pushed.push(apply));
  }

  /** An action's answer: shown now, and replayed over the snapshot of every load running meanwhile (it may predate the action). */
  private answered(alert: Alert): void {
    const apply = () => this.mergeAlerts([alert]);
    apply();
    this.pushedDuringLoads.forEach((pushed) => pushed.push(apply));
  }

  /**
   * Applies Alerts from a push or an Alert action: each replaces its older copy by id, new ones are added. One that the
   * last load cut off gets no row while it is Active, so the list stays the newest Alerts; Resolved, it leaves the
   * Active count and shows in History.
   */
  private mergeAlerts(changed: Alert[]): void {
    const byId = new Map(this.alerts().map((a) => [a.id, a]));
    for (const alert of changed) {
      const held = byId.get(alert.id);
      if (!held && this.wasCutOff(alert)) {
        if (alert.status !== 'Resolved') {
          continue;
        }
        this.activeCutOff.update((count) => count - 1);
      }
      if (!held || progress[alert.status] >= progress[held.status]) {
        byId.set(alert.id, alert);
      }
    }
    this.alerts.set([...byId.values()]);
  }

  /**
   * Whether an Alert without a row is one the last load counted but did not list: raised no later than the oldest row
   * and already created by then. A new Alert can be raised that long ago too, by a Reading from a Coverage gap.
   */
  private wasCutOff(alert: Alert): boolean {
    return (
      this.activeCutOff() > 0 &&
      Date.parse(alert.raisedAt) <= this.activeListEnd.raisedAt &&
      Date.parse(alert.createdAt) <= this.activeListEnd.createdAt
    );
  }

  /** Applies an AssetsRemoved push: Archived or deleted Assets leave the map and the list. */
  private remove(removed: string[]): void {
    const gone = new Set(removed);
    this.assets.set(this.assets().filter((a) => !gone.has(a.id)));
  }

  /** Applies an AssetsUpdated push: changed Assets replace theirs by id, new ones are added. */
  private merge(changed: LiveAsset[]): void {
    const byId = new Map(changed.map((a) => [a.id, a]));
    const kept = this.assets().map((a) => byId.get(a.id) ?? a);
    const known = new Set(kept.map((a) => a.id));
    this.assets.set([...kept, ...changed.filter((a) => !known.has(a.id))]);
  }
}
