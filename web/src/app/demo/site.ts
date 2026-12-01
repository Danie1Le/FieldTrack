import type { Feature, FeatureCollection } from 'geojson';
import { devices } from './fleet';

/** Degrees of margin round the outermost route point, about 150 m. */
const margin = 0.0015;

const routes = devices.flatMap((d) => (d.route ? [d.route] : []));
const points = [...routes.flat(), ...devices.flatMap((d) => (d.position ? [d.position] : []))];
const [south, north] = [Math.min(...points.map((p) => p[0])) - margin, Math.max(...points.map((p) => p[0])) + margin];
const [west, east] = [Math.min(...points.map((p) => p[1])) - margin, Math.max(...points.map((p) => p[1])) + margin];

const road = (route: [number, number][]): Feature => ({
  type: 'Feature',
  properties: { name: 'Haul road' },
  geometry: { type: 'LineString', coordinates: route.map(([lat, lon]) => [lon, lat]) },
});

/**
 * What the Browser demo's map draws instead of tiles (ADR 0008): the site outline round the demo fleet and the roads
 * its trucks follow, as GeoJSON built from the fleet's own routes.
 */
export const site: FeatureCollection = {
  type: 'FeatureCollection',
  features: [
    {
      type: 'Feature',
      properties: { name: 'Site' },
      geometry: { type: 'Polygon', coordinates: [[[west, south], [east, south], [east, north], [west, north], [west, south]]] },
    },
    ...routes.map(road),
  ],
};
