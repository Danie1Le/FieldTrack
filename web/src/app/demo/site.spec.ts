import type { LineString, Polygon } from 'geojson';
import { devices, northYard } from './fleet';
import { site } from './site';

describe("the Browser demo's site shapes", () => {
  it('outline the site round every route and fixed Device, and draw both roads', () => {
    const [outline, ...roads] = site.features;
    const [[[west, south], , [east, north]]] = (outline.geometry as Polygon).coordinates;

    for (const [lat, lon] of devices.flatMap((d) => d.route ?? (d.position ? [d.position] : []))) {
      expect(lat > south && lat < north && lon > west && lon < east).toBe(true);
    }
    expect(roads.map((r) => (r.geometry as LineString).coordinates.length)).toEqual([8, 9]);
    expect((roads[0].geometry as LineString).coordinates[0]).toEqual([-122.6702, 45.5198]);
  });

  it('contains every vertex of the North yard', () => {
    const [[[west, south], , [east, north]]] = (site.features[0].geometry as Polygon).coordinates;

    for (const [lon, lat] of northYard.area.coordinates[0]) {
      expect(lat > south && lat < north && lon > west && lon < east).toBe(true);
    }
  });
});
