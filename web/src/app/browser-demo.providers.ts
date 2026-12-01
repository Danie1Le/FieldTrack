import { EnvironmentProviders, Provider } from '@angular/core';
import { HttpInterceptorFn } from '@angular/common/http';

/**
 * What the Browser demo build adds to the app (ADR 0008): nothing here. `ng build --configuration production,demo` replaces this
 * file with `demo/browser-demo.providers.ts`, so the normal build never contains the simulator.
 */
export const browserDemoProviders: (Provider | EnvironmentProviders)[] = [];

/** Interceptors the Browser demo build runs after the auth interceptor; none here. */
export const browserDemoInterceptors: HttpInterceptorFn[] = [];
