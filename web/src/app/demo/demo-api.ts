import { HttpErrorResponse, HttpInterceptorFn, HttpRequest, HttpResponse } from '@angular/common/http';
import { inject } from '@angular/core';
import { Observable, of, throwError } from 'rxjs';
import { Reading } from '../control-room/live';
import { BrowserSimulator, demoOperatorName } from './browser-simulator';
import { devices, groups, northYard, rules } from './fleet';

/** The Demo Operator's public sign-in, which the sign-in page offers after a sign out; not a secret. */
const demoOperator = { email: 'demo-operator@browser-demo.invalid', password: 'browser-demo' };

/**
 * Answers every `/api/*` request from the {@link BrowserSimulator} in the API's shapes, so nothing leaves the browser
 * (ADR 0008). Sign-in and refresh always give the Demo Operator, an Operator, so the Admin pages stay hidden.
 */
export const demoApi: HttpInterceptorFn = (request, next) => {
  if (!request.url.startsWith('/api/')) {
    return next(request);
  }

  const simulator = inject(BrowserSimulator);
  const now = Date.now();
  // Query values can sit in the URL itself (`/api/alerts?active=true`) as well as in the params.
  const [path, query] = request.urlWithParams.slice('/api'.length).split('?');
  const params = new URLSearchParams(query);
  const get = request.method === 'GET';
  const alertAction = path.match(/^\/alerts\/([^/]+)\/(acknowledge|resolve)$/);
  if (alertAction && request.method === 'POST') {
    const id = decodeURIComponent(alertAction[1]);
    const note = (request.body as { note?: string } | null)?.note ?? '';
    const acknowledge = alertAction[2] === 'acknowledge';
    const answer = acknowledge ? simulator.acknowledge(id, now) : simulator.resolve(id, note, now);
    if (typeof answer !== 'number') {
      return ok(answer);
    }

    // The API's own refusals (AlertsController).
    const conflict = acknowledge ? 'Only an Open Alert can be Acknowledged.' : 'The Alert is already Resolved.';
    return refuse(request, answer, answer === 404 ? 'No Alert has this id.' : conflict);
  }

  const asset = path.match(/^\/assets\/([^/]+)(\/readings|\/exports)?$/);
  if (asset && asset[1] !== 'live' && (asset[2] === '/exports' ? request.method === 'POST' : get)) {
    const device = devices.find((d) => d.assetId === decodeURIComponent(asset[1]));
    if (!device) {
      return refuse(request, 404, 'No Asset has this id.');
    }

    if (!asset[2]) {
      const { assetId: id, assetName: name, assetType: type, assetGroupId } = device;
      return ok({ id, name, type, assetGroupId, archived: false });
    }

    if (asset[2] === '/readings') {
      const [from, to] = ['from', 'to'].map((name) => Date.parse(params.get(name) ?? ''));
      return ok(thin(simulator.readings(device.assetId, from, to), Number(params.get('thinTo')) || Infinity));
    }

    // Export CSV (#42), built here; the page downloads it from a blob: URL that lives as long as the API's would.
    const range = request.body as { from: string; to: string };
    const csv = readingsCsv(simulator.readings(device.assetId, Date.parse(range.from), Date.parse(range.to)));
    const url = URL.createObjectURL(new Blob([csv], { type: 'text/csv' }));
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
    return ok({ url, expiresAt: new Date(now + 60_000).toISOString() });
  }

  if (get) {
    switch (path) {
      case '/assets/live':
        return ok(simulator.liveAssets());
      case '/alerts': {
        const [active, assetId] = [params.get('active'), params.get('assetId')];
        return ok(
          simulator
            .alerts()
            .filter((a) => (active === null || (a.status !== 'Resolved') === (active === 'true')) && (assetId === null || a.assetId === assetId))
            .reverse(),
        );
      }
      case '/asset-groups':
        return ok(groups);
      case '/alert-rules':
        return ok(rules);
      case '/geofences':
        return ok([northYard]);
      case '/auth/demo-operator':
        return ok(demoOperator);
    }
  }

  if (request.method === 'POST' && (path === '/auth/sign-in' || path === '/auth/refresh')) {
    return ok(tokens(now));
  }

  return refuse(request, 404, 'The Browser demo has no such endpoint.');
};

const ok = <T>(body: T): Observable<HttpResponse<T>> => of(new HttpResponse({ status: 200, body }));

function refuse(request: HttpRequest<unknown>, status: number, detail: string): Observable<never> {
  return throwError(() => new HttpErrorResponse({ status, url: request.url, error: { status, detail } }));
}

/** The API's export columns (ReadingCsvExport): times in UTC to the microsecond, an empty field for a missing sensor. */
export function readingsCsv(readings: Reading[]): string {
  const time = (iso: string) => iso.replace(/Z$/, '000Z');
  const rows = readings.map((r) =>
    [r.deviceSerialNumber, r.boot, r.sequenceNumber, time(r.deviceTime), time(r.receivedTime), r.latitude, r.longitude,
      r.speedKph, r.engineTempC, r.fuelPct, r.vibrationMmS, r.batteryV].map((value) => value ?? '').join(','),
  );
  return ['device_serial,boot,seq,device_time,received_time,lat,lon,speed_kph,engine_temp_c,fuel_pct,vibration_mm_s,battery_v', ...rows]
    .map((line) => `${line}\n`)
    .join('');
}

/** At most `count` Readings, evenly spaced, keeping the first and last, as `?thinTo=` does. */
function thin(readings: Reading[], count: number): Reading[] {
  if (readings.length <= count) {
    return readings;
  }

  return Array.from({ length: count }, (_, i) => readings[Math.round((i * (readings.length - 1)) / (count - 1))]);
}

/** A day's tokens for the Demo Operator. The access token is shaped like the API's JWT, unsigned: nothing checks it here. */
function tokens(now: number) {
  const part = (value: object) => btoa(JSON.stringify(value)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_');
  const claims = { sub: 'demo-operator', email: demoOperator.email, name: demoOperatorName, role: 'Operator' };
  return {
    accessToken: `${part({ alg: 'none', typ: 'JWT' })}.${part(claims)}.`,
    accessTokenExpiresAt: new Date(now + 86_400_000).toISOString(),
    refreshToken: 'browser-demo',
  };
}
