import { inject } from '@angular/core';
import { CanActivateFn, CanMatchFn, Router, UrlTree } from '@angular/router';
import { AuthService } from './auth';

/** The sign-in page, told which page was asked for, so signing in leads back to it. */
function signInPage(router: Router): UrlTree {
  // From the navigation, not the guard's arguments: `canMatch` gets no URL with the query string and fragment.
  const returnUrl = router.currentNavigation()?.extractedUrl.toString();
  return router.createUrlTree(['/sign-in'], { queryParams: { returnUrl } });
}

/** Lets signed-in users through; after a reload it first restores the session from this tab's refresh token. */
export const signedInGuard: CanActivateFn = async () => {
  const auth = inject(AuthService);
  const signIn = signInPage(inject(Router));
  return auth.signedIn() || (await auth.refresh().catch(() => false)) || signIn;
};

/**
 * Lets Admins through, restoring the session like {@link signedInGuard}; an Operator goes to the Control room. Also a
 * `canMatch` guard, so a lazy area's code is not even downloaded for an Operator.
 */
export const adminGuard: CanActivateFn & CanMatchFn = async () => {
  const auth = inject(AuthService);
  const router = inject(Router);
  const signIn = signInPage(router);
  if (!auth.signedIn() && !(await auth.refresh().catch(() => false))) {
    return signIn;
  }

  return auth.isAdmin() || router.parseUrl('/');
};
