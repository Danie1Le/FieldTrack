import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { ApplicationInitStatus } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthService } from '../auth/auth';
import { authInterceptor } from '../auth/auth.interceptor';
import { LiveFleet } from '../control-room/live-fleet';
import { browserDemoInterceptors, browserDemoProviders } from './browser-demo.providers';

describe('the Browser demo seams', () => {
  beforeEach(async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(withInterceptors([authInterceptor, ...browserDemoInterceptors])),
        ...browserDemoProviders,
        LiveFleet,
      ],
    });
    await TestBed.inject(ApplicationInitStatus).donePromise;
  });

  afterEach(() => vi.useRealTimers());

  it('starts signed in as the Demo Operator, an Operator, with no sign-in page', () => {
    const auth = TestBed.inject(AuthService);

    expect(auth.signedIn()).toBe(true);
    expect(auth.isAdmin()).toBe(false);
  });

  it('feeds the Control room from the simulator: the fleet over REST, then the hub pushes', async () => {
    const fleet = TestBed.inject(LiveFleet);
    fleet.start();
    await vi.waitFor(() => expect(fleet.connection()).toBe('live'));

    expect(fleet.assets().map((a) => a.name)).toEqual(['Haul truck 1', 'Haul truck 2', 'Excavator 1', 'Generator 1', 'Substation sensor 1']);
    expect(fleet.groups()).toHaveLength(2);
    expect(fleet.rules()).toHaveLength(5);
    expect(fleet.geofences()).toHaveLength(1);
    expect(fleet.alerts()).toEqual([]);

    await vi.advanceTimersByTimeAsync(8_000);
    const [overheat] = fleet.alerts();
    expect(overheat).toMatchObject({ severity: 'Critical', status: 'Open' });

    await fleet.acknowledge(overheat.id);
    expect(fleet.alerts()[0]).toMatchObject({ status: 'Acknowledged', acknowledgedBy: 'Demo Operator' });
    TestBed.resetTestingModule();
  });
});
