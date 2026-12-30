import { HttpErrorResponse, HttpHeaders, HttpInterceptorFn, HttpRequest, HttpResponse } from '@angular/common/http';
import { inject } from '@angular/core';
import { Observable, of, throwError } from 'rxjs';
import { Reading } from '../control-room/live';
import { BrowserSimulator, demoOperatorName } from './browser-simulator';
import { devices, groups, northYard, rules } from './fleet';

/** The Demo Operator's public sign-in, which the sign-in page offers; not a secret. */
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
    // The API validates a request before it looks the Asset up.
    const exportBody = asset[2] === '/exports' ? (request.body as { from: string; to: string }) : null;
    const parsed = asset[2] === '/readings' ? readingsRange(params) : null;
    const errors =
      parsed && 'errors' in parsed
        ? parsed.errors
        : exportBody && rangeErrors(Date.parse(exportBody.from), Date.parse(exportBody.to), exportSuffix);
    if (errors) {
      return reject(request, errors);
    }

    const range = parsed as ReadingsRange | null;

    const device = devices.find((d) => d.assetId === decodeURIComponent(asset[1]));
    if (!device) {
      return refuse(request, 404, 'No Asset has this id.');
    }

    if (!asset[2]) {
      const { assetId: id, assetName: name, assetType: type, assetGroupId } = device;
      return ok({ id, name, type, assetGroupId, archived: false });
    }

    if (range) {
      return ok(thin(simulator.readings(device.assetId, range.from, range.to), range.thinTo));
    }

    // Export CSV (#42), built here; the page downloads it from a blob: URL that lives as long as the API's would.
    const csv = readingsCsv(simulator.readings(device.assetId, Date.parse(exportBody!.from), Date.parse(exportBody!.to)));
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
        const alerts = simulator
          .alerts()
          .filter((a) => (active === null || (a.status !== 'Resolved') === (active === 'true')) && (assetId === null || a.assetId === assetId))
          // The newest 500 by raised time, then id, both descending, and how many match (AlertsController).
          .sort((a, b) => Date.parse(b.raisedAt) - Date.parse(a.raisedAt) || b.id.localeCompare(a.id, 'en', { numeric: true }));
        return ok(alerts.slice(0, maxAlerts), new HttpHeaders({ 'X-Total-Count': `${alerts.length}` }));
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

const ok = <T>(body: T, headers?: HttpHeaders): Observable<HttpResponse<T>> => of(new HttpResponse({ status: 200, body, headers }));

function refuse(request: HttpRequest<unknown>, status: number, detail: string): Observable<never> {
  return throwError(() => new HttpErrorResponse({ status, url: request.url, error: { status, detail } }));
}

/** The API's export columns (ReadingCsvExport): times in UTC to the microsecond, an empty field for a missing sensor. */
function readingsCsv(readings: Reading[]): string {
  const time = (iso: string) => iso.replace(/Z$/, '000Z');
  const rows = readings.map((r) =>
    [r.deviceSerialNumber, r.boot, r.sequenceNumber, time(r.deviceTime), time(r.receivedTime), r.latitude, r.longitude,
      r.speedKph, r.engineTempC, r.fuelPct, r.vibrationMmS, r.batteryV].map((value) => value ?? '').join(','),
  );
  return ['device_serial,boot,seq,device_time,received_time,lat,lon,speed_kph,engine_temp_c,fuel_pct,vibration_mm_s,battery_v', ...rows]
    .map((line) => `${line}\n`)
    .join('');
}

type ReadingsRange = { from: number; to: number; thinTo: number };

/** The API's `ReadingsController.MaxThinTo` and `ReadingCsvExport.MaxRange`. */
const maxThinTo = 5_000;
/** `AlertsController.MaxAlerts`. */
const maxAlerts = 500;
const maxRangeMs = 31 * 86_400_000;
/** The export endpoint's message continues where the Readings one stops (ExportsController). */
const exportSuffix = '; split a longer range into several exports';

/** The range rule both endpoints share: `to` after `from` by at most 31 days. Answers the error for `to`, or null. */
function rangeErrors(from: number, to: number, suffix: string): Record<string, string[]> | null {
  return to <= from || to - from > maxRangeMs
    ? { to: [`The range must end after it starts and span at most 31 days${suffix}.`] }
    : null;
}

/**
 * The Readings query as `ReadingsController` validates it: `from` and `to` required, `to` after `from` by at most 31
 * days, `thinTo` from 2 to 5,000. Answers the messages the API gives, keyed by parameter.
 */
function readingsRange(params: URLSearchParams): ReadingsRange | { errors: Record<string, string[]> } {
  const errors: Record<string, string[]> = {};
  const value = (name: string, parse: (text: string) => number, required: boolean) => {
    const text = params.get(name);
    if (text === null || text === '') {
      if (required) {
        errors[name] = [`The ${name} field is required.`];
      }
      return NaN;
    }

    const parsed = parse(text);
    if (Number.isNaN(parsed)) {
      errors[name] = [`The value '${text}' is not valid for ${name}.`];
    }
    return parsed;
  };
  const from = value('from', Date.parse, true);
  const to = value('to', Date.parse, true);
  const thinTo = value('thinTo', (text) => (/^[+-]?\d+$/.test(text) ? Number(text) : NaN), false);
  if (!Number.isNaN(thinTo) && (thinTo < 2 || thinTo > maxThinTo)) {
    errors['thinTo'] = [`The field thinTo must be between 2 and ${maxThinTo}.`];
  }

  if (Object.keys(errors).length) {
    return { errors };
  }

  const rangeProblem = rangeErrors(from, to, '');
  if (rangeProblem) {
    return { errors: rangeProblem };
  }

  return { from, to, thinTo: Number.isNaN(thinTo) ? Infinity : thinTo };
}

/**
 * A range holding more than `count` Readings, thinned as `?thinTo=` does: the first Reading of each of `count` - 1 even
 * slices of Device time between its first and last Reading, then the last. A slice holding nothing, such as a Power-off
 * gap, gives no point, so a gap stays a gap.
 */
function thin(readings: Reading[], count: number): Reading[] {
  if (readings.length <= count) {
    return readings;
  }

  const times = readings.map((r) => Date.parse(r.deviceTime));
  const [first, last] = [times[0], times[times.length - 1]];
  const slices = count - 1;
  const picked: Reading[] = [];
  let next = 0;
  for (let slice = 0; slice < slices; slice++) {
    const [lower, upper] = [first + ((last - first) * slice) / slices, first + ((last - first) * (slice + 1)) / slices];
    while (next < readings.length && times[next] < lower) {
      next++;
    }

    if (next < readings.length && times[next] < upper) {
      picked.push(readings[next]);
    }
  }

  return [...picked, readings[readings.length - 1]];
}

/** A 400 in the shape of ASP.NET's `ValidationProblem`. */
function reject(request: HttpRequest<unknown>, errors: Record<string, string[]>): Observable<never> {
  const error = { title: 'One or more validation errors occurred.', status: 400, errors };
  return throwError(() => new HttpErrorResponse({ status: 400, url: request.url, error }));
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
