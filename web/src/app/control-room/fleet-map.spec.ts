import { TestBed } from '@angular/core/testing';
import type { FeatureCollection } from 'geojson';
import * as L from 'leaflet';
import { BROWSER_DEMO } from '../browser-demo';
import { FleetMap, markerElement } from './fleet-map';
import { Geofence, LiveAsset } from './live';

const asset = (status: LiveAsset['status'], type: LiveAsset['type'] = 'Excavator'): LiveAsset => ({
  id: 'a',
  name: 'Excavator 202',
  type,
  assetGroupId: null,
  status,
  lastReceivedAt: null,
  silent: false,
  latest: null,
});

describe('markerElement', () => {
  it('draws Asset Status as shape and colour, with the kind letter inside', () => {
    expect(markerElement(asset('Normal'), false).className).toBe('mk mk-normal');
    expect(markerElement(asset('Alerting'), false).className).toBe('mk mk-alerting');
    expect(markerElement(asset('Offline'), false).className).toBe('mk mk-offline');
    expect(markerElement(asset('Normal', 'Generator'), false).textContent).toBe('G');
  });

  it('adds the Offline mark to an Alerting Asset that is silent, and to no other', () => {
    expect(markerElement({ ...asset('Alerting'), silent: true }, false).className).toBe('mk mk-alerting mk-silent');
    expect(markerElement({ ...asset('Offline'), silent: true }, false).className).toBe('mk mk-offline');
  });

  it('highlights the selected Asset', () => {
    expect(markerElement(asset('Normal'), true).classList).toContain('mk-sel');
  });
});

/** A square Geofence, 0.01 degrees wide, with this south-west corner. */
const geofence = (name: string, south: number, west: number): Geofence => ({
  id: name,
  name,
  kind: 'Inclusion',
  area: { type: 'Polygon', coordinates: [[[west, south], [west + 0.01, south], [west + 0.01, south + 0.01], [west, south + 0.01], [west, south]]] },
});

describe('FleetMap', () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it('centres on an Asset each time it is selected, also when it already was (after a pan)', async () => {
    vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} });
    const setView = vi.spyOn(L.Map.prototype, 'setView');
    const fixture = TestBed.createComponent(FleetMap);
    const latest = { latitude: 51.5, longitude: -0.12 } as LiveAsset['latest'];
    fixture.componentRef.setInput('assets', [{ ...asset('Normal'), latest }]);
    const centredOnAsset = () => setView.mock.calls.filter(([at]) => L.latLng(at).equals([51.5, -0.12])).length;

    fixture.componentRef.setInput('focus', { id: 'a' });
    await fixture.whenStable();
    fixture.componentRef.setInput('focus', { id: 'a' });
    await fixture.whenStable();

    expect(centredOnAsset()).toBe(2);
  });

  it('frames the whole fleet when the Assets are there on its first render, then leaves the view to the user', async () => {
    vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} });
    const size = vi.spyOn(Element.prototype, 'clientWidth', 'get').mockReturnValue(0);
    const fitBounds = vi.spyOn(L.Map.prototype, 'fitBounds');
    const at = (id: string, latitude: number, longitude: number): LiveAsset =>
      ({ ...asset('Normal'), id, latest: { latitude, longitude } as LiveAsset['latest'] });
    const fixture = TestBed.createComponent(FleetMap);
    // The page lays the map out only now, after Leaflet has measured it.
    size.mockReturnValue(800);
    vi.spyOn(Element.prototype, 'clientHeight', 'get').mockReturnValue(600);

    fixture.componentRef.setInput('assets', [at('a', 51.9, -1.9), at('b', 52.7, -0.4)]);
    await fixture.whenStable();

    const map = fitBounds.mock.contexts[0] as L.Map;
    expect(map.getBounds().contains([[51.9, -1.9], [52.7, -0.4]])).toBe(true);

    map.setView([50, 0], 12, { animate: false });
    fixture.componentRef.setInput('assets', [at('a', 51.9, -1.9), at('b', 52.7, -0.4)]);
    await fixture.whenStable();
    expect([map.getZoom(), fitBounds.mock.calls.length]).toEqual([12, 1]);
  });

  describe('first view', () => {
    const at = (id: string, latitude: number, longitude: number): LiveAsset =>
      ({ ...asset('Normal'), id, latest: { latitude, longitude } as LiveAsset['latest'] });
    const truck = at('truck', 51.5, -0.12);
    const yard = geofence('Yard', 51.51, -0.1);
    /** The corners of `truck` and `yard` together. */
    const both: L.LatLngBoundsLiteral = [[51.5, -0.12], [51.52, -0.09]];
    const england = { zoom: 6, lat: 52.2 };

    /** The map before the fleet is read, `width` px wide (0: behind a tab); `resize` shows it at another width. */
    async function emptyMap(width = 600) {
      let measure = () => {};
      vi.stubGlobal('ResizeObserver', class { constructor(resized: () => void) { measure = resized; } observe() {} disconnect() {} });
      const size = vi.spyOn(Element.prototype, 'clientWidth', 'get').mockReturnValue(width);
      vi.spyOn(Element.prototype, 'clientHeight', 'get').mockImplementation(() => size.getMockImplementation()!() as number);
      const setView = vi.spyOn(L.Map.prototype, 'setView');
      const fixture = TestBed.createComponent(FleetMap);
      const map = setView.mock.contexts[0] as L.Map;
      const set = async (inputs: { [name: string]: unknown }) => {
        Object.entries(inputs).forEach(([name, value]) => fixture.componentRef.setInput(name, value));
        await fixture.whenStable();
      };
      await set({ assets: [], loaded: false });
      return {
        map,
        set,
        host: fixture.nativeElement as HTMLElement,
        view: () => ({ zoom: map.getZoom(), lat: +map.getCenter().lat.toFixed(3) }),
        resize: (to: number) => {
          size.mockReturnValue(to);
          measure();
        },
      };
    }

    it.each([
      ['the Assets first', { assets: [truck] }, { geofences: [yard] }],
      ['the Geofences first', { geofences: [yard] }, { assets: [truck] }],
    ])('holds the Assets and the Geofences together, with %s, and stays still through every later change', async (_, first, second) => {
      const { map, set, view } = await emptyMap();
      await set(first);
      expect(view()).toEqual(england);

      await set({ ...second, loaded: true });
      expect(map.getBounds().contains(both)).toBe(true);
      expect(map.getZoom()).toBe(14);

      const fitted = view();
      await set({ assets: [at('truck', 53, -2), at('new', 54, -3)] });
      await set({ geofences: [geofence('Yard', 50, 1)] });
      await set({ geofences: [] });
      expect(view()).toEqual(fitted);
    });

    it('holds the Geofences when no Asset has a position yet', async () => {
      const { map, set } = await emptyMap();
      await set({ geofences: [yard], loaded: true });

      expect(map.getBounds().contains([[51.51, -0.1], [51.52, -0.09]])).toBe(true);
      expect(map.getZoom()).toBe(15);
    });

    it('waits for the first Asset or Geofence when there is none, and shows a single Asset from near', async () => {
      const { set, view } = await emptyMap();
      await set({ loaded: true });
      expect(view()).toEqual(england);

      await set({ assets: [truck] });
      expect(view()).toEqual({ zoom: 16, lat: 51.5 });
    });

    it('is framed when a map behind a tab is first shown, and not again', async () => {
      const { map, set, view, resize } = await emptyMap(0);
      await set({ assets: [truck], geofences: [yard], loaded: true });
      expect(view()).toEqual(england);

      resize(340);
      expect(map.getBounds().contains(both)).toBe(true);
      const { zoom } = view();
      resize(0);
      resize(900);
      expect(view().zoom).toBe(zoom);
    });

    it('leaves the view to someone who moved the map before the fleet was there', async () => {
      const { host, set, view } = await emptyMap();
      host.querySelector<HTMLElement>('.leaflet-control-zoom-in')!.click();
      const chosen = view();
      expect(chosen.zoom).toBe(7);

      await set({ assets: [truck], geofences: [yard], loaded: true });
      expect(view()).toEqual(chosen);
    });

    it('leaves the view on an Asset selected while the map was behind a tab', async () => {
      const { set, view, resize } = await emptyMap(0);
      await set({ assets: [truck], geofences: [yard], loaded: true });
      await set({ focus: { id: 'truck' } });

      resize(340);
      expect(view()).toEqual({ zoom: 14, lat: 51.5 });
    });

    it('holds the whole site too in the Browser demo, whose Assets drive all over it', async () => {
      const site: FeatureCollection = {
        type: 'FeatureCollection',
        features: [{ type: 'Feature', properties: {}, geometry: { type: 'LineString', coordinates: [[-0.13, 51.49], [-0.08, 51.52]] } }],
      };
      TestBed.overrideProvider(BROWSER_DEMO, { useValue: { site } });
      const { map, set } = await emptyMap();
      await set({ assets: [truck], geofences: [yard], loaded: true });

      expect(map.getBounds().contains([[51.49, -0.13], [51.52, -0.08]])).toBe(true);
    });
  });

  describe('names of Geofences', () => {
    /** The map showing `geofences`; `names` are the ones to be read on it, `boxes` where the browser puts each (jsdom has no layout). */
    async function named(...geofences: Geofence[]) {
      vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} });
      const boxes: { [name: string]: DOMRect } = {};
      vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
        return boxes[this.textContent!] ?? new DOMRect();
      });
      const fixture = TestBed.createComponent(FleetMap);
      const host: HTMLElement = fixture.nativeElement;
      const show = async (...shown: Geofence[]) => {
        fixture.componentRef.setInput('geofences', shown);
        await fixture.whenStable();
      };
      fixture.componentRef.setInput('assets', [{ ...asset('Normal'), latest: { latitude: 51.5, longitude: -0.12 } }]);
      await show(...geofences);
      const labels = () => [...host.querySelectorAll<HTMLElement>('.gf-name')];
      return { host, boxes, show, labels, names: () => labels().filter((l) => l.style.visibility !== 'hidden').map((l) => l.textContent) };
    }

    it('are on the map without hovering, as text, under the markers and out of the way of clicks', async () => {
      const typed = '<img src=x onerror=alert(1)>';
      const { labels, names, show } = await named(geofence('Yard', 51.5, -0.12), geofence(typed, 51.6, -0.12));

      expect(names()).toEqual(['Yard', typed]);
      expect(labels()[1].querySelector('img')).toBeNull();
      expect(labels()[1].closest('.leaflet-shadow-pane')).not.toBeNull();
      expect(labels()[1].classList).not.toContain('leaflet-interactive');

      await show(geofence('Depot', 51.5, -0.12));
      expect(names()).toEqual(['Depot']);
    });

    it.each([
      ['a click on the map', '.leaflet-container', new MouseEvent('click', { bubbles: true })],
      ['a click on a Geofence', '.gf', new MouseEvent('click', { bubbles: true })],
      ['a click on a marker', '.leaflet-marker-icon', new MouseEvent('click', { bubbles: true })],
      ['hovering a Geofence', '.gf', new MouseEvent('mouseover', { bubbles: true })],
      ['Escape', '.leaflet-container', new KeyboardEvent('keydown', { key: 'Escape', keyCode: 27, bubbles: true })],
    ])('stay after %s', async (_, target, event) => {
      const { host, names } = await named(geofence('Yard', 51.5, -0.12), geofence('Depot', 51.6, -0.12));

      host.parentElement!.querySelector(target)!.dispatchEvent(event);

      expect(names()).toEqual(['Yard', 'Depot']);
    });

    it('leave out one that would lie on another, until zooming in parts them', async () => {
      const { host, boxes, names, show } = await named();
      Object.assign(boxes, { Yard: new DOMRect(100, 50, 60, 20), Depot: new DOMRect(150, 60, 60, 20), Quarry: new DOMRect(300, 50, 60, 20) });
      await show(geofence('Yard', 51.5, -0.12), geofence('Depot', 51.501, -0.119), geofence('Quarry', 51.6, -0.12));
      expect(names()).toEqual(['Yard', 'Quarry']);

      boxes['Depot'] = new DOMRect(200, 60, 60, 20);
      host.querySelector<HTMLElement>('.leaflet-control-zoom-in')!.click();
      expect(names()).toEqual(['Yard', 'Depot', 'Quarry']);
    });
  });

  describe('on a push', () => {
    const at = (id: string, latitude: number, change: Partial<LiveAsset> = {}): LiveAsset => ({
      ...asset('Normal'),
      id,
      name: `Truck ${id}`,
      latest: { latitude, longitude: -0.12 } as LiveAsset['latest'],
      ...change,
    });

    /** The map showing `assets`; `marker` finds the element on the page for an Asset by its name. */
    async function mapOf(...assets: LiveAsset[]) {
      vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} });
      const fixture = TestBed.createComponent(FleetMap);
      const host: HTMLElement = fixture.nativeElement;
      const set = async (input: 'assets' | 'selected', value: unknown) => {
        fixture.componentRef.setInput(input, value);
        await fixture.whenStable();
      };
      await set('assets', assets);
      return {
        fixture,
        host,
        push: (...pushed: LiveAsset[]) => set('assets', pushed),
        select: (id: string | null) => set('selected', id),
        marker: (name: string) => host.querySelector<HTMLElement>(`.leaflet-marker-icon[title^="${name} ·"]`)!,
      };
    }

    it('leaves the markers of the other Assets untouched', async () => {
      const [a, b] = [at('a', 51.5), at('b', 51.6)];
      const { host, push, marker } = await mapOf(a, b);
      const [markerA, markerB] = [marker('Truck a'), marker('Truck b')];
      const touched = new Set<Node>();
      const changes = new MutationObserver((records) => records.forEach((r) => touched.add(r.target)));
      changes.observe(host, { subtree: true, childList: true, attributes: true, characterData: true });
      const moved = vi.spyOn(L.Marker.prototype, 'setLatLng');

      await push(a, at('b', 51.7));

      changes.disconnect();
      expect([...touched]).toEqual([markerB]);
      expect(marker('Truck a')).toBe(markerA);
      expect(moved.mock.contexts.map((m) => (m as L.Marker).getElement())).toEqual([markerB]);
    });

    it('builds nothing for the Assets that did not change', async () => {
      const [a, b] = [at('a', 51.5), at('b', 51.6)];
      const { push } = await mapOf(a, b);
      const built = vi.spyOn(document, 'createElement');

      await push(b, a);

      expect(built).not.toHaveBeenCalled();
    });

    it('shows a change of status, name or type', async () => {
      const { push, marker } = await mapOf(at('a', 51.5));

      await push(at('a', 51.5, { status: 'Alerting' }));
      expect(marker('Truck a').title).toBe('Truck a · Alerting');
      expect(marker('Truck a').querySelector('.mk')!.className).toBe('mk mk-alerting');

      await push(at('a', 51.5, { status: 'Alerting', name: 'Hauler', type: 'Generator' }));
      expect(marker('Hauler').title).toBe('Hauler · Alerting');
      expect(marker('Hauler').textContent).toBe('G');
    });

    it('says when an Alerting Asset that goes silent was last seen, until a Reading arrives', async () => {
      const lastReceivedAt = new Date(2026, 10, 17, 9, 5, 7).toISOString();
      const alerting = at('a', 51.5, { status: 'Alerting', lastReceivedAt });
      const { push, marker } = await mapOf(alerting);
      const marked = () => marker('Truck a').querySelector('.mk-silent') !== null;
      expect(marker('Truck a').title).toBe('Truck a · Alerting');

      await push({ ...alerting, silent: true });
      expect(marker('Truck a').title).toBe('Truck a · Alerting · Offline, last seen 17 Nov 09:05:07');
      expect(marked()).toBe(true);

      await push(alerting);
      expect(marker('Truck a').title).toBe('Truck a · Alerting');
      expect(marked()).toBe(false);
    });

    it('marks a silent Alerting Asset whose Device never sent a Reading, with no time', async () => {
      const { marker } = await mapOf(at('a', 51.5, { status: 'Alerting', silent: true }));

      expect(marker('Truck a').title).toBe('Truck a · Alerting · Offline');
    });

    it('moves the marker of an Asset with a new position, keeping its keyboard focus', async () => {
      const { fixture, push, marker } = await mapOf(at('a', 51.5));
      document.body.append(fixture.nativeElement);
      const before = marker('Truck a');
      const top = before.style.top;
      before.focus();

      await push(at('a', 51.7));

      expect(before.style.top).not.toBe(top);
      expect(document.activeElement).toBe(before);
    });

    it('keeps keyboard focus on a marker whose face a push changes', async () => {
      const { push, select, marker } = await mapOf(at('a', 51.5));
      marker('Truck a').focus();

      await select('a');
      await push(at('a', 51.5, { status: 'Alerting' }));

      expect(document.activeElement).toBe(marker('Truck a'));
      expect(marker('Truck a').title).toBe('Truck a · Alerting');
    });

    it.each(['Enter', ' '])('selects the Asset of the focused marker on "%s", like a click', async (key) => {
      const { fixture, marker } = await mapOf(at('a', 51.5), at('b', 51.6));
      const selected: string[] = [];
      fixture.componentInstance.select.subscribe((id) => selected.push(id));
      const press = (pressed: string) => {
        const event = new KeyboardEvent('keydown', { key: pressed, bubbles: true, cancelable: true });
        marker('Truck b').dispatchEvent(event);
        return event.defaultPrevented;
      };

      expect(press('Tab')).toBe(false);
      expect(selected).toEqual([]);
      // Prevented, so Space does not scroll the page.
      expect(press(key)).toBe(true);
      expect(selected).toEqual(['b']);
    });

    it('moves the highlight when another Asset is selected, though no Asset changed', async () => {
      const { host, select } = await mapOf(at('a', 51.5), at('b', 51.6));
      const highlighted = () => [...host.querySelectorAll<HTMLElement>('.leaflet-marker-icon:has(.mk-sel)')].map((m) => m.title);

      await select('a');
      expect(highlighted()).toEqual(['Truck a · Normal']);

      await select('b');
      expect(highlighted()).toEqual(['Truck b · Normal']);

      await select(null);
      expect(highlighted()).toEqual([]);
    });

    it('takes Assets that are removed or lose their position off the map, and puts them back when they return', async () => {
      const [a, b, c] = [at('a', 51.5), at('b', 51.6), at('c', 51.7)];
      const { host, push } = await mapOf(a, b, c);
      const titles = () => [...host.querySelectorAll<HTMLElement>('.leaflet-marker-icon')].map((m) => m.title).sort();

      await push(a, { ...b, latest: null });
      expect(titles()).toEqual(['Truck a · Normal']);

      await push(a, b, c);
      expect(titles()).toEqual(['Truck a · Normal', 'Truck b · Normal', 'Truck c · Normal']);
    });

    it('still selects an Asset whose marker is clicked after pushes', async () => {
      const [a, b] = [at('a', 51.5), at('b', 51.6)];
      const { fixture, push, marker } = await mapOf(a, b);
      const selected: string[] = [];
      fixture.componentInstance.select.subscribe((id) => selected.push(id));
      await push(a, at('b', 51.7));

      marker('Truck a').click();
      marker('Truck b').click();

      expect(selected).toEqual(['a', 'b']);
    });
  });
});
