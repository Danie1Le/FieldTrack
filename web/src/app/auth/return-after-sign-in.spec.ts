import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { AuthService } from './auth';
import { SignIn } from './sign-in';
import { adminGuard, signedInGuard } from './signed-in.guard';

@Component({ template: '' })
class Page {}

/** The real guards and sign-in page together, on routes shaped like the app's. */
describe('Return after sign-in', () => {
  let api: HttpTestingController;
  let harness: RouterTestingHarness;
  let router: Router;

  beforeEach(async () => {
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter(
          [
            { path: 'sign-in', component: SignIn },
            { path: '', component: Page, canActivate: [signedInGuard] },
            { path: 'assets/:id', component: Page, canActivate: [signedInGuard] },
            { path: 'users', component: Page, canActivate: [adminGuard] },
            { path: 'manage', loadChildren: () => [{ path: 'devices', component: Page }], canMatch: [adminGuard] },
            { path: '**', redirectTo: '' },
          ],
          withComponentInputBinding(),
        ),
        provideHttpClient(),
        provideHttpClientTesting(),
      ],
    });
    api = TestBed.inject(HttpTestingController);
    router = TestBed.inject(Router);
    harness = await RouterTestingHarness.create();
  });

  const tokens = (role: string) => ({
    accessToken: `e30.${btoa(JSON.stringify({ role })).replace(/=+$/, '')}.signature`,
    accessTokenExpiresAt: new Date(Date.now() + 900_000).toISOString(),
    refreshToken: 'r',
  });

  function submit(fields: Record<string, string>) {
    const page = harness.routeNativeElement!;
    for (const [id, value] of Object.entries(fields)) {
      page.querySelector<HTMLInputElement>(`#${id}`)!.value = value;
    }
    page.querySelector('form')!.dispatchEvent(new Event('submit'));
  }

  /** Signs in on the open sign-in page and answers where the user ends up. */
  async function signIn(role = 'Operator'): Promise<string> {
    submit({ email: 'ops@example.com', password: 'pw' });
    api.expectOne('/api/auth/sign-in').flush(tokens(role));
    return landed();
  }

  async function landed(): Promise<string> {
    await vi.waitFor(() => expect(router.url).not.toMatch(/^\/sign-in/));
    await harness.fixture.whenStable();
    return router.url;
  }

  it('opens the Asset of a link opened while signed out', async () => {
    await harness.navigateByUrl('/assets/7');
    expect(router.url).toBe('/sign-in?returnUrl=%2Fassets%2F7');

    expect(await signIn()).toBe('/assets/7');
  });

  it('leaves the return address out for the Control room', async () => {
    await harness.navigateByUrl('/');
    expect(router.url).toBe('/sign-in');

    expect(await signIn()).toBe('/');
  });

  it('keeps the query string and fragment of the link', async () => {
    await harness.navigateByUrl('/assets/7?note=a%26b%20c%2Bd#replay%20it');

    expect(await signIn()).toBe('/assets/7?note=a%26b%20c%2Bd#replay%20it');
  });

  it('opens the link after a temporary password was replaced, also when the first try is refused', async () => {
    await harness.navigateByUrl('/assets/7?a=1#b');
    const replacePassword = async () => {
      submit({ email: 'ops@example.com', password: 'Temporary1!' });
      api.expectOne('/api/auth/sign-in').flush(null, { status: 403, statusText: 'Forbidden' });
      await vi.waitFor(() => expect(harness.routeNativeElement!.querySelector('#new-password')).not.toBeNull());
      submit({ 'new-password': 'Chosen-Password-1', confirmation: 'Chosen-Password-1' });
      return api.expectOne('/api/auth/change-password');
    };

    (await replacePassword()).flush(null, { status: 401, statusText: 'Unauthorized' });
    await vi.waitFor(() => expect(harness.routeNativeElement!.querySelector('#email')).not.toBeNull());
    (await replacePassword()).flush(tokens('Operator'));

    expect(await landed()).toBe('/assets/7?a=1#b');
  });

  it.each(['/users', '/manage/devices?a=1#b'])('opens the Admin page %s for an Admin, and the Control room for an Operator', async (link) => {
    await harness.navigateByUrl(link);
    expect(await signIn('Admin')).toBe(link);

    TestBed.inject(AuthService).signOut();
    await vi.waitFor(() => expect(router.url).toBe('/sign-in'));
    await harness.navigateByUrl(link);
    expect(await signIn('Operator')).toBe('/');
  });

  it('opens the Control room after signing out by choice', async () => {
    await harness.navigateByUrl('/assets/7');
    await signIn();

    TestBed.inject(AuthService).signOut();
    await vi.waitFor(() => expect(router.url).toBe('/sign-in'));

    expect(await signIn()).toBe('/');
  });

  it('follows a long path inside the app', async () => {
    const link = `/assets/7?note=${'x'.repeat(100_000)}`;
    await harness.navigateByUrl(link);

    expect(await signIn()).toBe(link);
  });

  /** What follows `returnUrl=` in the address bar. */
  it.each([
    ['nothing', ''],
    ['another host', '//evil.example/assets/7'],
    ['a path after two slashes', '//assets/7'],
    ['another host, three slashes', '///evil.example/assets/7'],
    ['a slash and a backslash', '/\\evil.example/assets/7'],
    ['two backslashes', '\\\\evil.example/assets/7'],
    ['another host, encoded', '%2F%2Fevil.example%2Fassets%2F7'],
    ['another host, encoded twice', '%252F%252Fevil.example%252Fassets%252F7'],
    ['another host, encoded inside a path', '/%252F%252Fevil.example/assets/7'],
    ['a script', 'javascript:alert(1)'],
    ['a script after a slash', '/javascript:alert(1)'],
    ['data', 'data:text/html,hi'],
    ['a full URL to another site', 'https://evil.example/assets/7'],
    ['a full URL to this site', `${location.origin}/assets/7`],
    ['user info before another host', '/@evil.example'],
    ['no leading slash', 'assets/7'],
    ['a leading space', '%20/assets/7'],
    ['a leading tab', '%09/assets/7'],
    ['a tab between slashes', '/%09/evil.example/assets/7'],
    ['a newline at the end', '/assets/7%0A'],
    ['a null character', '/assets/7%00'],
    ['a broken escape', '/assets/%25E0%25A4'],
    ['the parameter twice', '/assets/7&returnUrl=/assets/8'],
    ['a page that does not exist', '/nowhere'],
    ['a page that does not exist in a lazy area', '/manage/nowhere'],
    ['an outlet that does not exist', '/assets/7(evil:x)'],
    ['a very long path that does not exist', `/${'x'.repeat(100_000)}`],
    ['sign-in', '/sign-in'],
    ['sign-in with its own return address', '/sign-in%3FreturnUrl%3D%252Fsign-in'],
    ['sign-in with a parameter', '/sign-in;a=1'],
    ['sign-in, encoded', '/sign%252Din'],
    ['sign-in with a trailing slash', '/sign-in/'],
    ['sign-in in parentheses', '/(sign-in)'],
  ])('opens the Control room when the return address is %s', async (_, value) => {
    await harness.navigateByUrl(`/sign-in?returnUrl=${value}`);

    expect(await signIn('Admin')).toBe('/');
  });
});
