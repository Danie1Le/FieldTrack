import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthService } from '../auth/auth';
import { ControlRoom } from './control-room';
import { LiveFleet } from './live-fleet';

describe('ControlRoom', () => {
  const activeCount = signal(0);
  const admin = signal(false);

  beforeEach(() => {
    admin.set(false);
    vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} });
    const fleet = { start: () => {}, assets: signal([]), groups: signal([]), rules: signal([]), geofences: signal([]), alerts: signal([]), activeCount, activeCutOff: signal(0), resolvedCutOff: signal(0), connection: signal('live') };
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: { isAdmin: admin } }] });
    TestBed.overrideComponent(ControlRoom, { set: { providers: [{ provide: LiveFleet, useValue: fleet }] } });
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
