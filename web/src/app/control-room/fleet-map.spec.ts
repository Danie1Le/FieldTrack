import { TestBed } from '@angular/core/testing';
import * as L from 'leaflet';
import { FleetMap, markerElement } from './fleet-map';
import { LiveAsset } from './live';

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
