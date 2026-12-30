import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthService } from '../auth/auth';
import { BROWSER_DEMO } from '../browser-demo';
import { ControlRoom } from './control-room';
import { AssetGroup, LiveAsset } from './live';
import { LiveFleet } from './live-fleet';

describe('ControlRoom', () => {
  const activeCount = signal(0);
  const assets = signal<LiveAsset[]>([]);
  const groups = signal<AssetGroup[]>([]);
  const admin = signal(false);
  const connection = signal('live');

  beforeEach(() => {
    admin.set(false);
    connection.set('live');
    assets.set([]);
    groups.set([]);
    vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} });
    const fleet = { refresh: () => {}, assets, groups, rules: signal([]), geofences: signal([]), alerts: signal([]), activeCount, activeCutOff: signal(0), resolvedCutOff: signal(0), loaded: signal(true), connection };
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: { isAdmin: admin } }, { provide: LiveFleet, useValue: fleet }] });
  });

  afterEach(() => vi.unstubAllGlobals());

  it('explains the letter of every Asset Type under the map', async () => {
    const fixture = TestBed.createComponent(ControlRoom);
    await fixture.whenStable();

    const key = (fixture.nativeElement as HTMLElement).querySelector('[aria-label="Marker letters"]')!;
    expect([...key.querySelectorAll('li')].map((li) => li.textContent)).toEqual(['T Truck', 'E Excavator', 'G Generator', 'S Sensor']);
  });

  it('counts the Active Alerts on the Alerts tab', async () => {
    activeCount.set(2);
    const fixture = TestBed.createComponent(ControlRoom);
    const tab = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('nav button')].at(-1)!.textContent!.trim();

    await fixture.whenStable();
    expect(tab()).toBe('Alerts 2');

    activeCount.set(1240);
    await fixture.whenStable();
    expect(tab()).toBe('Alerts 1,240');
  });

  it('marks only an Alerting Asset that is silent as Offline too, beside when it was last seen, until a Reading arrives', async () => {
    const lastReceivedAt = new Date(Date.now() - 5 * 60_000).toISOString();
    const asset = (name: string, status: LiveAsset['status'], silent: boolean): LiveAsset =>
      ({ id: name, name, type: 'Truck', assetGroupId: null, status, lastReceivedAt, silent, latest: null });
    const others = [asset('Loud', 'Alerting', false), asset('Quiet', 'Offline', true), asset('Fine', 'Normal', false)];
    const fixture = TestBed.createComponent(ControlRoom);
    const rows = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('tr.asset')].map((row) =>
      [...row.querySelectorAll('td')].slice(0, 2).map((cell) => cell.textContent!.trim().replace(/\s+/g, ' ')));

    assets.set([asset('Both', 'Alerting', true), ...others]);
    await fixture.whenStable();
    expect(rows()).toEqual([['Both Offline', '5 min ago'], ['Loud', '5 min ago'], ['Quiet', '5 min ago'], ['Fine', '5 min ago']]);

    assets.set([asset('Both', 'Alerting', false), ...others]);
    await fixture.whenStable();
    expect(rows()[0]).toEqual(['Both', '5 min ago']);
  });

  describe('keyboard focus in the Asset list', () => {
    const asset = (name: string, status: LiveAsset['status']): LiveAsset =>
      ({ id: name, name, type: 'Truck', assetGroupId: null, status, lastReceivedAt: null, silent: false, latest: null });
    let fixture: ReturnType<typeof TestBed.createComponent<ControlRoom>>;
    let page: HTMLElement;
    const row = (name: string) => [...page.querySelectorAll<HTMLElement>('tr.asset')].find((r) => r.querySelector('strong')!.textContent === name)!;
    const link = (name: string) => row(name).querySelector('a')!;

    beforeEach(async () => {
      assets.set([asset('Haul truck 1', 'Normal'), asset('Haul truck 2', 'Normal'), asset('Loader', 'Alerting')]);
      fixture = TestBed.createComponent(ControlRoom);
      page = fixture.nativeElement;
      document.body.append(page);
      await fixture.whenStable();
    });

    async function push(...changed: LiveAsset[]) {
      assets.set(changed);
      await fixture.whenStable();
    }

    it.each([
      ['row', row],
      ['link in its row', link],
    ])('stays on an Asset that changes status, on the %s, without scrolling the list', async (_, control) => {
      control('Haul truck 1').focus();
      const focus = vi.spyOn(HTMLElement.prototype, 'focus');

      await push(asset('Haul truck 1', 'Alerting'), asset('Haul truck 2', 'Normal'), asset('Loader', 'Alerting'));

      expect(document.activeElement).toBe(control('Haul truck 1'));
      expect(focus.mock.calls).toEqual([[{ preventScroll: true }]]);
      focus.mockRestore();
    });

    it('goes to the next Asset when its own leaves the list', async () => {
      row('Haul truck 1').focus();

      await push(asset('Haul truck 2', 'Normal'), asset('Loader', 'Alerting'));

      expect(document.activeElement).toBe(row('Haul truck 2'));
    });

    it('is not taken from anything else, nor given to the list when nothing has it', async () => {
      const box = page.querySelector<HTMLInputElement>('input[type=search]')!;
      row('Haul truck 1').focus();
      // A push while the row has the focus: later ones must not give it back.
      await push(asset('Haul truck 1', 'Normal'), asset('Haul truck 2', 'Alerting'), asset('Loader', 'Alerting'));
      box.focus();
      await push(asset('Haul truck 1', 'Alerting'), asset('Haul truck 2', 'Normal'), asset('Loader', 'Alerting'));
      expect(document.activeElement).toBe(box);

      box.blur();
      await push(asset('Haul truck 1', 'Normal'), asset('Haul truck 2', 'Normal'), asset('Loader', 'Alerting'));
      expect(document.activeElement).toBe(document.body);
    });
  });

  it.each([
    ['ends the header with Sign out', null, ['Sign out']],
    ['has no Sign out in the Browser demo, which has no session to leave', { site: { type: 'FeatureCollection', features: [] } }, ['Ask']],
  ])('%s', async (_, browserDemo, buttons) => {
    TestBed.overrideProvider(BROWSER_DEMO, { useValue: browserDemo });
    const fixture = TestBed.createComponent(ControlRoom);
    await fixture.whenStable();

    const header = (fixture.nativeElement as HTMLElement).querySelector('header.bar')!;
    expect([...header.querySelectorAll('button')].map((b) => b.textContent!.trim())).toEqual(buttons);
  });

  describe('searching the Assets by name', () => {
    const asset = (name: string, status: LiveAsset['status'], assetGroupId: string | null = null): LiveAsset =>
      ({ id: name, name, type: 'Truck', assetGroupId, status, lastReceivedAt: null, silent: false, latest: null });
    let fixture: ReturnType<typeof TestBed.createComponent<ControlRoom>>;
    let page: HTMLElement;

    beforeEach(async () => {
      groups.set([{ id: 'north', name: 'North yard' }]);
      assets.set([asset('Haul truck 1', 'Alerting'), asset('Haul truck 2', 'Normal'), asset('Loader', 'Alerting', 'north'), asset('Pump', 'Offline')]);
      fixture = TestBed.createComponent(ControlRoom);
      page = fixture.nativeElement;
      await fixture.whenStable();
    });

    const box = () => page.querySelector<HTMLInputElement>('input[type=search]')!;
    const text = (element: Element | null) => element?.textContent!.trim().replace(/\s+/g, ' ') ?? null;
    const spans = (element: Element) => [...element.querySelectorAll('span')].map(text).join(' ');
    const names = () => [...page.querySelectorAll('tr.asset strong')].map(text);
    const statuses = () => [...page.querySelectorAll('tr.group')].map(spans);
    const announced = () => text(page.querySelector('.assets [role=status]'));
    async function type(typed: string) {
      box().value = typed;
      box().dispatchEvent(new Event('input'));
      await fixture.whenStable();
    }

    it('narrows the list as the name is typed, whatever the case and the spaces around it, and never by Asset Group', async () => {
      expect(box().getAttribute('aria-label')).toBe('Search Assets by name');

      await type('  hAUL ');
      expect(names()).toEqual(['Haul truck 1', 'Haul truck 2']);
      await type('truck 2');
      expect(names()).toEqual(['Haul truck 2']);
      await type('north');
      expect(names()).toEqual([]);
      await type('   ');
      expect(names()).toEqual(['Haul truck 1', 'Loader', 'Pump', 'Haul truck 2']);
    });

    it('finds a name in the case typed or any other, also where lower case would differ', async () => {
      assets.set([asset('ΟΔΟΣΗΜΑ 1', 'Normal'), asset('Straße 2', 'Normal')]);

      await type('ΟΔΟΣ');
      expect(names()).toEqual(['ΟΔΟΣΗΜΑ 1']);
      await type('STRASSE');
      expect(names()).toEqual(['Straße 2']);
    });

    it('takes no more characters than an Asset name can have', () => {
      expect(box().maxLength).toBe(200);
    });

    it('goes back to the top of the list when the search changes, and stays put on a live update', async () => {
      const list = page.querySelector('.assets .scroll')!;
      const topAfter = async (change: () => Promise<unknown>) => {
        list.scrollTop = 300;
        await change();
        return list.scrollTop;
      };

      expect(await topAfter(() => type('haul'))).toBe(0);
      expect(await topAfter(() => type('haul '))).toBe(300);
      expect(await topAfter(() => {
        assets.set([asset('Haul truck 1', 'Normal'), asset('Haul truck 2', 'Alerting')]);
        return fixture.whenStable();
      })).toBe(300);
      expect(await topAfter(() => type(''))).toBe(0);
    });

    it('keeps every Asset on the map', async () => {
      const at = (name: string, latitude: number) => ({ ...asset(name, 'Normal'), latest: { latitude, longitude: -0.12 } as LiveAsset['latest'] });
      assets.set([at('Haul truck 1', 51.5), at('Pump', 51.6)]);

      await type('haul');
      expect(names()).toEqual(['Haul truck 1']);
      expect([...page.querySelectorAll<HTMLElement>('.leaflet-marker-icon')].map((m) => m.title)).toEqual(['Haul truck 1 · Normal', 'Pump · Normal']);
    });

    it('keeps the counts on the whole fleet, and shows how many Assets of each status the search hides', async () => {
      const summary = () => spans(page.querySelector('.summary')!);
      expect(summary()).toBe('Alerting 2 Offline 1 Normal 1');
      expect(statuses()).toEqual(['Alerting 2', 'Offline 1', 'Normal 1']);
      expect(announced()).toBe('');

      await type('truck 2');
      expect(summary()).toBe('Alerting 2 Offline 1 Normal 1');
      expect(statuses()).toEqual(['Alerting 0 of 2', 'Offline 0 of 1', 'Normal 1 of 1']);
      expect(announced()).toBe('1 of 4 match');
    });

    it('keeps the search through live updates', async () => {
      await type('haul');
      assets.set([asset('Haul truck 1', 'Normal'), asset('Haul truck 2', 'Alerting'), asset('Haul truck 3', 'Alerting'), asset('Pump', 'Normal')]);
      await fixture.whenStable();

      expect(box().value).toBe('haul');
      expect(names()).toEqual(['Haul truck 2', 'Haul truck 3', 'Haul truck 1']);
    });

    it('says when no name matches, and clearing the search goes back to the box', async () => {
      await type(' Crane ');
      expect(text(page.querySelector('.no-match'))).toBe('No Asset name contains “Crane”. Clear search');

      page.querySelector<HTMLButtonElement>('.no-match button')!.click();
      await fixture.whenStable();
      expect(page.querySelector('.no-match')).toBeNull();
      expect(box().value).toBe('');
      expect(document.activeElement).toBe(box());
      expect(names()).toHaveLength(4);
    });

    it('clears on Escape, but not on one an input method is using', async () => {
      const escape = async (keyCode: number) => {
        box().dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', keyCode }));
        await fixture.whenStable();
      };
      await type('pump');
      await escape(229);
      expect(box().value).toBe('pump');
      await escape(27);
      expect(box().value).toBe('');
      expect(names()).toHaveLength(4);
    });

    it('has no box without Assets', async () => {
      assets.set([]);
      await fixture.whenStable();
      expect(box()).toBeNull();
    });
  });

  describe('without Assets', () => {
    async function open() {
      const fixture = TestBed.createComponent(ControlRoom);
      await fixture.whenStable();
      const list = (fixture.nativeElement as HTMLElement).querySelector('.assets tbody')!;
      return { text: list.textContent!.trim().replace(/\s+/g, ' '), links: [...list.querySelectorAll('a')].map((a) => [a.textContent, a.getAttribute('href')]) };
    }

    it('tells an Admin what to add first, and where', async () => {
      admin.set(true);
      expect(await open()).toEqual({
        text: 'No Assets yet. Add one on the Assets page, then register and attach its Device on the Devices page.',
        links: [['Assets page', '/manage/assets'], ['Devices page', '/manage/devices']],
      });
    });

    it('tells an Operator that an Admin adds them, with no link', async () => {
      expect(await open()).toEqual({ text: 'No Assets yet. An Admin adds them.', links: [] });
    });

    it('says neither while the fleet is loading', async () => {
      connection.set('connecting');
      expect(await open()).toEqual({ text: 'Loading…', links: [] });
    });
  });

  it('offers the Geofences page to Admins only', async () => {
    const fixture = TestBed.createComponent(ControlRoom);
    const link = () => (fixture.nativeElement as HTMLElement).querySelector('a[href="/geofences"]');

    await fixture.whenStable();
    expect(link()).toBeNull();

    admin.set(true);
    await fixture.whenStable();
    expect(link()!.textContent!.trim()).toBe('Geofences');
  });

  it('offers the management screens to Admins only', async () => {
    const fixture = TestBed.createComponent(ControlRoom);
    const link = () => (fixture.nativeElement as HTMLElement).querySelector('a[href="/manage"]');

    await fixture.whenStable();
    expect(link()).toBeNull();

    admin.set(true);
    await fixture.whenStable();
    expect(link()!.textContent!.trim()).toBe('Manage');
  });

  it('offers the users page to Admins only', async () => {
    const fixture = TestBed.createComponent(ControlRoom);
    const link = () => (fixture.nativeElement as HTMLElement).querySelector('a[href="/users"]');

    await fixture.whenStable();
    expect(link()).toBeNull();

    admin.set(true);
    await fixture.whenStable();
    expect(link()!.textContent!.trim()).toBe('Users');
  });
});
