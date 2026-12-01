import type { Feature, FeatureCollection } from 'geojson';
import { devices, northYard } from './fleet';

/** Degrees of margin round the outermost route point, about 150 m. */
const margin = 0.0015;

const routes = devices.flatMap((d) => (d.route ? [d.route] : []));
const yard = northYard.area.coordinates[0].map(([lon, lat]): [number, number] => [lat, lon]);
const points = [...routes.flat(), ...devices.flatMap((d) => (d.position ? [d.position] : [])), ...yard];
const [south, north] = [Math.min(...points.map((p) => p[0])) - margin, Math.max(...points.map((p) => p[0])) + margin];
const [west, east] = [Math.min(...points.map((p) => p[1])) - margin, Math.max(...points.map((p) => p[1])) + margin];

/**
 * What the Browser demo's map draws instead of tiles (ADR 0008): the site outline round the demo fleet, the North yard and the roads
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
    ...routes.map((route): Feature => ({
      type: 'Feature',
      properties: { name: 'Haul road' },
      geometry: { type: 'LineString', coordinates: route.map(([lat, lon]) => [lon, lat]) },
    })),
  ],
};
