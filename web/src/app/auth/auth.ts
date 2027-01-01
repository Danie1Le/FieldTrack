import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { Observable, catchError, defer, finalize, firstValueFrom, of, retry, throwError, timer } from 'rxjs';
import { isNotAnswering, problemsOf } from '../problems';

/** Tokens as the API's sign-in, refresh and change-password endpoints return them (ADR 0002). */
interface TokenResponse {
  accessToken: string;
  accessTokenExpiresAt: string;
  refreshToken: string;
}

/** What a sign-in attempt came to; anything else is an unexpected error and throws. */
export type SignInOutcome = 'signedIn' | 'passwordChangeRequired' | 'refused' | 'tooManyAttempts';

/** What a password change came to: `invalid` carries why the API refused it, never empty; anything else throws. */
export type ChangePasswordOutcome = 'changed' | { invalid: string[] } | 'refused' | 'tooManyAttempts';

/** The Demo Operator's public credentials, served in demo mode only (ADR 0002). */
export interface DemoOperator {
  email: string;
  password: string;
}

/** Where this tab keeps its refresh token, so a reload stays signed in but a new tab signs in again. */
export const refreshTokenKey = 'fieldtrack.refreshToken';

/** How long before the access token expires the silent refresh runs, so requests and hub connects carry a live token. */
const refreshAhead = 60_000;

/**
 * Floor for the silent refresh delay. shortcut: expiry times come from the server's clock, so a browser clock far
 * ahead would see every token as expired; the floor turns that into a refresh every 30 s instead of a refresh storm.
 */
const minRefreshDelay = 30_000;

/** How long {@link AuthService.restore} waits before it asks an API that did not answer again. */
const restoreDelay = 3_000;

/**
 * The signed-in session. Spec #21: the access token lives in memory only; the refresh token lives in sessionStorage
 * and is spent shortly before the access token expires (silent refresh).
 */
@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);
  private readonly access = signal<{ token: string; expiresAt: number } | null>(null);
  private refreshing: Promise<boolean> | null = null;
  /** Bumped by sign out, so a refresh already in flight cannot bring the ended session back. */
  private generation = 0;
  private silentRefresh?: ReturnType<typeof setTimeout>;

  /** True while this tab holds an access token. */
  readonly signedIn = computed(() => this.access() !== null);

  /** True while {@link restore} waits for an API that does not answer; the shell says so. */
  readonly waiting = signal(false);

  /**
   * True when the access token's `role` claim names Admin. It only decides what the dashboard offers: the API checks
   * the role on every change (ADR 0002).
   */
  readonly isAdmin = computed(() => {
    const payload = this.access()?.token.split('.')[1];
    if (!payload) {
      return false;
    }

    try {
      const claims = JSON.parse(atob(payload.replace(/-/g, '+').replace(/_/g, '/')));
      return ([] as unknown[]).concat(claims.role).includes('Admin');
    } catch {
      return false;
    }
  });

  /** Signs in with email and password. */
  async signIn(email: string, password: string): Promise<SignInOutcome> {
    try {
      this.keep(await firstValueFrom(this.http.post<TokenResponse>('/api/auth/sign-in', { email, password })));
      return 'signedIn';
    } catch (error) {
      switch (error instanceof HttpErrorResponse ? error.status : undefined) {
        case 401:
          return 'refused';
        case 403:
          // #61: a temporary password (the seeded first Admin's) must be replaced before any tokens are issued.
          return 'passwordChangeRequired';
        case 429:
          return 'tooManyAttempts';
        default:
          throw error;
      }
    }
  }

  /** The Demo Operator's credentials, or null outside demo mode (404) or when they cannot be fetched. */
  async demoOperator(): Promise<DemoOperator | null> {
    try {
      return await firstValueFrom(this.http.get<DemoOperator>('/api/auth/demo-operator'));
    } catch {
      return null;
    }
  }

  /** Replaces the password and signs in; this is how a first sign-in with a temporary password completes. */
  async changePassword(email: string, currentPassword: string, newPassword: string): Promise<ChangePasswordOutcome> {
    try {
      this.keep(
        await firstValueFrom(
          this.http.post<TokenResponse>('/api/auth/change-password', { email, currentPassword, newPassword }),
        ),
      );
      return 'changed';
    } catch (error) {
      if (!(error instanceof HttpErrorResponse)) {
        throw error;
      }

      switch (error.status) {
        case 400:
          // A validation problem: { errors: { NewPassword: ["Passwords must have at least one digit ('0'-'9')."] } }.
          return { invalid: problemsOf(error, 'The password could not be changed.') };
        case 401:
          return 'refused';
        case 429:
          return 'tooManyAttempts';
        default:
          throw error;
      }
    }
  }

  /** The access token to send, refreshed first when there is none or it has expired; null once the session has ended. */
  async accessToken(): Promise<string | null> {
    const access = this.access();
    if (!access || access.expiresAt <= Date.now()) {
      await this.refresh();
    }

    return this.access()?.token ?? null;
  }

  /**
   * Spends the refresh token for new tokens. Resolves false when there is none or the API refused it (the session has
   * then ended); throws on other failures, keeping the session. One spend at a time: the API rotates refresh tokens,
   * so spending the same one twice would be refused as a replay (ADR 0002).
   */
  refresh(): Promise<boolean> {
    if (!this.refreshing) {
      // Clears only its own slot: sign out may have dropped it, and a newer refresh may hold it by now.
      const refreshing = this.spendRefreshToken().finally(() => {
        if (this.refreshing === refreshing) {
          this.refreshing = null;
        }
      });
      this.refreshing = refreshing;
    }

    return this.refreshing;
  }

  /**
   * Restores the session of a reloaded tab, trying again for as long as the API does not answer. False when there is no
   * session to restore or the refresh failed in any other way, so a lasting error leads to sign-in instead of a wait
   * without end. Unsubscribing ends the wait: the router does that to a guard whose navigation another one replaces.
   */
  restore(): Observable<boolean> {
    return defer(() => this.refresh()).pipe(
      retry({
        delay: (error) => {
          if (!isNotAnswering(error)) {
            return throwError(() => error);
          }

          this.waiting.set(true);
          return timer(restoreDelay);
        },
      }),
      catchError(() => of(false)),
      finalize(() => this.waiting.set(false)),
    );
  }

  /** Forgets both tokens and, when a session was open, goes to the sign-in page. */
  signOut(): void {
    const wasSignedIn = this.signedIn();
    this.generation++;
    this.refreshing = null;
    clearTimeout(this.silentRefresh);
    this.access.set(null);
    sessionStorage.removeItem(refreshTokenKey);
    if (wasSignedIn) {
      void this.router.navigateByUrl('/sign-in');
    }
  }

  private async spendRefreshToken(): Promise<boolean> {
    const refreshToken = sessionStorage.getItem(refreshTokenKey);
    if (!refreshToken) {
      return false;
    }

    const generation = this.generation;
    try {
      const tokens = await firstValueFrom(this.http.post<TokenResponse>('/api/auth/refresh', { refreshToken }));
      if (generation !== this.generation) {
        return false; // Signed out while this was in flight: drop the tokens.
      }

      this.keep(tokens);
      return true;
    } catch (error) {
      if (generation !== this.generation) {
        return false;
      }

      if (error instanceof HttpErrorResponse && error.status === 401) {
        this.signOut();
        return false;
      }

      throw error;
    }
  }

  private keep(tokens: TokenResponse): void {
    const expiresAt = Date.parse(tokens.accessTokenExpiresAt);
    this.access.set({ token: tokens.accessToken, expiresAt });
    sessionStorage.setItem(refreshTokenKey, tokens.refreshToken);
    clearTimeout(this.silentRefresh);
    // A failed silent refresh is retried by the next accessToken() call once the token has expired.
    this.silentRefresh = setTimeout(
      () => this.refresh().catch(() => undefined),
      Math.max(minRefreshDelay, expiresAt - Date.now() - refreshAhead),
    );
  }
}
