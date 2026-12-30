import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { Route, TitleStrategy, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from './app.routes';
import { AuthService } from './auth/auth';
import { authInterceptor } from './auth/auth.interceptor';
import { Alert } from './control-room/live';
import { LIVE_HUB } from './control-room/live-fleet';
import { PageTitle } from './page-title';

@Component({ template: '' })
class Page {}

/** The app's own routes, guards and titles, with the pages that need a real map or canvas left blank. */
const blank = (route: Route): Route =>
  route.children
    ? { ...route, children: route.children.map(blank) }
    : route.loadComponent
      ? { ...route, loadComponent: undefined, component: Page }
      : route;

/** Stands in for SignalR's HubConnection: knows whether it is open, and lets a test fire the hub's pushes. */
class FakeHub {
  open = false;
  private readonly handlers = new Map<string, (...args: never[]) => void>();

  on(event: string, handler: (...args: never[]) => void) {
    this.handlers.set(event, handler);
  }
  onreconnecting(handler: () => void) {
    this.handlers.set('reconnecting', handler);
  }
  onreconnected(handler: () => void) {
    this.handlers.set('reconnected', handler);
  }
  onclose() {}
  async start() {
    this.open = true;
  }
  async stop() {
    this.open = false;
  }
  fire(event: string, ...args: unknown[]) {
    (this.handlers.get(event) as (...a: unknown[]) => void)(...args);
  }
}

const overheat = (id: string, status: Alert['status'] = 'Open') => ({
  id,
  status,
  raisedAt: '2026-11-17T10:00:00Z',
  createdAt: '2026-11-17T10:00:00Z',
});

describe('The signed-in pages', () => {
  let api: HttpTestingController;
  let auth: AuthService;
  let harness: RouterTestingHarness;
  let hubs: FakeHub[];

  beforeEach(async () => {
    sessionStorage.clear();
    hubs = [];
    TestBed.configureTestingModule({
      providers: [
        provideRouter(routes.map(blank)),
        { provide: TitleStrategy, useExisting: PageTitle },
        provideHttpClient(withInterceptors([authInterceptor])),
        provideHttpClientTesting(),
        { provide: LIVE_HUB, useValue: () => (hubs[hubs.length] = new FakeHub()) },
      ],
    });
    api = TestBed.inject(HttpTestingController);
    auth = TestBed.inject(AuthService);
    harness = await RouterTestingHarness.create();
  });

  const title = (expected: string) => vi.waitFor(() => expect(document.title).toBe(expected));

  async function signIn(role: 'Operator' | 'Admin' = 'Operator', url = '/') {
    const signedIn = auth.signIn('ops@example.com', 'pw');
    api.expectOne('/api/auth/sign-in').flush({
      accessToken: `e30.${btoa(JSON.stringify({ role }))}.signature`,
      accessTokenExpiresAt: new Date(Date.now() + 900_000).toISOString(),
      refreshToken: 'r',
    });
    await signedIn;
    await harness.navigateByUrl(url);
  }

  /** Answers the reads of one load, with these Active Alerts. */
  async function load(active: object[], total = active.length) {
    const alerts = await vi.waitFor(() => api.expectOne('/api/alerts?active=true'));
    alerts.flush(active, { headers: { 'X-Total-Count': `${total}` } });
    ['/api/assets/live', '/api/alerts?active=false', '/api/asset-groups', '/api/alert-rules', '/api/geofences'].forEach((url) =>
      api.expectOne(url).flush([]),
    );
  }

  it('start their title with the number of Active Alerts, live, and with none at zero', async () => {
    await signIn();
    await title('Control room · FieldTrack');
    await load([]);
    await title('Control room · FieldTrack');

    hubs[0].fire('AlertRaised', overheat('alert-1'));
    await title('(1) Control room · FieldTrack');
    hubs[0].fire('AlertRaised', overheat('alert-2'));
    await title('(2) Control room · FieldTrack');
    hubs[0].fire('AlertUpdated', overheat('alert-2', 'Acknowledged'));
    hubs[0].fire('AlertUpdated', overheat('alert-1', 'Resolved'));
    await title('(1) Control room · FieldTrack');
    hubs[0].fire('AlertUpdated', overheat('alert-2', 'Resolved'));
    await title('Control room · FieldTrack');
  });

  it('keep the number and their own title on every page, over one connection that a page change does not reload', async () => {
    await signIn('Admin', '/assets/7');
    await load([overheat('alert-1'), overheat('alert-2')]);
    await title('(2) Asset · FieldTrack');

    for (const [url, expected] of [
      ['/', 'Control room'],
      ['/geofences', 'Geofences'],
      ['/users', 'Users'],
      ['/manage/assets', 'Assets'],
      ['/manage/devices', 'Devices'],
      ['/manage/alert-rules', 'Alert Rules'],
      ['/assets/8', 'Asset'],
      ['/', 'Control room'],
    ]) {
      await harness.navigateByUrl(url);
      await title(`(2) ${expected} · FieldTrack`);
    }

    expect(hubs.map((hub) => hub.open)).toEqual([true]);
    api.expectNone('/api/assets/live');
    hubs[0].fire('AlertRaised', overheat('alert-3'));
    await title('(3) Control room · FieldTrack');
  });

  it('drop the number, the data and the connection on sign-out, so the next user sees only their own', async () => {
    await signIn();
    await load([overheat('alert-1'), overheat('alert-2')]);
    await title('(2) Control room · FieldTrack');
    hubs[0].fire('reconnected');
    const late = await vi.waitFor(() => api.expectOne('/api/alerts?active=true'));
    api.match(() => true);

    auth.signOut();
    await title('Sign in · FieldTrack');
    expect(hubs.map((hub) => hub.open)).toEqual([false]);

    await signIn();
    await title('Control room · FieldTrack');
    // The first user's last answer and push, arriving late.
    late.flush([overheat('alert-1'), overheat('alert-2')]);
    hubs[0].fire('AlertRaised', overheat('alert-3'));
    await load([overheat('alert-9')]);
    await title('(1) Control room · FieldTrack');
    expect(hubs.map((hub) => hub.open)).toEqual([false, true]);
  });

  it('drop them as well when the session expires', async () => {
    await signIn('Operator', '/assets/7');
    await load([overheat('alert-1')]);
    await title('(1) Asset · FieldTrack');

    const refreshed = auth.refresh();
    api.expectOne('/api/auth/refresh').flush(null, { status: 401, statusText: 'Unauthorized' });
    expect(await refreshed).toBe(false);

    await title('Sign in · FieldTrack');
    expect(hubs.map((hub) => hub.open)).toEqual([false]);
  });

  it('count the Alerts the list cuts off too, written as the Alert feed writes them', async () => {
    await signIn();
    await load([overheat('alert-1')], 1240);

    await title('(1,240) Control room · FieldTrack');
  });

  it('keep the last number while the connection is lost, and take the new one once it is back', async () => {
    await signIn();
    await load([overheat('alert-1'), overheat('alert-2')]);
    await title('(2) Control room · FieldTrack');

    hubs[0].fire('reconnecting');
    await harness.fixture.whenStable();
    expect(document.title).toBe('(2) Control room · FieldTrack');

    hubs[0].fire('reconnected');
    await load([overheat('alert-1')]);
    await title('(1) Control room · FieldTrack');
  });

  it('write the title once for Alerts raised together, and once for a page change', async () => {
    await signIn();
    await load([]);
    await harness.fixture.whenStable();
    const write = vi.spyOn(TestBed.inject(Title), 'setTitle');

    for (let i = 1; i <= 300; i++) {
      hubs[0].fire('AlertRaised', overheat(`alert-${i}`));
    }
    await title('(300) Control room · FieldTrack');
    await harness.navigateByUrl('/assets/7');
    await title('(300) Asset · FieldTrack');

    expect(write.mock.calls).toEqual([['(300) Control room · FieldTrack'], ['(300) Asset · FieldTrack']]);
  });
});
