import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component, input, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { Alert, AlertRule, Reading } from '../control-room/live';
import { LiveFleet } from '../control-room/live-fleet';
import { AssetDetail } from './asset-detail';
import { ReplayMap } from './replay-map';
import { RuleLine } from './replay';
import { SensorChart } from './sensor-chart';

// Leaflet and Chart.js need a real layout and canvas; the page is tested through what it hands them.
@Component({ selector: 'app-replay-map', template: '' })
class FakeMap {
  readonly readings = input.required<Reading[]>();
  readonly position = input.required<number>();
}

@Component({ selector: 'app-sensor-chart', template: '' })
class FakeChart {
  readonly readings = input.required<Reading[]>();
  readonly sensor = input.required<string>();
  readonly lines = input<RuleLine[]>([]);
  readonly cursor = input<number | null>(null);
}

const now = Date.parse('2026-11-17T12:00:00Z');
const reading = (deviceTime: string, engineTempC: number): Reading => ({
  deviceSerialNumber: 'TRK-007',
  boot: 1,
  sequenceNumber: 1,
  deviceTime,
  receivedTime: deviceTime,
  latitude: 52.2,
  longitude: -1.1,
  speedKph: null,
  engineTempC,
  fuelPct: 50,
  vibrationMmS: null,
  batteryV: null,
});
const readings = [
  reading('2026-11-17T11:00:00Z', 90),
  reading('2026-11-17T11:01:00Z', 95),
  reading('2026-11-17T11:02:00Z', 108),
];
const overheat: AlertRule = {
  id: 'rule-1',
  name: 'Engine overheat',
  kind: 'Threshold',
  assetId: 'truck-7',
  assetGroupId: null,
  severity: 'Critical',
  enabled: true,
  sensor: 'EngineTempC',
  operator: 'GreaterThan',
  threshold: 105,
  hysteresis: 5,
  geofenceId: null,
};
const alert = {
  id: 'alert-1',
  alertRuleId: 'rule-1',
  assetId: 'truck-7',
  severity: 'Critical',
  message: 'Engine temp 108 °C, above 105 <b>(clears below 100)</b>',
  status: 'Open',
  raisedAt: '2026-11-17T11:02:00Z',
  resolvedAt: null,
  resolveReason: null,
};

describe('AssetDetail', () => {
  /** Every Alert the live push has brought, of any Asset. */
  const pushed = signal<Alert[]>([]);
  let api: HttpTestingController;
  let page: HTMLElement;
  let fixture: ReturnType<typeof TestBed.createComponent<AssetDetail>>;

  beforeEach(async () => {
    vi.useFakeTimers({ now, toFake: ['Date', 'setInterval', 'clearInterval'] });
    pushed.set([]);
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting(), { provide: LiveFleet, useValue: { alerts: pushed } }],
    });
    TestBed.overrideComponent(AssetDetail, {
      remove: { imports: [ReplayMap, SensorChart] },
      add: { imports: [FakeMap, FakeChart] },
    });
    api = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(AssetDetail);
    fixture.componentRef.setInput('id', 'truck-7');
    page = fixture.nativeElement;
    await fixture.whenStable();
  });

  afterEach(() => vi.useRealTimers());

  async function load(history: Reading[] = readings, alerts: object[] = [alert], total?: number, rules = [overheat]) {
    api.expectOne('/api/assets/truck-7').flush({ id: 'truck-7', name: 'Haul truck 7', type: 'Truck', assetGroupId: null, archived: false });
    api.expectOne('/api/alert-rules').flush(rules);
    api.expectOne('/api/alerts?assetId=truck-7').flush(alerts, total === undefined ? {} : { headers: { 'X-Total-Count': `${total}` } });
    api.expectOne((r) => r.url === '/api/assets/truck-7/readings').flush(history);
    await settled();
  }

  /** Lets the page's awaited reads finish, then renders. */
  async function settled() {
    await new Promise((resolve) => setTimeout(resolve));
    await fixture.whenStable();
  }

  /** Submits the range form and answers its read. */
  async function show(history: Reading[]) {
    page.querySelector('form')!.dispatchEvent(new Event('submit'));
    api.expectOne((r) => r.url === '/api/assets/truck-7/readings').flush(history);
    await settled();
  }

  const map = () => fixture.debugElement.query(By.directive(FakeMap)).componentInstance as FakeMap;
  const charts = () => fixture.debugElement.queryAll(By.directive(FakeChart)).map((c) => c.componentInstance as FakeChart);
  const captions = () => [...page.querySelectorAll('figcaption')].map((c) => c.textContent!.trim());
  const button = (name: string) => [...page.querySelectorAll('button')].find((b) => b.textContent!.trim() === name)!;
  const slider = () => page.querySelector<HTMLInputElement>('input[type=range]')!;
  const texts = (selector: string) => [...page.querySelectorAll(selector)].map((e) => e.textContent!.trim());
  const errors = () => texts(':not(.side) > [role=alert]');
  const alertErrors = () => texts('.side [role=alert]');
  const unread = 'The Alerts could not be read. Reload the page.';
  const serverError = { status: 500, statusText: 'Server Error' };

  it('reads the last hour of Readings by Device time and lists the Asset and its Alerts as text', async () => {
    await load();

    api.verify();
    expect(page.querySelector('h1')!.textContent).toContain('Haul truck 7');
    expect(page.textContent).toContain('Engine temp 108 °C, above 105 <b>(clears below 100)</b>');
    expect(page.querySelector('b')).toBeNull();
  });

  it('dates each Alert and says who Acknowledged it and when', async () => {
    // Without an offset these are local times, so what is shown does not depend on the machine's time zone.
    const done = { ...alert, status: 'Resolved', raisedAt: '2026-11-16T23:50:00', resolvedAt: '2026-11-17T09:10:05', resolveReason: 'Cleared' };
    await load(readings, [
      { ...done, id: 'seen', acknowledgedBy: 'Sam', acknowledgedAt: '2026-11-17T00:05:00' },
      { ...done, id: 'unseen', acknowledgedBy: null, acknowledgedAt: null },
    ]);

    const times = [...page.querySelectorAll('.alerts .mono')].map((line) => line.textContent!.replace(/\s+/g, ' ').trim());
    expect(times).toEqual([
      'raised 16 Nov 23:50:00 · acknowledged 17 Nov 00:05:00 by Sam · resolved 17 Nov 09:10:05',
      'raised 16 Nov 23:50:00 · resolved 17 Nov 09:10:05',
    ]);
  });

  it('says when its Alerts are cut off, and only then', async () => {
    const note = () => page.querySelector('.cut-off')?.textContent ?? null;
    await load(readings, [alert], 1240);
    expect(note()).toBe('Showing the newest 1 of 1,240 Alerts.');

    // Another Asset, whose Alerts are all listed.
    fixture.componentRef.setInput('id', 'truck-8');
    await settled();
    expect(note()).toBeNull();
    api.expectOne('/api/assets/truck-8').flush({ id: 'truck-8', name: 'Loader 8', type: 'Loader', assetGroupId: null, archived: false });
    api.expectOne('/api/alert-rules').flush([]);
    api.expectOne('/api/alerts?assetId=truck-8').flush([alert], { headers: { 'X-Total-Count': '1' } });
    await settled();

    expect(page.querySelectorAll('.alerts li')).toHaveLength(1);
    expect(note()).toBeNull();
  });

  describe('when an Alert is pushed', () => {
    const push = async (...alerts: object[]) => {
      pushed.set(alerts as Alert[]);
      await settled();
    };
    const read = () => api.expectOne('/api/alerts?assetId=truck-7');
    const listed = () => [...page.querySelectorAll('.alerts li')].map((li) => li.textContent!.replace(/\s+/g, ' ').trim().split(' raised')[0]);
    const old = { ...alert, id: 'alert-0', message: 'Fuel low', status: 'Resolved' };
    const seen = { ...alert, message: 'Too hot', status: 'Acknowledged' };

    it('shows a new or changed one of this Asset, and leaves the replay, the typed range and the focus alone', async () => {
      await load(readings, [old]);
      slider().value = String(Date.parse('2026-11-17T11:01:00Z'));
      slider().dispatchEvent(new Event('input'));
      const from = page.querySelector<HTMLInputElement>('#from')!;
      document.body.append(page);
      from.value = '2026-11-16T08:00';
      from.focus();

      await push(old, { ...seen, status: 'Open' });
      // The list stays while it is read again, so what is below or scrolled to does not jump.
      expect(listed()).toEqual(['Fuel low Resolved']);
      read().flush([{ ...seen, status: 'Open' }, old]);
      await settled();
      expect(listed()).toEqual(['Too hot Open', 'Fuel low Resolved']);

      await push(old, seen);
      read().flush([seen, old]);
      await settled();
      expect(listed()).toEqual(['Too hot Acknowledged', 'Fuel low Resolved']);

      // Nothing else was read again.
      api.verify();
      expect(map().position()).toBe(1);
      expect(from.value).toBe('2026-11-16T08:00');
      expect(document.activeElement).toBe(from);
    });

    it('reads nothing for another Asset, or for a push that changes none of its Alerts', async () => {
      await load(readings, [seen, old]);
      await push(old, seen);
      read().flush([seen, old]);

      await push({ ...alert, id: 'other', assetId: 'truck-8' }, seen, old);

      api.verify();
    });

    it('drops the slower answer of an earlier read', async () => {
      await load(readings, []);
      await push({ ...seen, status: 'Open' });
      const slow = read();
      await push(seen);
      read().flush([seen]);
      slow.flush([{ ...seen, status: 'Open' }]);
      await settled();

      expect(listed()).toEqual(['Too hot Acknowledged']);
    });

    it('keeps the list and says so beside it when it cannot be read again, until a read succeeds', async () => {
      await load(readings, [old]);
      await push(old, { ...seen, status: 'Open' });
      read().flush(null, serverError);
      await settled();
      expect(listed()).toEqual(['Fuel low Resolved']);
      expect(errors()).toEqual([]);
      expect(alertErrors()).toEqual([unread]);

      // Another range reads no Alerts, so the list is still old.
      await show(readings);
      expect(alertErrors()).toEqual([unread]);

      await push(old, seen);
      read().flush([seen, old]);
      await settled();
      expect(listed()).toEqual(['Too hot Acknowledged', 'Fuel low Resolved']);
      expect(alertErrors()).toEqual([]);
    });
  });

  describe('when the first read of the Alerts fails', () => {
    const asset = () => api.expectOne('/api/assets/truck-7');
    const alerts = () => api.expectOne('/api/alerts?assetId=truck-7');
    const history = () => api.expectOne((r) => r.url === '/api/assets/truck-7/readings');

    it('says so beside a history error, not that there are none, and forgets it for another Asset', async () => {
      asset().flush({ id: 'truck-7', name: 'Haul truck 7', type: 'Truck', assetGroupId: null, archived: false });
      api.expectOne('/api/alert-rules').flush([]);
      history().flush(null, serverError);
      alerts().flush(null, serverError);
      await settled();

      expect(errors()).toEqual(['The history could not be read. Try again.']);
      expect(alertErrors()).toEqual([unread]);
      expect(page.textContent).not.toContain('No Alerts.');

      fixture.componentRef.setInput('id', 'truck-8');
      await settled();
      api.expectOne('/api/assets/truck-8').flush({ id: 'truck-8', name: 'Loader 8', type: 'Loader', assetGroupId: null, archived: false });
      api.expectOne('/api/alert-rules').flush([]);
      await settled();
      expect(alertErrors()).toEqual([]);
    });

    it('says only that no Asset has this id when it is not a GUID, whichever answer comes first', async () => {
      const notFound = { status: 404, statusText: 'Not Found' };
      alerts().flush(null, { status: 400, statusText: 'Bad Request' });
      await settled();
      expect([...errors(), ...alertErrors()]).toEqual([]);

      asset().flush(null, notFound);
      history().flush(null, notFound);
      await settled();
      expect([...errors(), ...alertErrors()]).toEqual(['No Asset has this id.']);
    });
  });

  it('asks the history endpoint for [now - 1 h, now) by Device time, thinned to what the map draws', async () => {
    const request = api.expectOne((r) => r.url === '/api/assets/truck-7/readings');

    expect(request.request.params.get('from')).toBe('2026-11-17T11:00:00.000Z');
    expect(request.request.params.get('to')).toBe('2026-11-17T12:00:00.000Z');
    expect(request.request.params.get('thinTo')).toBe('1500');
  });

  describe('the range buttons', () => {
    const history = () => api.expectOne((r) => r.url === '/api/assets/truck-7/readings');
    const asked = ({ request }: TestRequest) => [request.params.get('from'), request.params.get('to')];
    const inUse = () => [...page.querySelectorAll('button[aria-pressed=true]')].map((b) => b.textContent!.trim());
    const field = (id: string) => page.querySelector<HTMLInputElement>(`#${id}`)!;
    const offer = () => button('Show the last 24 hours');
    /** A date as a person edits it: the browser reports the change. */
    function edit(id: string, value: string) {
      field(id).value = value;
      field(id).dispatchEvent(new Event('input', { bubbles: true }));
    }

    it('read the range up to the moment of each press, and show which one is in use', async () => {
      await load();
      expect(inUse()).toEqual(['1 h']);

      for (const [name, from, to] of [
        ['15 min', '2026-11-17T11:45:20.000Z', '2026-11-17T12:00:20.000Z'],
        ['24 h', '2026-11-16T12:00:40.000Z', '2026-11-17T12:00:40.000Z'],
        ['1 h', '2026-11-17T11:01:00.000Z', '2026-11-17T12:01:00.000Z'],
      ]) {
        vi.setSystemTime(Date.parse(to));
        button(name).click();
        const request = history();
        expect(asked(request)).toEqual([from, to]);
        request.flush(readings);
        await settled();
        expect(inUse()).toEqual([name]);
      }
    });

    it('are none in use once a date is edited, also after Show', async () => {
      await load();

      edit('from', '2026-11-17T08:00');
      await fixture.whenStable();
      expect(inUse()).toEqual([]);

      await show(readings);
      expect(inUse()).toEqual([]);
    });

    it('put the dates back after an edit, though the range is the same to the minute', async () => {
      await load();
      const shown = [field('from').value, field('to').value];
      edit('from', '2026-11-01T08:00');
      edit('to', '2026-11-02T08:00');

      button('1 h').click();
      history().flush(readings);
      await settled();

      expect([field('from').value, field('to').value]).toEqual(shown);
    });

    it('stay in use on Show without an edit, with the exact range and the offer of 24 hours', async () => {
      await load();
      vi.setSystemTime(Date.parse('2026-11-17T12:00:40Z'));
      button('1 h').click();
      history().flush([]);
      await settled();

      page.querySelector('form')!.dispatchEvent(new Event('submit'));
      const request = history();
      expect(asked(request)).toEqual(['2026-11-17T11:00:40.000Z', '2026-11-17T12:00:40.000Z']);
      request.flush([]);
      await settled();

      expect(inUse()).toEqual(['1 h']);
      expect(offer()).toBeDefined();
    });

    it('leave a date that still shows the same minute exact, and read an edited one to the minute', async () => {
      await load();
      vi.setSystemTime(Date.parse('2026-11-17T12:00:40Z'));
      button('1 h').click();
      history().flush(readings);
      await settled();

      const to = field('to').value;
      edit('from', '2026-11-17T08:00');
      edit('to', '2026-11-17T09:00');
      edit('to', to);
      const range = [new Date(2026, 10, 17, 8).toISOString(), '2026-11-17T12:00:40.000Z'];
      // The second Show reads the same range as the first.
      for (let press = 0; press < 2; press++) {
        page.querySelector('form')!.dispatchEvent(new Event('submit'));
        const request = history();
        expect(asked(request)).toEqual(range);
        request.flush(readings);
        await settled();
        expect(inUse()).toEqual([]);
      }
    });

    it('keep their range on Show in the hour that repeats when daylight saving ends', async () => {
      const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
      vi.stubEnv('TZ', 'Europe/Berlin');
      try {
        await load();
        vi.setSystemTime(Date.parse('2026-10-25T01:20:40Z'));
        button('1 h').click();
        history().flush(readings);
        await settled();
        // An hour apart, and the same local time.
        expect([field('from').value, field('to').value]).toEqual(['2026-10-25T02:20', '2026-10-25T02:20']);

        page.querySelector('form')!.dispatchEvent(new Event('submit'));

        expect(asked(history())).toEqual(['2026-10-25T00:20:40.000Z', '2026-10-25T01:20:40.000Z']);
      } finally {
        // Removing TZ does not bring the machine's own zone back; naming it does.
        vi.stubEnv('TZ', zone);
        vi.unstubAllEnvs();
      }
    });

    it('drop the slower answer of an earlier press', async () => {
      await load();
      button('24 h').click();
      const slow = history();
      button('15 min').click();
      history().flush(readings.slice(2));
      await settled();
      slow.flush(readings);
      await settled();

      expect(map().readings()).toEqual(readings.slice(2));
      expect(inUse()).toEqual(['15 min']);
    });

    it('export the range shown to the second, not cut to the minute of the date fields', async () => {
      await load();
      vi.setSystemTime(Date.parse('2026-11-17T12:00:40Z'));
      button('15 min').click();
      history().flush(readings);
      await settled();

      button('Export CSV').click();

      expect(api.expectOne('/api/assets/truck-7/exports').request.body).toEqual({
        from: '2026-11-17T11:45:40.000Z',
        to: '2026-11-17T12:00:40.000Z',
      });
    });

    it('offer 24 hours in one step when the last hour has no Readings, and not when 24 hours has none either', async () => {
      document.body.append(page);
      await load([]);
      expect(page.textContent).toContain('No Readings in this range.');

      offer().click();
      const day = history();
      expect(asked(day)).toEqual(['2026-11-16T12:00:00.000Z', '2026-11-17T12:00:00.000Z']);
      await settled();
      expect(offer()).toBeUndefined();
      day.flush([]);
      await settled();

      expect(page.textContent).toContain('No Readings in this range.');
      expect(offer()).toBeUndefined();
      expect(inUse()).toEqual(['24 h']);
      // The offer is gone, so the keyboard goes on from the button it stands for.
      expect(document.activeElement).toBe(button('24 h'));
    });

    it('do not offer 24 hours while the range loads, after a failed read, or for typed dates', async () => {
      expect(offer()).toBeUndefined();
      history().flush(null, { status: 500, statusText: 'Server Error' });
      await settled();
      expect(offer()).toBeUndefined();

      edit('from', '2026-11-17T08:00');
      await show([]);
      expect(page.textContent).toContain('No Readings in this range.');
      expect(offer()).toBeUndefined();
    });
  });

  it('draws the threshold and clear lines on the engine temp chart only', async () => {
    await load();

    expect(charts().map((c) => [c.sensor(), c.lines()])).toEqual([
      ['EngineTempC', [{ name: 'Engine overheat', operator: 'GreaterThan', threshold: 105, clear: 100 }]],
      ['FuelPct', []],
    ]);
  });

  it('draws the lines of a rule on any other charted sensor on that chart', async () => {
    const shaking: AlertRule = { ...overheat, id: 'rule-2', name: 'Shaking', sensor: 'VibrationMmS', threshold: 7, hysteresis: 2 };
    await load(readings.map((r) => ({ ...r, engineTempC: null, fuelPct: null, vibrationMmS: 2 })), [], undefined, [overheat, shaking]);

    expect(charts().map((c) => c.lines())).toEqual([[{ name: 'Shaking', operator: 'GreaterThan', threshold: 7, clear: 5 }]]);
    expect(captions()[0].replace(/\s+/g, ' ')).toBe('Vibration mm/s · Shaking: above 7, clears below 5');
  });

  it('charts only the sensors that have values: vibration and battery on a Sensor', async () => {
    const sensor = { engineTempC: null, fuelPct: null, vibrationMmS: 2.1, batteryV: 13.8 };
    await load(readings.map((r) => ({ ...r, ...sensor })));

    expect(captions()).toEqual(['Vibration mm/s', 'Battery V']);
    expect(charts().map((c) => c.sensor())).toEqual(['VibrationMmS', 'BatteryV']);
  });

  it('charts a truck\'s engine temp and fuel first, then the battery it also reports', async () => {
    await load(readings.map((r) => ({ ...r, speedKph: 30, batteryV: 13.8 })));

    expect(captions().map((c) => c.split(' · ')[0])).toEqual(['Engine temp °C', 'Fuel %', 'Battery V']);
  });

  it('charts a sensor whose only value is 0, and drops the chart in a range where it has none', async () => {
    await load(readings.map((r, i) => ({ ...r, vibrationMmS: i === 1 ? 0 : null })));
    expect(charts().map((c) => c.sensor())).toEqual(['EngineTempC', 'FuelPct', 'VibrationMmS']);

    await show(readings);
    expect(charts().map((c) => c.sensor())).toEqual(['EngineTempC', 'FuelPct']);
  });

  it('says so, with no chart, when the Readings carry none of the charted sensors', async () => {
    await load(readings.map((r) => ({ ...r, engineTempC: null, fuelPct: null })));

    expect(page.textContent).toContain('No sensor values to chart in this range.');
    expect(charts()).toEqual([]);
    expect(map().readings()).toHaveLength(3);

    await show(readings);
    expect(page.textContent).not.toContain('No sensor values to chart in this range.');
  });

  it('plays from the start at the chosen speed, pauses, and scrubs, with the charts cursor following', async () => {
    await load();
    expect(map().position()).toBe(2);

    button('Play').click();
    await fixture.whenStable();
    expect(map().position()).toBe(0);
    vi.advanceTimersByTime(300); // 300 x speed: 90 s of Device time
    await fixture.whenStable();
    expect(map().position()).toBe(1);
    expect(charts()[0].cursor()).toBe(Date.parse('2026-11-17T11:01:30Z'));

    button('Pause').click();
    vi.advanceTimersByTime(1_000);
    await fixture.whenStable();
    expect(map().position()).toBe(1);

    slider().value = String(Date.parse('2026-11-17T11:02:00Z'));
    slider().dispatchEvent(new Event('input'));
    await fixture.whenStable();
    expect(map().position()).toBe(2);
    expect(page.textContent).toContain('108.0 °C');
  });

  describe('the slider', () => {
    /** Local times to the millisecond, so what is read out does not depend on the machine's time zone. */
    const sparse = [
      reading(new Date(2026, 10, 17, 9, 0, 0, 250).toISOString(), 90),
      reading(new Date(2026, 10, 17, 9, 0, 1, 900).toISOString(), 95),
      reading(new Date(2026, 10, 17, 9, 0, 3, 100).toISOString(), 108),
    ];

    async function slideTo(value: string) {
      slider().value = value;
      slider().dispatchEvent(new Event('input'));
      await fixture.whenStable();
    }

    it('reads out the Device time shown next to it, that of the Reading on the map', async () => {
      await load(sparse);
      const readOut = async (value: string) => {
        await slideTo(value);
        const text = slider().getAttribute('aria-valuetext');
        expect(page.querySelector('.now')!.textContent!.trim().startsWith(`${text} `)).toBe(true);
        return text;
      };

      expect(await readOut(slider().max)).toBe('17 Nov 09:00:03');
      // 09:00:02.100, between two Readings.
      expect(await readOut(String(+slider().max - 1000))).toBe('17 Nov 09:00:01');
      expect(await readOut(slider().min)).toBe('17 Nov 09:00:00');
    });

    it('reaches the first and the last Reading, though they are no whole number of seconds apart', async () => {
      await load(sparse);
      // A browser stops the slider at the last whole step from its minimum; jsdom does not.
      expect((+slider().max - +slider().min) % +slider().step).toBe(0);

      await slideTo(slider().min);
      expect(map().position()).toBe(0);
      // Not before the first Reading, where the slider itself starts.
      expect(charts()[0].cursor()).toBe(Date.parse(sparse[0].deviceTime));
      await slideTo(slider().max);
      expect(map().position()).toBe(2);
      expect(charts()[0].cursor()).toBe(Date.parse(sparse[2].deviceTime));
    });

    it('stays on the only Reading of a range', async () => {
      await load([sparse[1]]);

      expect([slider().min, slider().max]).toEqual([slider().value, slider().value]);
      expect(map().position()).toBe(0);
    });
  });

  it('stops at the end of the range', async () => {
    await load();
    button('Play').click();

    vi.advanceTimersByTime(10_000);
    await fixture.whenStable();

    expect(map().position()).toBe(2);
    expect(button('Play')).toBeTruthy();
  });

  it('reads another range when one is chosen, and shows a refusal as text', async () => {
    await load();
    page.querySelector<HTMLInputElement>('#from')!.value = '2026-10-01T00:00';
    page.querySelector('form')!.dispatchEvent(new Event('submit'));

    const request = api.expectOne((r) => r.url === '/api/assets/truck-7/readings');
    expect(Date.parse(request.request.params.get('from')!)).toBe(new Date(2026, 9, 1).getTime());
    request.flush(
      { title: 'One or more validation errors occurred.', errors: { to: ['The range must span at most <i>31</i> days.'] } },
      { status: 400, statusText: 'Bad Request' },
    );
    await fixture.whenStable();

    expect(page.querySelector('[role=alert]')!.textContent).toContain('The range must span at most <i>31</i> days.');
  });

  it('clears the previous Asset and its Alerts when the page is reused for another id', async () => {
    await load();
    expect(page.querySelector('h1')!.textContent).toContain('Haul truck 7');

    fixture.componentRef.setInput('id', 'truck-8');
    await settled();

    expect(page.querySelector('h1')!.textContent).toBe('Asset');
    expect(page.textContent).not.toContain('Engine temp 108');
  });

  it('drops the answer for a previous id that arrives after the answer for the new id', async () => {
    const stale = [
      api.expectOne('/api/assets/truck-7'),
      api.expectOne('/api/alerts?assetId=truck-7'),
    ];
    api.expectOne('/api/alert-rules').flush([]);
    api.expectOne((r) => r.url === '/api/assets/truck-7/readings').flush([]);
    fixture.componentRef.setInput('id', 'truck-8');
    await settled();

    api.expectOne('/api/assets/truck-8').flush({ id: 'truck-8', name: 'Loader 8', type: 'Loader', assetGroupId: null, archived: false });
    api.expectOne('/api/alert-rules').flush([]);
    api.expectOne('/api/alerts?assetId=truck-8').flush([]);
    api.expectOne((r) => r.url === '/api/assets/truck-8/readings').flush([]);
    await settled();
    stale[0].flush({ id: 'truck-7', name: 'Haul truck 7', type: 'Truck', assetGroupId: null, archived: false });
    stale[1].flush([alert]);
    await settled();

    expect(page.querySelector('h1')!.textContent).toContain('Loader 8');
    expect(page.textContent).not.toContain('Engine temp 108');
  });

  it('exports the chosen range as CSV through the browser download of a single-use URL', async () => {
    await load();
    const clicked: HTMLAnchorElement[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      clicked.push(this);
    });
    page.querySelector<HTMLInputElement>('#from')!.value = '2026-10-20T00:00';

    button('Export CSV').click();
    const request = api.expectOne('/api/assets/truck-7/exports');
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({ from: new Date(2026, 9, 20).toISOString(), to: '2026-11-17T12:00:00.000Z' });
    request.flush({ url: '/exports?token=abc', expiresAt: '2026-11-17T12:01:00Z' });
    await settled();

    expect(clicked.map((a) => [a.getAttribute('href'), a.hasAttribute('download')])).toEqual([['/api/exports?token=abc', true]]);
    expect(page.querySelector('[role=alert]')).toBeNull();
  });

  it('downloads a complete URL as it is: the Browser demo builds the CSV in the page', async () => {
    await load();
    const clicked: HTMLAnchorElement[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      clicked.push(this);
    });

    button('Export CSV').click();
    api.expectOne('/api/assets/truck-7/exports').flush({ url: 'blob:http://localhost/1234', expiresAt: '2026-11-17T12:01:00Z' });
    await settled();

    expect(clicked.map((a) => a.getAttribute('href'))).toEqual(['blob:http://localhost/1234']);
  });

  it('shows why an export was refused as text', async () => {
    await load();

    button('Export CSV').click();
    api.expectOne('/api/assets/truck-7/exports').flush(
      { title: 'Too Many Requests', detail: 'You already run <b>2</b> exports; wait for one to finish.' },
      { status: 429, statusText: 'Too Many Requests' },
    );
    await settled();

    expect(page.querySelector('[role=alert]')!.textContent).toContain('You already run <b>2</b> exports; wait for one to finish.');
  });

  it('shows the validation message when an export range is refused with 400', async () => {
    await load();

    button('Export CSV').click();
    api.expectOne('/api/assets/truck-7/exports').flush(
      { title: 'One or more validation errors occurred.', errors: { to: ['The range must span at most 31 days; split a longer range into several exports.'] } },
      { status: 400, statusText: 'Bad Request' },
    );
    await settled();

    expect(page.querySelector('[role=alert]')!.textContent).toContain('split a longer range into several exports.');
  });

  it('says no Asset has this id when an export gets 404', async () => {
    await load();

    button('Export CSV').click();
    api.expectOne('/api/assets/truck-7/exports').flush(null, { status: 404, statusText: 'Not Found' });
    await settled();

    expect(page.querySelector('[role=alert]')!.textContent).toContain('No Asset has this id.');
  });

  it('says the export could not be started, not that the history could not be read, when it fails', async () => {
    await load();

    button('Export CSV').click();
    api.expectOne('/api/assets/truck-7/exports').flush(null, { status: 500, statusText: 'Server Error' });
    await settled();

    expect(page.querySelector('[role=alert]')!.textContent).toContain('The export could not be started. Try again.');
  });

  it('asks for both times, and sends nothing, when an export bound is empty', async () => {
    await load();
    page.querySelector<HTMLInputElement>('#to')!.value = '';

    button('Export CSV').click();
    await settled();

    api.expectNone('/api/assets/truck-7/exports');
    expect(page.querySelector('[role=alert]')!.textContent).toContain('Pick a start and end time.');
  });

  it('makes one export per click run: a second click while the first is in flight sends nothing', async () => {
    await load();
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);

    button('Export CSV').click();
    button('Export CSV').click();
    const request = api.expectOne('/api/assets/truck-7/exports');
    fixture.detectChanges();
    expect(button('Export CSV').disabled).toBe(true);
    request.flush({ url: '/exports?token=abc', expiresAt: '2026-11-17T12:01:00Z' });
    await settled();

    expect(button('Export CSV').disabled).toBe(false);
  });

  it('says so when the range has no Readings', async () => {
    await load([]);

    expect(page.textContent).toContain('No Readings in this range.');
    expect(page.querySelector('app-replay-map')).toBeNull();
    expect(charts()).toEqual([]);
  });

  it('does not say a range has no Readings while it loads or after its read failed', async () => {
    expect(page.textContent).toContain('Loading…');
    expect(page.textContent).not.toMatch(/No (Readings|sensor values)/);
    api.expectOne((r) => r.url === '/api/assets/truck-7/readings').flush(null, { status: 500, statusText: 'Server Error' });
    await settled();

    expect(page.querySelector('[role=alert]')!.textContent).toContain('The history could not be read. Try again.');
    expect(page.textContent).not.toMatch(/Loading…|No (Readings|sensor values)/);
  });
});
