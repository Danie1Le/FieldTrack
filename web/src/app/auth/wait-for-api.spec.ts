import { Location } from '@angular/common';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { App } from '../app';
import { AuthService, refreshTokenKey } from './auth';
import { SignIn } from './sign-in';
import { adminGuard, signedInGuard } from './signed-in.guard';

@Component({ template: 'the page' })
class Page {}

/** The real shell, guards and sign-in page together, on routes shaped like the app's, from a reload of a signed-in tab. */
describe('Reload while the API does not answer', () => {
  const message = 'The server is not answering. This page opens once it does.';
  const asset = '/assets/7?note=a%26b#replay%20it';
  let api: HttpTestingController;
  let router: Router;
  let shell: HTMLElement;

  beforeEach(() => {
    vi.useFakeTimers();
    sessionStorage.clear();
    sessionStorage.setItem(refreshTokenKey, 'kept');
    TestBed.configureTestingModule({
      // A page that does not load is also reported as an error.
      rethrowApplicationErrors: false,
      providers: [
        provideRouter(
          [
            { path: 'sign-in', component: SignIn },
            { path: '', component: Page, canActivate: [signedInGuard] },
            { path: 'assets/:id', component: Page, canActivate: [signedInGuard] },
            { path: 'users', component: Page, canActivate: [adminGuard] },
            { path: 'manage', loadChildren: () => [{ path: 'devices', component: Page }], canMatch: [adminGuard] },
            { path: 'gone', loadComponent: () => Promise.reject(new Error('no chunk')), canActivate: [signedInGuard] },
            { path: 'gone-area', loadChildren: () => Promise.reject(new Error('no chunk')), canMatch: [adminGuard] },
            { path: '**', redirectTo: '' },
          ],
          withComponentInputBinding(),
        ),
        provideHttpClientTesting(),
      ],
    });
    api = TestBed.inject(HttpTestingController);
    router = TestBed.inject(Router);
    shell = TestBed.createComponent(App).nativeElement;
  });

  afterEach(() => {
    TestBed.inject(AuthService).signOut();
    vi.useRealTimers();
  });

  const settle = (ms = 0) => vi.advanceTimersByTimeAsync(ms);
  /** Longer than any one delay between two tries. */
  const nextTry = () => settle(5_000);
  const address = () => TestBed.inject(Location).path(true);
  const shown = () => shell.querySelector('[role=status]')?.textContent ?? '';

  /** Starts the app on this address, after `/sign-in` in the tab's history. */
  async function reload(link: string) {
    const location = TestBed.inject(Location);
    location.go('/sign-in');
    location.go(link);
    router.initialNavigation();
    await settle();
  }

  /** The one refresh in flight; fails when there is none, or more than one. */
  const refresh = () => api.expectOne('/api/auth/refresh');
  const noRefresh = () => api.expectNone('/api/auth/refresh');

  async function fail(status: number) {
    if (status === 0) {
      refresh().error(new ProgressEvent('error'));
    } else {
      refresh().flush(null, { status, statusText: 'Failed' });
    }
    await settle();
  }

  async function restore(role = 'Operator') {
    const request = refresh();
    expect(request.request.body).toEqual({ refreshToken: 'kept' });
    request.flush({
      accessToken: `e30.${btoa(JSON.stringify({ role })).replace(/=+$/, '')}.signature`,
      accessTokenExpiresAt: new Date(Date.now() + 900_000).toISOString(),
      refreshToken: 'rotated',
    });
    await settle();
  }

  it.each([0, 502, 503, 504])('says so on %i, keeps trying, then opens the page asked for', async (status) => {
    await reload(asset);
    for (let tries = 0; tries < 20; tries++) {
      await fail(status);
      expect(shown()).toBe(message);
      noRefresh();
      await nextTry();
      expect(shown()).toBe(message);
    }

    await restore();

    expect(router.url).toBe(asset);
    expect(shell.textContent).toContain('the page');
    expect(shown()).toBe('');
    await nextTry();
    noRefresh();
  });

  it('shows no message while the first answer is on its way', async () => {
    await reload(asset);
    await settle(1_000);
    expect(shown()).toBe('');

    await restore();
    expect(router.url).toBe(asset);
    expect(shown()).toBe('');
  });

  it.each([401, 500, 429])('goes to sign-in on %i, with the page asked for kept', async (status) => {
    await reload('/assets/7?a=1#b');
    await fail(status);

    expect(router.url).toBe('/sign-in?returnUrl=%2Fassets%2F7%3Fa%3D1%23b');
    expect(shown()).toBe('');
    await nextTry();
    noRefresh();
  });

  it.each([401, 500])('goes to sign-in on %i after a wait, with the page asked for kept', async (status) => {
    await reload('/assets/7?a=1#b');
    await fail(502);
    await nextTry();
    await fail(status);

    expect(router.url).toBe('/sign-in?returnUrl=%2Fassets%2F7%3Fa%3D1%23b');
    expect(shown()).toBe('');
    await nextTry();
    noRefresh();
  });

  it.each(['/assets/7', '/users', '/manage/devices'])('stops waiting for %s on Back', async (link) => {
    await reload(link);
    await fail(502);
    expect(shown()).toBe(message);

    TestBed.inject(Location).back();
    await settle(100); // The router takes up Back in a timer of its own. Well before the next try.

    expect(router.url).toBe('/sign-in');
    expect(shown()).toBe('');
    await nextTry();
    noRefresh();
    expect(router.url).toBe('/sign-in');
  });

  it('does not start waiting again when a try in flight fails after another address was opened', async () => {
    await reload('/assets/7');
    await fail(502);
    await nextTry();
    await router.navigateByUrl('/sign-in');

    await fail(502);
    expect(shown()).toBe('');
    await nextTry();
    noRefresh();
    expect(router.url).toBe('/sign-in');
  });

  it('waits for the newer page only, without a second refresh beside the one in flight', async () => {
    await reload('/assets/7');
    await fail(502);
    await nextTry();
    void router.navigateByUrl('/assets/8');
    await settle();

    await fail(502);
    expect(shown()).toBe(message);
    await nextTry();
    await restore();

    expect(router.url).toBe('/assets/8');
    expect(shown()).toBe('');
  });

  it('stops waiting when the session ends', async () => {
    await reload('/assets/7');
    await fail(502);
    expect(shown()).toBe(message);

    TestBed.inject(AuthService).signOut();
    await nextTry();

    noRefresh();
    expect(router.url).toBe('/sign-in?returnUrl=%2Fassets%2F7');
    expect(shown()).toBe('');
  });

  it.each(['/users', '/manage/devices?a=1#b'])('opens the Admin page %s after a wait for an Admin', async (link) => {
    await reload(link);
    await fail(502);
    expect(shown()).toBe(message);
    await nextTry();
    await restore('Admin');

    expect(router.url).toBe(link);
    expect(shown()).toBe('');
  });

  it.each(['/users', '/manage/devices'])('opens the Control room instead of %s after a wait for an Operator', async (link) => {
    await reload(link);
    await fail(502);
    await nextTry();
    await restore('Operator');

    expect(router.url).toBe('/');
    expect(shown()).toBe('');
  });

  describe('when the file of the page is gone, as after an upgrade', () => {
    const notLoaded = 'The page did not load. Reload to open it.';

    beforeEach(() => vi.spyOn(console, 'error').mockImplementation(() => undefined));
    afterEach(() => vi.restoreAllMocks());

    it.each(['/gone?a=1#b', '/gone-area/devices?a=1#b'])('says so for %s after a wait, and a reload opens that page', async (link) => {
      await reload(link);
      await fail(502);
      await nextTry();
      await restore('Admin');

      expect(shown()).toBe(notLoaded);
      expect(address()).toBe(link);

      await router.navigateByUrl('/assets/7');
      await settle();
      expect(shown()).toBe('');
      expect(address()).toBe('/assets/7');
    });

    it('says so for a link on a loaded page', async () => {
      await reload('/assets/7');
      await restore();
      await router.navigateByUrl('/gone?a=1#b').catch(() => undefined);
      await settle();

      expect(shown()).toBe(notLoaded);
      expect(address()).toBe('/gone?a=1#b');
    });

    it('says so on Back from the sign-in page', async () => {
      TestBed.inject(Location).go('/gone?a=1#b');
      await reload('/sign-in');
      TestBed.inject(Location).back();
      TestBed.inject(Location).back();
      await settle(100);
      await restore();

      expect(shown()).toBe(notLoaded);
      expect(address()).toBe('/gone?a=1#b');
    });

    it('leaves it to the sign-in page after signing in there', async () => {
      await reload('/gone?a=1#b');
      await fail(401);
      const signIn = address();
      shell.querySelector('form')!.dispatchEvent(new Event('submit'));
      api.expectOne('/api/auth/sign-in').flush({
        accessToken: 'a',
        accessTokenExpiresAt: new Date(Date.now() + 900_000).toISOString(),
        refreshToken: 'r',
      });
      await settle();

      expect(shell.querySelector('[role=alert]')!.textContent).toContain('Sign-in worked, but the page did not load.');
      expect(shown()).toBe('');
      expect(address()).toBe(signIn);
    });
  });
});
