import * as L from 'leaflet';
import { Geofence } from '../control-room/live';

/** The outline pattern that tells a kind without colour: solid for an Inclusion, dashed for an Exclusion. */
export const dashOf = (kind: Geofence['kind']) => (kind === 'Exclusion' ? '8 6' : undefined);

/** A Geofence's name as text, not HTML: it is whatever an Admin typed. */
function nameElement(geofence: Geofence): HTMLElement {
  const name = document.createElement('span');
  name.textContent = geofence.name;
  return name;
}

/**
 * A Geofence as a map shape (spec #21 story 59): an Inclusion's outline is solid, an Exclusion's dashed, so the kind
 * reads without colour. Its name shows on hover. Colours live in styles.css (`.gf`), where the palette is.
 */
export function geofenceLayer(geofence: Geofence): L.Polygon {
  return L.polygon(L.GeoJSON.coordsToLatLngs(geofence.area.coordinates, 1), {
    className: 'gf',
    weight: 2,
    dashArray: dashOf(geofence.kind),
  }).bindTooltip(nameElement(geofence), { sticky: true });
}

/**
 * The name to read without hovering, just above the middle of its shape's top edge: outside, where an Inclusion's
 * Assets are not, and apart from the name of a Geofence within it. In Leaflet's shadow pane, over the shapes and under
 * the markers, which have no shadows. Styled in styles.css (`.gf-name`), which cuts a long name short; hovering the
 * shape shows all of it.
 */
export function geofenceName(geofence: Geofence, shape: L.Polygon): L.Tooltip {
  const bounds = shape.getBounds();
  return L.tooltip([bounds.getNorth(), bounds.getCenter().lng], {
    content: nameElement(geofence),
    className: 'gf-name',
    // Leaflet closes every other tooltip on a click anywhere on the map.
    permanent: true,
    pane: 'shadowPane',
    direction: 'center',
    offset: [0, -12],
    opacity: 1,
  });
}
