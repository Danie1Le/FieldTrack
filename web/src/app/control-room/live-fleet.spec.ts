import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../auth/auth';
import { LIVE_HUB, LiveFleet, LiveHubConnection } from './live-fleet';
import { Alert, AlertRule, Geofence, LiveAsset } from './live';

/** Stands in for SignalR's HubConnection: records connects and lets a test fire the client's events. */
class FakeHub implements LiveHubConnection {
  readonly tokens: string[] = [];
  failNextStart = false;
  private readonly handlers = new Map<string, (...args: never[]) => void>();

  constructor(private readonly accessToken: () => Promise<string>) {}

  on(event: string, handler: (pushed: never) => void) {
    this.handlers.set(event, handler);
  }
  onreconnecting(handler: () => void) {
    this.handlers.set('reconnecting', handler);
  }
  onreconnected(handler: () => void) {
    this.handlers.set('reconnected', handler);
  }
  onclose(handler: (error?: Error) => void) {
    this.handlers.set('close', handler);
  }

  async start() {
    // Like the real client, every connect asks for the token anew.
    this.tokens.push(await this.accessToken());
    if (this.failNextStart) {
      this.failNextStart = false;
      throw new Error('Failed to complete negotiation with the server');
    }
  }

  async stop() {
    this.fire('close');
  }

  fire(event: string, ...args: unknown[]) {
    (this.handlers.get(event) as (...a: unknown[]) => void)(...args);
  }
}

const truck = (status: LiveAsset['status'], id = 'truck-1'): LiveAsset => ({
  id,
  name: `Truck ${id}`,
  type: 'Truck',
  assetGroupId: null,
  status,
  lastReceivedAt: null,
  silent: false,
  latest: null,
});

const overheat = (status: Alert['status'], id = 'alert-1', raisedAt = '2026-11-17T10:00:00Z'): Alert => ({
  id,
  alertRuleId: 'rule-1',
  assetId: 'truck-1',
  severity: 'Critical',
  message: 'Engine temp 108.4 °C, above 105',
  status,
  raisedAt,
  resolvedAt: status === 'Resolved' ? '2026-11-17T10:05:00Z' : null,
  resolveReason: status === 'Resolved' ? 'Cleared' : null,
  acknowledgedBy: null,
  acknowledgedAt: null,
  resolvedBy: null,
  note: null,
  latched: false,
  createdAt: raisedAt,
  fromBacklog: false,
});

const depot = (name: string): Geofence => ({
  id: 'geofence-1',
  name,
  kind: 'Inclusion',
  area: { type: 'Polygon', coordinates: [[[-0.13, 51.5], [-0.12, 51.5], [-0.12, 51.51], [-0.13, 51.5]]] },
});

describe('LiveFleet', () => {
  let hub: FakeHub;
  let api: HttpTestingController;
  let fleet: LiveFleet;
  let tokens: string[];

  beforeEach(() => {
    vi.useFakeTimers();
    tokens = ['token-1', 'token-2', 'token-3'];
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        LiveFleet,
        { provide: AuthService, useValue: { accessToken: async () => tokens.shift() ?? null } },
        { provide: LIVE_HUB, useValue: (accessToken: () => Promise<string>) => (hub = new FakeHub(accessToken)) },
      ],
    });
    api = TestBed.inject(HttpTestingController);
    fleet = TestBed.inject(LiveFleet);
  });

  afterEach(() => {
    api.verify();
    vi.useRealTimers();
  });

  /** The reads a (re)connect makes over REST, the Assets first. */
  async function snapshotReads() {
    const assets = await vi.waitFor(() => api.expectOne('/api/assets/live'), { timeout: 5_000 });
    return {
      assets,
      others: [
        api.expectOne('/api/asset-groups'),
        api.expectOne('/api/alert-rules'),
        api.expectOne('/api/alerts?active=true'),
        api.expectOne('/api/alerts?active=false'),
        api.expectOne('/api/geofences'),
      ],
    };
  }

  /** Answers the reads a (re)connect makes over REST. */
  async function serveSnapshot(
    assets: LiveAsset[],
    active: Alert[] = [],
    resolved: Alert[] = [],
    totals?: { active: number; resolved: number },
  ) {
    const reads = await snapshotReads();
    reads.assets.flush(assets);
    const total = (count?: number) => (count === undefined ? {} : { headers: { 'X-Total-Count': `${count}` } });
    const alerts = [
      { body: active, options: total(totals?.active) },
      { body: resolved, options: total(totals?.resolved) },
    ];
    reads.others.forEach((read, i) => read.flush(alerts[i - 2]?.body ?? [], alerts[i - 2]?.options));
    await vi.waitFor(() => expect(fleet.connection()).toBe('live'));
  }

  it('loads the fleet once connected, then applies pushed changes', async () => {
    fleet.start();
    await serveSnapshot([truck('Normal'), truck('Normal', 'truck-2')]);

    hub.fire('AssetsUpdated', [truck('Alerting'), truck('Normal', 'truck-3')]);

    expect(fleet.assets().map((a) => [a.id, a.status])).toEqual([
      ['truck-1', 'Alerting'],
      ['truck-2', 'Normal'],
      ['truck-3', 'Normal'],
    ]);
  });

  it('keeps a push that arrives while the fleet loads over the older snapshot', async () => {
    fleet.start();
    const snapshot = await snapshotReads();

    hub.fire('AssetsUpdated', [truck('Offline')]);
    snapshot.assets.flush([truck('Normal')]);
    snapshot.others.forEach((read) => read.flush([]));
    await vi.waitFor(() => expect(fleet.connection()).toBe('live'));

    expect(fleet.assets()[0].status).toBe('Offline');
  });

  it('drops an Asset that was Archived or deleted, also over a snapshot loading meanwhile', async () => {
    fleet.start();
    await serveSnapshot([truck('Normal'), truck('Normal', 'truck-2')]);

    hub.fire('AssetsRemoved', ['truck-1']);
    expect(fleet.assets().map((a) => a.id)).toEqual(['truck-2']);

    hub.fire('reconnecting');
    hub.fire('reconnected');
    const snapshot = await snapshotReads();
    hub.fire('AssetsRemoved', ['truck-2']);
    snapshot.assets.flush([truck('Normal', 'truck-2'), truck('Normal', 'truck-3')]);
    snapshot.others.forEach((read) => read.flush([]));
    await vi.waitFor(() => expect(fleet.connection()).toBe('live'));

    expect(fleet.assets().map((a) => a.id)).toEqual(['truck-3']);
  });

  it('reloads the Alert Rules and Asset Groups when either changes', async () => {
    fleet.start();
    await serveSnapshot([truck('Normal')]);
    const rule: AlertRule = {
      id: 'rule-1',
      name: 'Engine overheat',
      kind: 'Threshold',
      assetId: 'truck-1',
      assetGroupId: null,
      severity: 'Critical',
      enabled: true,
      sensor: 'EngineTempC',
      operator: 'GreaterThan',
      threshold: 95,
      hysteresis: 5,
      geofenceId: null,
    };

    hub.fire('AlertRulesChanged');
    api.expectOne('/api/alert-rules').flush([rule]);
    hub.fire('AssetGroupsChanged');
    api.expectOne('/api/asset-groups').flush([{ id: 'group-1', name: 'North yard' }]);

    await vi.waitFor(() => expect(fleet.rules().map((r) => r.threshold)).toEqual([95]));
    await vi.waitFor(() => expect(fleet.groups().map((g) => g.name)).toEqual(['North yard']));
  });

  it('lets two overlapping loads each finish without stopping the hub', async () => {
    fleet.start();
    const first = await snapshotReads();

    hub.fire('reconnected');
    const second = await snapshotReads();

    first.assets.flush([truck('Normal')]);
    first.others.forEach((read) => read.flush([]));
    await vi.waitFor(() => expect(fleet.connection()).toBe('live'));
    second.assets.flush([truck('Offline')]);
    second.others.forEach((read) => read.flush([]));

    await vi.waitFor(() => expect(fleet.assets()[0].status).toBe('Offline'));
    expect(fleet.connection()).toBe('live');
  });

  it('loads Active and Resolved Alerts once connected, then applies raised and updated Alerts', async () => {
    fleet.start();
    await serveSnapshot([truck('Alerting')], [overheat('Open')], [overheat('Resolved', 'alert-0')]);

    hub.fire('AlertRaised', overheat('Open', 'alert-2'));
    hub.fire('AlertUpdated', overheat('Acknowledged'));

    expect(fleet.alerts().map((a) => [a.id, a.status])).toEqual([
      ['alert-1', 'Acknowledged'],
      ['alert-0', 'Resolved'],
      ['alert-2', 'Open'],
    ]);
  });

  it('never moves an Alert back to an earlier status, whatever order its copies arrive in', async () => {
    fleet.start();
    const snapshot = await snapshotReads();

    // Pushed while the snapshot loads; the snapshot was read before it and replays under it.
    hub.fire('AlertUpdated', overheat('Resolved'));
    snapshot.assets.flush([]);
    snapshot.others.forEach((read, i) => read.flush(i === 2 ? [overheat('Acknowledged')] : []));
    await vi.waitFor(() => expect(fleet.connection()).toBe('live'));
    hub.fire('AlertUpdated', overheat('Open'));

    expect(fleet.alerts().map((a) => a.status)).toEqual(['Resolved']);
  });

  describe('when the Active list is cut off', () => {
    // Two rows stand in for the API's 500; three more Active Alerts are older than both.
    const listed = [overheat('Open', 'alert-5', '2026-11-17T10:05:00Z'), overheat('Open', 'alert-4', '2026-11-17T10:04:00Z')];
    const cutOff = (status: Alert['status'], id = 'alert-1') => overheat(status, id, '2026-11-17T10:01:00Z');
    const ids = () => fleet.alerts().map((a) => a.id);

    beforeEach(async () => {
      fleet.start();
      await serveSnapshot([], listed, [overheat('Resolved', 'alert-0')], { active: 5, resolved: 40 });
    });

    it('counts the Active Alerts it did not list, and says how many each list leaves out', () => {
      expect(fleet.activeCount()).toBe(5);
      expect(fleet.activeCutOff()).toBe(3);
      expect(fleet.resolvedCutOff()).toBe(39);
    });

    it('counts an Alert raised live once, however often it is pushed', () => {
      hub.fire('AlertRaised', overheat('Open', 'alert-6', '2026-11-17T10:06:00Z'));
      hub.fire('AlertRaised', overheat('Open', 'alert-6', '2026-11-17T10:06:00Z'));

      expect(fleet.activeCount()).toBe(6);
      expect(ids()).toContain('alert-6');
    });

    it('counts and lists an Alert raised live by an old Reading, as after a Coverage gap', () => {
      hub.fire('AlertRaised', { ...cutOff('Open', 'alert-late'), createdAt: '2026-11-17T10:30:00Z' });

      expect(fleet.activeCount()).toBe(6);
      expect(ids()).toContain('alert-late');
    });

    it('takes a listed Alert off the count when it is Resolved, once', () => {
      hub.fire('AlertUpdated', overheat('Acknowledged', 'alert-5', '2026-11-17T10:05:00Z'));
      expect(fleet.activeCount()).toBe(5);

      hub.fire('AlertUpdated', overheat('Resolved', 'alert-5', '2026-11-17T10:05:00Z'));
      hub.fire('AlertUpdated', overheat('Resolved', 'alert-5', '2026-11-17T10:05:00Z'));

      expect(fleet.activeCount()).toBe(4);
      expect(fleet.activeCutOff()).toBe(3);
    });

    it('takes a cut-off Alert off the count when it is Resolved, once, and shows it in History', () => {
      hub.fire('AlertUpdated', cutOff('Resolved'));
      hub.fire('AlertUpdated', cutOff('Resolved'));

      expect(fleet.activeCount()).toBe(4);
      expect(fleet.activeCutOff()).toBe(2);
      expect(fleet.alerts().find((a) => a.id === 'alert-1')?.status).toBe('Resolved');
    });

    it('keeps a cut-off Alert cut off when it is Acknowledged, or its raise is pushed late', () => {
      hub.fire('AlertUpdated', cutOff('Acknowledged'));
      hub.fire('AlertRaised', cutOff('Open', 'alert-2'));

      expect(fleet.activeCount()).toBe(5);
      expect(ids()).toEqual(['alert-5', 'alert-4', 'alert-0']);
    });

    it('leaves the count alone when an Alert is raised and Resolved in one commit', () => {
      hub.fire('AlertUpdated', overheat('Resolved', 'alert-blip', '2026-11-17T10:07:00Z'));

      expect(fleet.activeCount()).toBe(5);
    });

    it('starts from the new total after a reconnect, with the pushes of that load on top', async () => {
      hub.fire('AlertUpdated', cutOff('Resolved'));
      hub.fire('reconnecting');
      hub.fire('reconnected');
      const reload = await snapshotReads();
      hub.fire('AlertRaised', overheat('Open', 'alert-7', '2026-11-17T10:07:00Z'));
      hub.fire('AlertUpdated', cutOff('Resolved', 'alert-2'));
      reload.assets.flush([]);
      reload.others.forEach((read, i) => (i === 2 ? read.flush(listed, { headers: { 'X-Total-Count': '900' } }) : read.flush([])));
      await vi.waitFor(() => expect(fleet.connection()).toBe('live'));

      expect(fleet.activeCount()).toBe(900);
      expect(fleet.activeCutOff()).toBe(897);
      expect(fleet.resolvedCutOff()).toBe(0);
    });
  });

  it('treats an answer without a total as the whole list', async () => {
    fleet.start();
    await serveSnapshot([], [overheat('Open')]);

    hub.fire('AlertRaised', overheat('Open', 'alert-old', '2026-11-17T09:00:00Z'));

    expect(fleet.activeCount()).toBe(2);
    expect(fleet.activeCutOff()).toBe(0);
    expect(fleet.resolvedCutOff()).toBe(0);
  });

  it('Acknowledges and Resolves through the API and shows the answer before its push arrives', async () => {
    fleet.start();
    await serveSnapshot([], [overheat('Open'), overheat('Open', 'alert-2')]);

    const acknowledged = fleet.acknowledge('alert-1');
    api.expectOne({ method: 'POST', url: '/api/alerts/alert-1/acknowledge' }).flush(overheat('Acknowledged'));
    await acknowledged;
    const resolved = fleet.resolve('alert-2', 'Refuel booked');
    const resolve = api.expectOne({ method: 'POST', url: '/api/alerts/alert-2/resolve' });
    expect(resolve.request.body).toEqual({ note: 'Refuel booked' });
    resolve.flush(overheat('Resolved', 'alert-2'));
    await resolved;

    expect(fleet.alerts().map((a) => a.status)).toEqual(['Acknowledged', 'Resolved']);
  });

  it('keeps an action answer over a snapshot a running load read before the action committed', async () => {
    fleet.start();
    await serveSnapshot([], [overheat('Open')]);
    hub.fire('reconnected');
    const stale = await snapshotReads();

    const acknowledged = fleet.acknowledge('alert-1');
    api.expectOne({ method: 'POST', url: '/api/alerts/alert-1/acknowledge' }).flush(overheat('Acknowledged'));
    await acknowledged;
    stale.assets.flush([]);
    stale.others.forEach((read, i) => read.flush(i === 2 ? [overheat('Open')] : []));
    await vi.advanceTimersByTimeAsync(0);

    expect(fleet.alerts().map((a) => a.status)).toEqual(['Acknowledged']);
  });

  describe('refresh', () => {
    /** Answers one load's reads with this one Asset. */
    async function answer(reads: Awaited<ReturnType<typeof snapshotReads>>, asset: LiveAsset) {
      reads.assets.flush([asset]);
      reads.others.forEach((read) => read.flush([]));
      await vi.advanceTimersByTimeAsync(0);
    }

    it('reads the fleet again while live, keeping what is held and applying pushes at once meanwhile', async () => {
      fleet.start();
      await serveSnapshot([truck('Normal')], [overheat('Open')]);

      fleet.refresh();
      const reads = await snapshotReads();
      expect([fleet.connection(), fleet.assets().length, fleet.activeCount()]).toEqual(['live', 1, 1]);
      hub.fire('AssetsUpdated', [truck('Alerting')]);
      expect(fleet.assets()[0].status).toBe('Alerting');

      reads.assets.flush([truck('Normal'), truck('Offline', 'truck-2')]);
      reads.others.forEach((read, i) => read.flush(i === 2 ? [overheat('Open'), overheat('Open', 'alert-2')] : []));
      await vi.advanceTimersByTimeAsync(0);
      expect(fleet.assets().map((a) => a.status)).toEqual(['Alerting', 'Offline']);
      expect(fleet.activeCount()).toBe(2);
    });

    it('reads nothing before the fleet is live or while the connection is lost: that load is on its way', async () => {
      fleet.start();
      fleet.refresh();
      await serveSnapshot([truck('Normal')]);

      hub.fire('reconnecting');
      fleet.refresh();

      api.expectNone('/api/assets/live');
    });

    it('drops an older read that answers after a newer one, and keeps the pushes since', async () => {
      fleet.start();
      await serveSnapshot([truck('Normal')]);
      fleet.refresh();
      const older = await snapshotReads();
      fleet.refresh();
      const newer = await snapshotReads();

      await answer(newer, truck('Offline'));
      expect(fleet.assets()[0].status).toBe('Offline');
      hub.fire('AssetsUpdated', [truck('Alerting', 'truck-2')]);
      await answer(older, truck('Normal'));

      expect(fleet.assets().map((a) => a.status)).toEqual(['Offline', 'Alerting']);
    });

    it('does not say live when the connection was lost while it read', async () => {
      fleet.start();
      await serveSnapshot([truck('Normal')]);
      fleet.refresh();
      const reads = await snapshotReads();

      hub.fire('reconnecting');
      await answer(reads, truck('Offline'));

      expect(fleet.connection()).toBe('reconnecting');
    });

    it('keeps what is held when a read fails, and reconnects to load again', async () => {
      fleet.start();
      await serveSnapshot([truck('Normal')]);
      fleet.refresh();
      const reads = await snapshotReads();

      reads.assets.flush(null, { status: 500, statusText: 'Server Error' });
      await vi.waitFor(() => expect(fleet.connection()).toBe('reconnecting'));
      expect(fleet.assets()[0].status).toBe('Normal');

      await serveSnapshot([truck('Offline')]);
      expect(fleet.assets()[0].status).toBe('Offline');
    });
  });

  it('reloads the fleet over REST after an automatic reconnect, recovering missed pushes', async () => {
    fleet.start();
    await serveSnapshot([truck('Normal')]);

    hub.fire('reconnecting');
    expect(fleet.connection()).toBe('reconnecting');
    hub.fire('reconnected');
    await serveSnapshot([truck('Offline')]);

    expect(fleet.assets()[0].status).toBe('Offline');
  });

  it('connects again with a fresh access token after the hub closes the connection at token expiry', async () => {
    fleet.start();
    await serveSnapshot([truck('Normal')]);

    hub.fire('close', new Error('Server returned an error on close: Connection closed with an error.'));
    expect(fleet.connection()).toBe('reconnecting');
    await serveSnapshot([truck('Normal')]);

    expect(hub.tokens).toEqual(['token-1', 'token-2']);
  });

  it('keeps trying when a connect fails', async () => {
    fleet.start();
    await serveSnapshot([truck('Normal')]);
    hub.failNextStart = true;

    hub.fire('close');
    await serveSnapshot([truck('Normal')]);

    expect(hub.tokens).toEqual(['token-1', 'token-2', 'token-3']);
  });

  it('loads the Geofences once connected and reloads them when a Geofence changes', async () => {
    fleet.start();
    const reads = await snapshotReads();
    reads.assets.flush([]);
    reads.others.forEach((read, i) => read.flush(i === 4 ? [depot('Depot')] : []));
    await vi.waitFor(() => expect(fleet.connection()).toBe('live'));

    hub.fire('GeofencesChanged');
    api.expectOne('/api/geofences').flush([depot('Yard')]);

    await vi.waitFor(() => expect(fleet.geofences().map((g) => g.name)).toEqual(['Yard']));
  });

  it('is loaded once the Assets and the Geofences are both there, and stays so when the connection is lost', async () => {
    fleet.start();
    const reads = await snapshotReads();
    reads.others.forEach((read) => read.flush([]));
    await vi.advanceTimersByTimeAsync(0);
    expect(fleet.loaded()).toBe(false);

    reads.assets.flush([truck('Normal')]);
    await vi.waitFor(() => expect(fleet.loaded()).toBe(true));
    hub.fire('reconnecting');
    expect(fleet.loaded()).toBe(true);
  });

  it('is not loaded while the Geofences are still on their way, read again for a change during the first load', async () => {
    fleet.start();
    const reads = await snapshotReads();
    hub.fire('GeofencesChanged');
    reads.assets.flush([truck('Normal')]);
    reads.others.forEach((read) => read.flush([]));
    await vi.advanceTimersByTimeAsync(0);
    expect(fleet.loaded()).toBe(false);

    api.expectOne('/api/geofences').flush([depot('Yard')]);
    await vi.waitFor(() => expect(fleet.loaded()).toBe(true));
    expect(fleet.geofences().map((g) => g.name)).toEqual(['Yard']);
  });

  it('keeps the newest Geofence read when two reloads answer out of order', async () => {
    fleet.start();
    await serveSnapshot([]);

    hub.fire('GeofencesChanged');
    hub.fire('GeofencesChanged');
    const [older, newer] = api.match('/api/geofences');
    newer.flush([depot('Yard')]);
    older.flush([depot('Depot')]);
    await vi.advanceTimersByTimeAsync(0);

    expect(fleet.geofences().map((g) => g.name)).toEqual(['Yard']);
  });

  it('stops for good when the page closes', async () => {
    fleet.start();
    await serveSnapshot([truck('Normal')]);

    TestBed.resetTestingModule();
    await vi.advanceTimersByTimeAsync(60_000);

    expect(hub.tokens).toEqual(['token-1']);
  });
});
