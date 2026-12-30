import { DestroyRef, inject } from '@angular/core';
import * as L from 'leaflet';
import { BROWSER_DEMO } from './browser-demo';

/**
 * The map every Leaflet view shares: OpenStreetMap tiles with attribution (in the Browser demo, its bundled site shapes
 * and a note instead, ADR 0008), zoom control bottom left, re-measured whenever `host` is shown or resized (`onResize`
 * runs after each re-measure). Call it where `inject` works; the map is removed with the component.
 */
export function baseMap(host: HTMLElement, onResize?: () => void): L.Map {
  const browserDemo = inject(BROWSER_DEMO);
  // Tiles are sharp only at whole zoom levels; without them a fitted view can fill the map.
  const map = L.map(host, { zoomControl: false, zoomSnap: browserDemo ? 0.25 : 1 }).setView([52.2, -1.1], 6);
  L.control.zoom({ position: 'bottomleft' }).addTo(map);
  if (browserDemo) {
    L.geoJSON(browserDemo.site, {
      attribution: 'Map tiles are off in the Browser demo',
      style: (feature) => ({ className: feature?.geometry.type === 'Polygon' ? 'site-outline' : 'site-road', interactive: false }),
    }).addTo(map);
  } else {
    L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
      maxZoom: 19,
      attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors',
    }).addTo(map);
  }

  const resized = new ResizeObserver(() => {
    map.invalidateSize();
    onResize?.();
  });
  resized.observe(host);
  inject(DestroyRef).onDestroy(() => {
    resized.disconnect();
    map.remove();
  });
  return map;
}
