import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthService } from '../auth/auth';
import { BROWSER_DEMO } from '../browser-demo';
import { ControlRoom } from './control-room';
import { LiveAsset } from './live';
import { LiveFleet } from './live-fleet';

describe('ControlRoom', () => {
  const activeCount = signal(0);
  const assets = signal<LiveAsset[]>([]);
  const admin = signal(false);

  beforeEach(() => {
    admin.set(false);
    assets.set([]);
    vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} });
    const fleet = { refresh: () => {}, assets, groups: signal([]), rules: signal([]), geofences: signal([]), alerts: signal([]), activeCount, activeCutOff: signal(0), resolvedCutOff: signal(0), connection: signal('live') };
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: { isAdmin: admin } }, { provide: LiveFleet, useValue: fleet }] });
  });

  afterEach(() => vi.unstubAllGlobals());

  it('counts the Active Alerts on the Alerts tab', async () => {
    activeCount.set(2);
    const fixture = TestBed.createComponent(ControlRoom);
    const tab = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('nav button')].at(-1)!.textContent!.trim();

    await fixture.whenStable();
    expect(tab()).toBe('Alerts 2');

    activeCount.set(1240);
    await fixture.whenStable();
    expect(tab()).toBe('Alerts 1,240');
  });

  it('marks only an Alerting Asset that is silent as Offline too, beside when it was last seen, until a Reading arrives', async () => {
    const lastReceivedAt = new Date(Date.now() - 5 * 60_000).toISOString();
    const asset = (name: string, status: LiveAsset['status'], silent: boolean): LiveAsset =>
      ({ id: name, name, type: 'Truck', assetGroupId: null, status, lastReceivedAt, silent, latest: null });
    const others = [asset('Loud', 'Alerting', false), asset('Quiet', 'Offline', true), asset('Fine', 'Normal', false)];
    const fixture = TestBed.createComponent(ControlRoom);
    const rows = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('tr.asset')].map((row) =>
      [...row.querySelectorAll('td')].slice(0, 2).map((cell) => cell.textContent!.trim().replace(/\s+/g, ' ')));

    assets.set([asset('Both', 'Alerting', true), ...others]);
    await fixture.whenStable();
    expect(rows()).toEqual([['Both Offline', '5 min ago'], ['Loud', '5 min ago'], ['Quiet', '5 min ago'], ['Fine', '5 min ago']]);

    assets.set([asset('Both', 'Alerting', false), ...others]);
    await fixture.whenStable();
    expect(rows()[0]).toEqual(['Both', '5 min ago']);
  });

  it.each([
    ['ends the header with Sign out', null, ['Sign out']],
    ['has no Sign out in the Browser demo, which has no session to leave', { site: { type: 'FeatureCollection', features: [] } }, ['Ask']],
  ])('%s', async (_, browserDemo, buttons) => {
    TestBed.overrideProvider(BROWSER_DEMO, { useValue: browserDemo });
    const fixture = TestBed.createComponent(ControlRoom);
    await fixture.whenStable();

    const header = (fixture.nativeElement as HTMLElement).querySelector('header.bar')!;
    expect([...header.querySelectorAll('button')].map((b) => b.textContent!.trim())).toEqual(buttons);
  });

  it('offers the Geofences page to Admins only', async () => {
    const fixture = TestBed.createComponent(ControlRoom);
    const link = () => (fixture.nativeElement as HTMLElement).querySelector('a[href="/geofences"]');

    await fixture.whenStable();
    expect(link()).toBeNull();

    admin.set(true);
    await fixture.whenStable();
    expect(link()!.textContent!.trim()).toBe('Geofences');
  });

  it('offers the management screens to Admins only', async () => {
    const fixture = TestBed.createComponent(ControlRoom);
    const link = () => (fixture.nativeElement as HTMLElement).querySelector('a[href="/manage"]');

    await fixture.whenStable();
    expect(link()).toBeNull();

    admin.set(true);
    await fixture.whenStable();
    expect(link()!.textContent!.trim()).toBe('Manage');
  });

  it('offers the users page to Admins only', async () => {
    const fixture = TestBed.createComponent(ControlRoom);
    const link = () => (fixture.nativeElement as HTMLElement).querySelector('a[href="/users"]');

    await fixture.whenStable();
    expect(link()).toBeNull();

    admin.set(true);
    await fixture.whenStable();
    expect(link()!.textContent!.trim()).toBe('Users');
  });
});
