import { inject } from '@angular/core';
import { CanActivateFn, CanMatchFn, Router, UrlTree } from '@angular/router';
import { map } from 'rxjs';
import { AuthService } from './auth';

/** The sign-in page, told which page was asked for unless it was the Control room, where signing in leads anyway. */
function signInPage(router: Router): UrlTree {
  // From the navigation, not the guard's arguments: `canMatch` gets no URL with the query string and fragment.
  const asked = router.currentNavigation()?.extractedUrl.toString();
  return router.createUrlTree(['/sign-in'], { queryParams: { returnUrl: asked === '/' ? null : asked } });
}

/**
 * Lets signed-in users through; after a reload it first restores the session from this tab's refresh token, waiting for
 * an API that does not answer.
 */
export const signedInGuard: CanActivateFn = () => {
  const auth = inject(AuthService);
  const signIn = signInPage(inject(Router));
  return auth.signedIn() || auth.restore().pipe(map((restored) => restored || signIn));
};

/**
 * Lets Admins through, restoring the session like {@link signedInGuard}; an Operator goes to the Control room. Also a
 * `canMatch` guard, so a lazy area's code is not even downloaded for an Operator.
 */
export const adminGuard: CanActivateFn & CanMatchFn = () => {
  const auth = inject(AuthService);
  const router = inject(Router);
  const signIn = signInPage(router);
  const allowed = () => auth.isAdmin() || router.parseUrl('/');
  return auth.signedIn() ? allowed() : auth.restore().pipe(map((restored) => (restored ? allowed() : signIn)));
};
