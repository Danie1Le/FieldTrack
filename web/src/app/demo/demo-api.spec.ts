import { HttpClient, HttpErrorResponse, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { firstValueFrom } from 'rxjs';
import { Alert, LiveAsset, Reading } from '../control-room/live';
import { BrowserSimulator } from './browser-simulator';
import { demoApi } from './demo-api';

const start = Date.parse('2026-12-01T12:00:00Z');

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

  it('answers an Asset by id, and 404 for an unknown one', async () => {
    expect(await get('/api/assets/trk-001')).toEqual({ id: 'trk-001', name: 'Haul truck 1', type: 'Truck', assetGroupId: 'haul-fleet', archived: false });
    expect(await refusal(get('/api/assets/nope'))).toEqual([404, 'No Asset has this id.']);
    expect(await refusal(get('/api/assets/nope/readings', { from: '2026-12-01T00:00:00Z', to: '2026-12-02T00:00:00Z' }))).toEqual([404, 'No Asset has this id.']);
  });

  it('answers the Readings of a range by Device time, thinned to thinTo keeping the first and last', async () => {
    const range = { from: new Date(start + 5_000).toISOString(), to: new Date(start + 10_000).toISOString() };

    const all = await get<Reading[]>('/api/assets/trk-001/readings', range);
    expect(all.map((r) => r.sequenceNumber)).toEqual([5, 6, 7, 8, 9]);
    const thinned = await get<Reading[]>('/api/assets/trk-001/readings', { ...range, thinTo: 3 });
    expect(thinned.map((r) => r.sequenceNumber)).toEqual([5, 7, 9]);
    expect(await get<Reading[]>('/api/assets/trk-001/readings', { from: '2027-01-01T00:00:00Z', to: '2027-01-02T00:00:00Z' })).toEqual([]);
    // The Asset page's default 24 h: generated history plus the live Readings, thinned as it asks.
    const day = { from: new Date(start + 20_000 - 86_400_000).toISOString(), to: new Date(start + 20_000).toISOString(), thinTo: 1500 };
    const replay = await get<Reading[]>('/api/assets/trk-001/readings', day);
    // History from its second minute (the first is before the range), then the 20 live Readings: under 1500, so not thinned.
    expect(replay).toHaveLength(1439 + 20);
    expect(replay[0].boot).toBe(1);
    expect(replay.at(-1)).toMatchObject({ boot: 2, sequenceNumber: 19 });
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
