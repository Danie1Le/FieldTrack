import { TestBed } from '@angular/core/testing';
import type { FeatureCollection } from 'geojson';
import * as L from 'leaflet';
import { baseMap } from './base-map';
import { BROWSER_DEMO } from './browser-demo';

describe('baseMap', () => {
  const site: FeatureCollection = {
    type: 'FeatureCollection',
    features: [{ type: 'Feature', properties: {}, geometry: { type: 'LineString', coordinates: [[-1, 52], [-1.1, 52.1]] } }],
  };

  /** Builds the map and returns the layers it holds (the Leaflet module namespace cannot be spied on under ESM). */
  function layersOf(browserDemo: { site: FeatureCollection } | null): L.Layer[] {
    TestBed.configureTestingModule({ providers: [{ provide: BROWSER_DEMO, useValue: browserDemo }] });
    const map = TestBed.runInInjectionContext(() => baseMap(document.createElement('div')));
    const layers: L.Layer[] = [];
    map.eachLayer((layer) => layers.push(layer));
    return layers;
  }

  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('adds the OpenStreetMap tile layer with its attribution in the normal build', () => {
    const layers = layersOf(null);

    const tiles = layers.filter((l): l is L.TileLayer => l instanceof L.TileLayer);
    expect(tiles).toHaveLength(1);
    expect(tiles[0].options.attribution).toContain('OpenStreetMap');
    expect(layers.some((l) => l instanceof L.GeoJSON)).toBe(false);
  });

  it('draws the site shapes and requests no tiles in the Browser demo', () => {
    const layers = layersOf({ site });

    expect(layers.some((l) => l instanceof L.GeoJSON)).toBe(true);
    expect(layers.some((l) => l instanceof L.TileLayer)).toBe(false);
  });
});
