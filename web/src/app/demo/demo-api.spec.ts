import { HttpClient, HttpErrorResponse, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { firstValueFrom } from 'rxjs';
import { Alert, LiveAsset, Reading } from '../control-room/live';
import { BrowserSimulator } from './browser-simulator';
import { demoApi } from './demo-api';
import { LatLon, devices } from './fleet';

const start = Date.parse('2026-12-01T12:00:00Z');

/** How far the line drawn through the Readings is from the road, in metres, at ten points between each two Readings. */
function metresOffRoad(readings: Reading[], road: LatLon[]): number[] {
  const flat = ([lat, lon]: LatLon) => [lat * 111_320, lon * 111_320 * Math.cos((road[0][0] * Math.PI) / 180)];
  const corners = road.map(flat);
  const drawn = readings.map((r) => flat([r.latitude, r.longitude]));
  return drawn.slice(1).flatMap((to, i) =>
    Array.from({ length: 10 }, (_, tenth) => {
      const [x, y] = [0, 1].map((c) => drawn[i][c] + ((to[c] - drawn[i][c]) * tenth) / 10);
      return Math.min(
        ...corners.slice(1).map(([bx, by], leg) => {
          const [ax, ay] = corners[leg];
          const along = ((x - ax) * (bx - ax) + (y - ay) * (by - ay)) / ((bx - ax) ** 2 + (by - ay) ** 2);
          const t = Math.min(Math.max(along, 0), 1);
          return Math.hypot(x - ax - t * (bx - ax), y - ay - t * (by - ay));
        }),
      );
    }),
  );
}

describe('demoApi', () => {
  let http: HttpClient;
  let simulator: BrowserSimulator;
  const get = <T>(url: string, params: Record<string, string | number> = {}) => firstValueFrom(http.get<T>(url, { params }));
  const post = <T>(url: string, body: unknown = null) => firstValueFrom(http.post<T>(url, body));
  const refusal = (request: Promise<unknown>) => request.then(() => null, (e: HttpErrorResponse) => [e.status, e.error.detail]);

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(start + 20_000);
    simulator = new BrowserSimulator(start);
    simulator.advanceTo(start + 20_000);
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([demoApi])),
        provideHttpClientTesting(),
        { provide: BrowserSimulator, useValue: simulator },
      ],
    });
    http = TestBed.inject(HttpClient);
  });

  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    vi.useRealTimers();
  });

  it('answers the Control room reads from the simulator', async () => {
    expect((await get<LiveAsset[]>('/api/assets/live')).map((a) => a.name)).toHaveLength(5);
    expect((await get<{ name: string }[]>('/api/asset-groups')).map((g) => g.name)).toEqual(['Haul fleet', 'Power site']);
    expect(await get<{ name: string }[]>('/api/alert-rules')).toHaveLength(5);
    expect((await get<{ name: string }[]>('/api/geofences')).map((g) => g.name)).toEqual(['North yard']);
  });

  it('filters Alerts as the API does: Active, Resolved, or one Asset, newest first', async () => {
    const active = await get<Alert[]>('/api/alerts?active=true');
    expect(active.map((a) => a.message.split(' ')[0])).toEqual(['No', 'Left', 'Engine']);
    expect(await get<Alert[]>('/api/alerts?active=false')).toEqual([]);
    expect((await get<Alert[]>('/api/alerts', { assetId: 'gen-001' })).map((a) => a.assetId)).toEqual(['gen-001']);
  });

  it('returns the newest 500 Alerts by raised time, then id, after filtering, as the API does', async () => {
    const alert = (n: number, raisedAt: number, assetId = 'trk-001') =>
      ({ id: `alert-${n}`, assetId, status: 'Open', raisedAt: new Date(raisedAt).toISOString() }) as Alert;
    // 502 Alerts raised out of order, the first two on another Asset; the two oldest fall off the cap.
    const raised = Array.from({ length: 502 }, (_, n) => alert(n, start + ((n * 7) % 502) * 1000, n < 2 ? 'gen-001' : 'trk-001'));
    vi.spyOn(simulator, 'alerts').mockReturnValue(raised);

    const all = await get<Alert[]>('/api/alerts');
    expect(all).toHaveLength(500);
    expect(all.map((a) => Date.parse(a.raisedAt))).toEqual(Array.from({ length: 500 }, (_, i) => start + (501 - i) * 1000));
    expect(await get<Alert[]>('/api/alerts', { assetId: 'gen-001' })).toHaveLength(2);
    expect(await get<Alert[]>('/api/alerts', { assetId: 'trk-001' })).toHaveLength(500);
    // How many match, listed or not.
    const total = async (params: Record<string, string>) =>
      (await firstValueFrom(http.get('/api/alerts', { params, observe: 'response' }))).headers.get('X-Total-Count');
    expect([await total({}), await total({ assetId: 'gen-001' }), await total({ active: 'false' })]).toEqual(['502', '2', '0']);

    // Equal raised times: the higher id first.
    vi.spyOn(simulator, 'alerts').mockReturnValue([alert(2, start), alert(10, start), alert(9, start)]);
    expect((await get<Alert[]>('/api/alerts')).map((a) => a.id)).toEqual(['alert-10', 'alert-9', 'alert-2']);
  });

  it('answers an Asset by id, and 404 for an unknown one', async () => {
    expect(await get('/api/assets/trk-001')).toEqual({ id: 'trk-001', name: 'Haul truck 1', type: 'Truck', assetGroupId: 'haul-fleet', archived: false });
    expect(await refusal(get('/api/assets/nope'))).toEqual([404, 'No Asset has this id.']);
    expect(await refusal(get('/api/assets/nope/readings', { from: '2026-12-01T00:00:00Z', to: '2026-12-02T00:00:00Z' }))).toEqual([404, 'No Asset has this id.']);
  });

  it('answers the Readings of a range by Device time, from inclusive to exclusive as the API does', async () => {
    const range = { from: new Date(start + 5_000).toISOString(), to: new Date(start + 10_000).toISOString() };

    const all = await get<Reading[]>('/api/assets/trk-001/readings', range);
    expect(all.map((r) => r.sequenceNumber)).toEqual([5, 6, 7, 8, 9]);
    expect(await get<Reading[]>('/api/assets/trk-001/readings', { from: '2027-01-01T00:00:00Z', to: '2027-01-02T00:00:00Z' })).toEqual([]);
    // The Asset page's 24 h: generated history plus the live Readings, thinned as it asks.
    const day = { from: new Date(start + 20_000 - 86_400_000).toISOString(), to: new Date(start + 20_000).toISOString(), thinTo: 1500 };
    const replay = await get<Reading[]>('/api/assets/trk-001/readings', day);
    expect(replay.length).toBeLessThanOrEqual(1500);
    // From its second minute (the first is before the range) to the last live Reading, no step over two minutes.
    expect(replay[0]).toMatchObject({ boot: 1, sequenceNumber: 1 });
    expect(replay.at(-1)).toMatchObject({ boot: 2, sequenceNumber: 19 });
    expect(Math.max(...steps(replay))).toBeLessThanOrEqual(120);
  });

  /** Seconds of Device time from each Reading to the next. */
  const steps = (readings: Reading[]) => readings.slice(1).map((r, i) => (Date.parse(r.deviceTime) - Date.parse(readings[i].deviceTime)) / 1000);

  // Just opened; ten minutes on, when a Reading a second joins the generated ones; and once those fill the hour and it is thinned.
  it.each([20, 600, 1200, 3700])('draws both trucks\' last hour along their roads, %i s after the page loaded', async (seconds) => {
    const now = start + seconds * 1000;
    simulator.advanceTo(now);
    const hour = { from: new Date(now - 3_600_000).toISOString(), to: new Date(now).toISOString(), thinTo: 1500 };

    for (const assetId of ['trk-001', 'trk-002']) {
      const route = await get<Reading[]>(`/api/assets/${assetId}/readings`, hour);
      expect(route.length).toBeLessThanOrEqual(1500);
      expect(Math.max(...steps(route))).toBeLessThanOrEqual(5);
      const off = metresOffRoad(route, devices.find((d) => d.assetId === assetId)!.route!);
      // Corners are cut by less than a haul road's width; on average the line is on the road.
      expect(Math.max(...off)).toBeLessThan(15);
      expect(off.reduce((sum, m) => sum + m, 0) / off.length).toBeLessThan(0.5);
    }
  });

  it('exports a range as the API CSV, built in the page and downloaded from a blob: URL', async () => {
    const blobs: Blob[] = [];
    vi.spyOn(URL, 'createObjectURL').mockImplementation((blob) => (blobs.push(blob as Blob), 'blob:demo/1'));
    const range = { from: new Date(start + 1_000).toISOString(), to: new Date(start + 3_000).toISOString() };

    expect(await post('/api/assets/gen-001/exports', range)).toEqual({ url: 'blob:demo/1', expiresAt: new Date(start + 80_000).toISOString() });
    expect((await blobs[0].text()).split('\n')).toEqual([
      'device_serial,boot,seq,device_time,received_time,lat,lon,speed_kph,engine_temp_c,fuel_pct,vibration_mm_s,battery_v',
      expect.stringMatching(/^GEN-001,2,1,2026-12-01T12:00:01\.000000Z,2026-12-01T12:00:01\.000000Z,45\.5231,-122\.6765,,\d+\.?\d*,\d+\.?\d*,\d+\.?\d*,\d+\.?\d*$/),
      expect.stringMatching(/^GEN-001,2,2,/),
      '',
    ]);
    expect(await refusal(post('/api/assets/nope/exports', range))).toEqual([404, 'No Asset has this id.']);
  });

  it('refuses an export range the API refuses with 400, before it looks the Asset up', async () => {
    const exportOf = (assetId: string, from: string, to: string) =>
      post(`/api/assets/${assetId}/exports`, { from, to }).then(() => null, (e: HttpErrorResponse) => [e.status, e.error.errors]);
    const [from, to] = ['2026-12-01T12:00:00Z', '2026-12-01T13:00:00Z'];
    const problem = { to: ['The range must end after it starts and span at most 31 days; split a longer range into several exports.'] };
    const created = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:demo/1');

    expect(await exportOf('gen-001', from, from)).toEqual([400, problem]);
    expect(await exportOf('gen-001', to, from)).toEqual([400, problem]);
    expect(await exportOf('gen-001', from, '2027-01-01T12:00:01Z')).toEqual([400, problem]);
    expect(await exportOf('nope', from, from)).toEqual([400, problem]);
    expect(created).not.toHaveBeenCalled();
    // The 31-day limit itself is allowed.
    expect(await post('/api/assets/gen-001/exports', { from, to: '2027-01-01T12:00:00Z' })).toMatchObject({ url: 'blob:demo/1' });
  });

  it('thins to the first Reading of each even slice of time, then the last, so a Power-off gap stays a gap', async () => {
    const at = (seconds: number) => ({ sequenceNumber: seconds, deviceTime: new Date(start + seconds * 1000).toISOString() }) as Reading;
    // Seconds 0-4, a Power-off gap, then 100-104.
    vi.spyOn(simulator, 'readings').mockReturnValue([0, 1, 2, 3, 4, 100, 101, 102, 103, 104].map(at));
    const range = { from: new Date(start).toISOString(), to: new Date(start + 200_000).toISOString() };

    // Slices of the 104 s span, 34.67 s each: the middle one holds nothing, so it gives no point.
    expect((await get<Reading[]>('/api/assets/trk-001/readings', { ...range, thinTo: 4 })).map((r) => r.sequenceNumber)).toEqual([0, 100, 104]);
    // Not more than thinTo Readings: nothing is thinned.
    expect((await get<Reading[]>('/api/assets/trk-001/readings', { ...range, thinTo: 10 })).map((r) => r.sequenceNumber)).toHaveLength(10);
    expect((await get<Reading[]>('/api/assets/trk-001/readings', { ...range, thinTo: 2 })).map((r) => r.sequenceNumber)).toEqual([0, 104]);
  });

  it('refuses a Readings range the API refuses with 400, in the API validation shape', async () => {
    const readings = (params: Record<string, string | number>) =>
      get('/api/assets/trk-001/readings', params).then(() => null, (e: HttpErrorResponse) => [e.status, e.error.errors]);
    const [from, to] = ['2026-12-01T12:00:00Z', '2026-12-01T13:00:00Z'];

    expect(await readings({ to })).toEqual([400, { from: ['The from field is required.'] }]);
    expect(await readings({ from })).toEqual([400, { to: ['The to field is required.'] }]);
    expect(await readings({ from: 'soon', to })).toEqual([400, { from: ["The value 'soon' is not valid for from."] }]);
    expect(await readings({ from, to: from })).toEqual([400, { to: ['The range must end after it starts and span at most 31 days.'] }]);
    expect(await readings({ from: to, to: from })).toEqual([400, { to: ['The range must end after it starts and span at most 31 days.'] }]);
    expect(await readings({ from, to: '2027-01-01T12:00:01Z' })).toEqual([400, { to: ['The range must end after it starts and span at most 31 days.'] }]);
    for (const thinTo of [0, 1, 5001]) {
      expect(await readings({ from, to, thinTo })).toEqual([400, { thinTo: ['The field thinTo must be between 2 and 5000.'] }]);
    }
    expect(await readings({ from, to, thinTo: 'many' })).toEqual([400, { thinTo: ["The value 'many' is not valid for thinTo."] }]);
    // Validation comes before the Asset lookup, as in the API.
    expect(await get('/api/assets/nope/readings', { to }).then(() => null, (e: HttpErrorResponse) => e.status)).toBe(400);
    // The limits themselves are allowed.
    expect(await get('/api/assets/trk-001/readings', { from, to: '2027-01-01T12:00:00Z', thinTo: 2 })).toEqual(expect.any(Array));
    expect(await get('/api/assets/trk-001/readings', { from, to, thinTo: 5000 })).toEqual(expect.any(Array));
  });

  it('Acknowledges and Resolves in memory, refusing as the API does', async () => {
    const [overheat] = simulator.alerts();

    expect(await post<Alert>(`/api/alerts/${overheat.id}/acknowledge`)).toMatchObject({ status: 'Acknowledged', acknowledgedBy: 'Demo Operator' });
    expect(await refusal(post(`/api/alerts/${overheat.id}/acknowledge`))).toEqual([409, 'Only an Open Alert can be Acknowledged.']);
    expect(await post<Alert>(`/api/alerts/${overheat.id}/resolve`, { note: 'Coolant topped up' })).toMatchObject({
      status: 'Resolved',
      note: 'Coolant topped up',
      resolvedAt: new Date(start + 20_000).toISOString(),
    });
    expect(await refusal(post(`/api/alerts/${overheat.id}/resolve`, {}))).toEqual([409, 'The Alert is already Resolved.']);
    expect((await refusal(post('/api/alerts/nope/resolve', {})))?.[0]).toBe(404);
  });

  it('signs in and refreshes as the Demo Operator, an Operator', async () => {
    const credentials = await get<{ email: string; password: string }>('/api/auth/demo-operator');
    const tokens = await post<{ accessToken: string; accessTokenExpiresAt: string }>('/api/auth/sign-in', credentials);

    const claims = JSON.parse(atob(tokens.accessToken.split('.')[1].replace(/-/g, '+').replace(/_/g, '/')));
    expect(claims).toMatchObject({ role: 'Operator', name: 'Demo Operator' });
    expect(Date.parse(tokens.accessTokenExpiresAt)).toBe(start + 20_000 + 86_400_000);
    expect(await post('/api/auth/refresh', { refreshToken: 'browser-demo' })).toMatchObject({ refreshToken: 'browser-demo' });
  });

  it('refuses anything else under /api with 404, and leaves other URLs alone', async () => {
    expect((await refusal(post('/api/assets', {})))?.[0]).toBe(404);
    expect((await refusal(post('/api/ask', {})))?.[0]).toBe(404);
    expect((await refusal(get('/api/users')))?.[0]).toBe(404);

    const other = get('/elsewhere.json');
    TestBed.inject(HttpTestingController).expectOne('/elsewhere.json').flush({ passed: true });
    expect(await other).toEqual({ passed: true });
  });
});
