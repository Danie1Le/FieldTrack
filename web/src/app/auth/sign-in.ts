import { HttpErrorResponse } from '@angular/common/http';
import { Component, inject, input, signal } from '@angular/core';
import { Router } from '@angular/router';
import { AuthService, DemoOperator } from './auth';
import { passwordRules } from './password-rules';

const tooManyAttempts = 'Too many attempts. Wait a minute and try again.';
const notAnswering = 'The server is not answering. If it was just started, wait a few seconds and try again.';

/** True when no answer came from the API: no connection at all, or the web server in front of it says so. */
function isNotAnswering(error: unknown): boolean {
  return error instanceof HttpErrorResponse && [0, 502, 503, 504].includes(error.status);
}

/**
 * The sign-in page. A temporary password (the seeded first Admin's, or one an Admin set when creating the user, #61)
 * gets a second step that replaces it, which is how a first sign-in completes. In demo mode it shows the Demo Operator's credentials (spec #21 story 78).
 */
@Component({
  selector: 'app-sign-in',
  templateUrl: './sign-in.html',
  styleUrl: './sign-in.css',
})
export class SignIn {
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  protected readonly passwordRules = passwordRules;

  /** Where to go once signed in, from the address bar: untrusted, and an array when the parameter is repeated. */
  readonly returnUrl = input<string | string[]>();

  /** The Demo Operator's credentials in demo mode, else null. Public by design: reset on every deploy (ADR 0002). */
  protected readonly demo = signal<DemoOperator | null>(null);
  protected readonly step = signal<'signIn' | 'changePassword'>('signIn');
  protected readonly busy = signal(false);
  /** Messages to show; they may come from the API, so the template renders them as text. */
  protected readonly errors = signal<string[]>([]);
  private email = '';
  private password = '';

  constructor() {
    void this.auth.demoOperator().then((demo) => this.demo.set(demo));
  }

  protected async signIn(email: string, password: string): Promise<void> {
    await this.attempt(async () => {
      const outcome = await this.auth.signIn(email, password);
      switch (outcome) {
        case 'signedIn':
          await this.openReturnUrl();
          break;
        case 'passwordChangeRequired':
          this.email = email;
          this.password = password;
          this.step.set('changePassword');
          break;
        case 'refused':
          this.errors.set(['Wrong email or password, or the account is locked for a while after repeated failures.']);
          break;
        case 'tooManyAttempts':
          this.errors.set([tooManyAttempts]);
          break;
      }
    });
  }

  protected async changePassword(newPassword: string, confirmation: string): Promise<void> {
    if (newPassword !== confirmation) {
      this.errors.set(['The two passwords differ.']);
      return;
    }

    await this.attempt(async () => {
      const outcome = await this.auth.changePassword(this.email, this.password, newPassword);
      switch (outcome) {
        case 'changed':
          this.password = '';
          await this.openReturnUrl();
          // Still shown only when the page did not load; the temporary password is gone by now.
          this.step.set('signIn');
          break;
        case 'refused':
          // Locked meanwhile, or the temporary password was changed elsewhere: only a new sign-in can continue.
          this.email = '';
          this.password = '';
          this.step.set('signIn');
          this.errors.set(['The current password was refused. Sign in again.']);
          break;
        case 'tooManyAttempts':
          this.errors.set([tooManyAttempts]);
          break;
        default:
          this.errors.set(outcome.invalid);
      }
    });
  }

  /**
   * Opens the return address if it is a path inside the app other than sign-in, else the Control room. The guards
   * write it as the router does, so only text the router would write itself is followed: that always starts with one
   * slash and a path, and never holds a host, a scheme, a raw backslash or a control character. A raw parenthesis in
   * the path names a router outlet, which this app has none of; the router writes any other one there as `%28`.
   */
  private async openReturnUrl(): Promise<void> {
    const url = this.returnUrl();
    const inApp =
      typeof url === 'string' &&
      this.router.serializeUrl(this.router.parseUrl(url)) === url &&
      !url.startsWith('/sign-in') &&
      !/^[^?#]*\(/.test(url);
    await this.attempt(
      () => this.router.navigateByUrl(inApp ? url : '/'),
      'Sign-in worked, but the page did not load. Reload this page, then sign in again.',
    );
  }

  private async attempt(action: () => Promise<unknown>, failed = 'Something went wrong. Try again.'): Promise<void> {
    this.errors.set([]);
    this.busy.set(true);
    try {
      await action();
    } catch (error) {
      this.errors.set([isNotAnswering(error) ? notAnswering : failed]);
    } finally {
      this.busy.set(false);
    }
  }
}
