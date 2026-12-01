import { HttpInterceptorFn } from '@angular/common/http';
import { EnvironmentProviders, Provider, inject, provideAppInitializer } from '@angular/core';
import { AuthService } from '../auth/auth';
import { BROWSER_DEMO } from '../browser-demo';
import { LIVE_HUB } from '../control-room/live-fleet';
import { BrowserSimulator } from './browser-simulator';
import { DemoHub } from './demo-hub';
import { demoApi } from './demo-api';
import { site } from './site';

/**
 * The Browser demo's three seams (ADR 0008), swapped in for `../browser-demo.providers.ts` by the demo build: the live
 * hub is the simulator's, `/api/*` is answered by the simulator, and the app starts signed in as the Demo Operator.
 * The simulator starts with the page, so its Scenario's times count from page load.
 */
export const browserDemoProviders: (Provider | EnvironmentProviders)[] = [
  { provide: BROWSER_DEMO, useValue: { site } },
  { provide: BrowserSimulator, useFactory: () => new BrowserSimulator(Date.now()) },
  {
    provide: LIVE_HUB,
    useFactory: () => {
      const simulator = inject(BrowserSimulator);
      return () => new DemoHub(simulator);
    },
  },
  provideAppInitializer(async () => {
    const auth = inject(AuthService);
    const operator = await auth.demoOperator();
    await auth.signIn(operator!.email, operator!.password);
  }),
];

/** Runs after the auth interceptor, so the access token is attached as usual and then answered here. */
export const browserDemoInterceptors: HttpInterceptorFn[] = [demoApi];
